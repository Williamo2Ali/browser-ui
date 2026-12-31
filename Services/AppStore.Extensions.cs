using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Web.WebView2.Core;

namespace BrowserUI.Services;

public sealed class BrowserExtensionEntry
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public int ManifestVersion { get; set; } = 3;
    // "global" = every profile, "profile" = only ProfileName's account.
    public string Scope { get; set; } = "global";
    public string ProfileName { get; set; } = "";
    public string FolderName { get; set; } = "";
    public bool DesiredEnabled { get; set; } = true;
    // Chromium ID derived from the manifest "key" when present (the
    // store ID for packed extensions); empty for plain unpacked ones.
    public string SourceId { get; set; } = "";
    public string Warnings { get; set; } = "";
}

// Browser-extension registry (global.db) plus per-profile planting.
//
// One immutable managed copy of each extension lives under
// %LOCALAPPDATA%\BrowserUI\extensions\<key>\ (WebView2 does not copy
// the folder itself and drops an extension whose files change, so the
// source the user picked is never used in place). The desired state is
// global: scope + enabled flag. Reconcile (called with a live
// CoreWebView2) plants/removes/toggles in that one profile to match,
// so a "global" extension reaches every account the next time its
// profile opens, and a "profile" extension only ever enters its own.
public sealed partial class AppStore
{
    public const string ExtensionScopeGlobal = "global";
    public const string ExtensionScopeProfile = "profile";

    public static string ExtensionsDir => Path.Combine(DataDir, "extensions");

    private readonly object _extProfilesLock = new();
    private readonly HashSet<string> _extReconciledProfiles = new(StringComparer.OrdinalIgnoreCase);

    private string ExtensionFolderPath(BrowserExtensionEntry entry) =>
        Path.Combine(ExtensionsDir, entry.FolderName);

    /* ------------------------------------------------------------- CRUD */

    public List<BrowserExtensionEntry> ListExtensions()
    {
        var list = new List<BrowserExtensionEntry>();
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT key, name, version, manifest_version, scope, profile_name, " +
                "folder_name, desired_enabled, source_id, warnings " +
                "FROM browser_extensions ORDER BY scope ASC, name COLLATE NOCASE ASC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new BrowserExtensionEntry
                {
                    Key = reader.GetString(0),
                    Name = reader.GetString(1),
                    Version = reader.GetString(2),
                    ManifestVersion = reader.GetInt32(3),
                    Scope = reader.GetString(4),
                    ProfileName = reader.GetString(5),
                    FolderName = reader.GetString(6),
                    DesiredEnabled = reader.GetInt32(7) != 0,
                    SourceId = reader.GetString(8),
                    Warnings = reader.GetString(9),
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"ListExtensions failed {ex.GetType().Name}");
        }
        return list;
    }

    public void SetExtensionEnabled(string key, bool enabled)
    {
        using var conn = OpenGlobalConnection();
        EnsureGlobalSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE browser_extensions SET desired_enabled = $e WHERE key = $k;";
        cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }

    public void SetExtensionScope(string key, string scope, string profileName)
    {
        string normalized = string.Equals(scope, ExtensionScopeProfile, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(profileName)
            ? ExtensionScopeProfile : ExtensionScopeGlobal;
        using var conn = OpenGlobalConnection();
        EnsureGlobalSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE browser_extensions SET scope = $s, profile_name = $p WHERE key = $k;";
        cmd.Parameters.AddWithValue("$s", normalized);
        cmd.Parameters.AddWithValue("$p", normalized == ExtensionScopeProfile ? profileName : "");
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }

    // Removes the registry rows and the managed copy. Profiles that
    // already have it planted drop it on their next reconcile (the
    // orphaned profile mapping is cleaned up there).
    public void RemoveExtension(string key)
    {
        string folderName = key;
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT folder_name FROM browser_extensions WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
            folderName = cmd.ExecuteScalar() as string ?? key;
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM browser_extensions WHERE key = $k;";
            del.Parameters.AddWithValue("$k", key);
            del.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            AppLog.Write($"RemoveExtension failed {ex.GetType().Name}");
        }
        try
        {
            string folder = Path.Combine(ExtensionsDir, folderName);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch { }
    }

    private Dictionary<string, string> GetExtensionMappings(string profileName)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT extension_key, resolved_id FROM browser_extension_profiles " +
                "WHERE profile_name = $p;";
            cmd.Parameters.AddWithValue("$p", profileName);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) map[reader.GetString(0)] = reader.GetString(1);
        }
        catch { }
        return map;
    }

    private void UpsertExtensionMapping(string extensionKey, string profileName, string resolvedId)
    {
        using var conn = OpenGlobalConnection();
        EnsureGlobalSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO browser_extension_profiles(extension_key, profile_name, resolved_id) " +
            "VALUES($k, $p, $r) ON CONFLICT(extension_key, profile_name) " +
            "DO UPDATE SET resolved_id = excluded.resolved_id;";
        cmd.Parameters.AddWithValue("$k", extensionKey);
        cmd.Parameters.AddWithValue("$p", profileName);
        cmd.Parameters.AddWithValue("$r", resolvedId);
        cmd.ExecuteNonQuery();
    }

    private void DeleteExtensionMapping(string extensionKey, string profileName)
    {
        using var conn = OpenGlobalConnection();
        EnsureGlobalSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "DELETE FROM browser_extension_profiles " +
            "WHERE extension_key = $k AND profile_name = $p;";
        cmd.Parameters.AddWithValue("$k", extensionKey);
        cmd.Parameters.AddWithValue("$p", profileName);
        cmd.ExecuteNonQuery();
    }

    /* ----------------------------------------------------------- import */

    public BrowserExtensionEntry ImportExtensionFromFolder(
        string sourceFolder, string scope, string profileName)
    {
        if (!Directory.Exists(sourceFolder) ||
            !File.Exists(Path.Combine(sourceFolder, "manifest.json")))
            throw new InvalidOperationException(
                "That folder has no manifest.json. Pick the extension's root folder (or its .zip/.crx file).");
        return ImportExtensionCopied(sourceFolder, scope, profileName);
    }

    public BrowserExtensionEntry ImportExtensionFromArchive(
        string archivePath, string scope, string profileName)
    {
        if (!File.Exists(archivePath))
            throw new InvalidOperationException("That file was not found.");
        Directory.CreateDirectory(ExtensionsDir);
        string tempRoot = Path.Combine(ExtensionsDir, ".import-" + Guid.NewGuid().ToString("N"));
        string? tempZip = null;
        try
        {
            Directory.CreateDirectory(tempRoot);
            string zipPath = archivePath;
            if (IsCrxFile(archivePath))
            {
                tempZip = tempRoot + ".zip";
                ExtractCrxToZip(archivePath, tempZip);
                zipPath = tempZip;
            }
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    string dest = Path.GetFullPath(Path.Combine(tempRoot, entry.FullName));
                    string root = Path.GetFullPath(tempRoot) + Path.DirectorySeparatorChar;
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(dest);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var input = entry.Open();
                    using var output = File.Create(dest);
                    input.CopyTo(output);
                }
            }
            string sourceFolder = FindManifestRoot(tempRoot)
                ?? throw new InvalidOperationException(
                    "No manifest.json found in that archive. Pick the extension's .zip or .crx file.");
            return ImportExtensionCopied(sourceFolder, scope, profileName);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
            try { if (tempZip is not null && File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    private static string? FindManifestRoot(string root)
    {
        if (File.Exists(Path.Combine(root, "manifest.json"))) return root;
        var candidates = Directory.GetDirectories(root)
            .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private BrowserExtensionEntry ImportExtensionCopied(
        string sourceFolder, string scope, string profileName)
    {
        Directory.CreateDirectory(ExtensionsDir);
        string key = Guid.NewGuid().ToString("N");
        string dest = Path.Combine(ExtensionsDir, key);
        Directory.CreateDirectory(dest);
        try
        {
            CopyExtensionFolder(sourceFolder, dest);
            var parsed = ParseManifest(dest);
            string normalizedScope =
                string.Equals(scope, ExtensionScopeProfile, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(profileName)
                    ? ExtensionScopeProfile : ExtensionScopeGlobal;
            var entry = new BrowserExtensionEntry
            {
                Key = key,
                Name = parsed.Name,
                Version = parsed.Version,
                ManifestVersion = parsed.ManifestVersion,
                Scope = normalizedScope,
                ProfileName = normalizedScope == ExtensionScopeProfile ? profileName : "",
                FolderName = key,
                DesiredEnabled = true,
                SourceId = parsed.SourceId,
                Warnings = parsed.Warnings,
            };
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO browser_extensions(key, name, version, manifest_version, scope, " +
                "profile_name, folder_name, desired_enabled, source_id, warnings, created_at) " +
                "VALUES($k, $n, $v, $mv, $s, $p, $f, 1, $sid, $w, $c);";
            cmd.Parameters.AddWithValue("$k", entry.Key);
            cmd.Parameters.AddWithValue("$n", entry.Name);
            cmd.Parameters.AddWithValue("$v", entry.Version);
            cmd.Parameters.AddWithValue("$mv", entry.ManifestVersion);
            cmd.Parameters.AddWithValue("$s", entry.Scope);
            cmd.Parameters.AddWithValue("$p", entry.ProfileName);
            cmd.Parameters.AddWithValue("$f", entry.FolderName);
            cmd.Parameters.AddWithValue("$sid", entry.SourceId);
            cmd.Parameters.AddWithValue("$w", entry.Warnings);
            cmd.Parameters.AddWithValue("$c", DateTimeOffset.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
            return entry;
        }
        catch
        {
            try { if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true); } catch { }
            throw;
        }
    }

    private static void CopyExtensionFolder(string source, string dest)
    {
        foreach (string dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, dir);
            // Chrome's generated metadata is not part of the extension
            // and is not needed (or always accepted) when unpacked.
            if (relative.StartsWith("_metadata", StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.Combine(dest, relative));
        }
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (relative.StartsWith("_metadata" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            string target = Path.Combine(dest, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private sealed class ParsedManifest
    {
        public string Name = "";
        public string Version = "";
        public int ManifestVersion;
        public string SourceId = "";
        public string Warnings = "";
    }

    private static ParsedManifest ParseManifest(string folder)
    {
        string manifestPath = Path.Combine(folder, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("manifest.json not found in that folder.");
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("manifest.json is not a valid extension manifest.");

        string GetString(string property)
        {
            return root.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() ?? "" : "";
        }

        string name = GetString("name");
        if (name.StartsWith("__MSG_", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal))
        {
            string messageKey = name[6..^2];
            name = ResolveLocalizedMessage(folder, messageKey) ?? name;
        }
        if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(folder);
        string version = GetString("version");
        if (string.IsNullOrWhiteSpace(version)) version = "1.0";
        int manifestVersion = 0;
        if (root.TryGetProperty("manifest_version", out var mv) && mv.ValueKind == JsonValueKind.Number)
            mv.TryGetInt32(out manifestVersion);

        var warnings = new List<string>();
        if (manifestVersion > 0 && manifestVersion < 3)
            warnings.Add("Manifest V2");
        var permissions = new List<string>();
        if (root.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
            permissions.AddRange(perms.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.String)
                .Select(p => p.GetString() ?? ""));
        if (permissions.Any(p => string.Equals(p, "nativeMessaging", StringComparison.Ordinal)))
            warnings.Add("nativeMessaging");

        return new ParsedManifest
        {
            Name = name.Trim(),
            Version = version.Trim(),
            ManifestVersion = manifestVersion > 0 ? manifestVersion : 3,
            SourceId = ChromiumIdFromManifestKey(GetString("key")),
            Warnings = string.Join("|", warnings),
        };
    }

    private static string? ResolveLocalizedMessage(string folder, string messageKey)
    {
        try
        {
            string localesRoot = Path.Combine(folder, "_locales");
            if (!Directory.Exists(localesRoot)) return null;
            var candidates = new List<string>();
            string en = Path.Combine(localesRoot, "en", "messages.json");
            if (File.Exists(en)) candidates.Add(en);
            candidates.AddRange(Directory.GetDirectories(localesRoot)
                .Select(d => Path.Combine(d, "messages.json"))
                .Where(File.Exists));
            foreach (string path in candidates)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty(messageKey, out var entry) &&
                    entry.TryGetProperty("message", out var message) &&
                    message.ValueKind == JsonValueKind.String)
                    return message.GetString();
            }
        }
        catch { }
        return null;
    }

    // Chromium derives an unpacked extension's ID from the manifest
    // "key" (base64 SPKI public key): SHA-256, first 16 bytes, each
    // nibble mapped to a letter a-p. Returns "" without a usable key.
    private static string ChromiumIdFromManifestKey(string keyBase64)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyBase64)) return "";
            byte[] publicKey = Convert.FromBase64String(keyBase64.Trim());
            byte[] hash = SHA256.HashData(publicKey);
            var chars = new char[32];
            for (int i = 0; i < 16; i++)
            {
                chars[i * 2] = (char)('a' + (hash[i] >> 4));
                chars[i * 2 + 1] = (char)('a' + (hash[i] & 0xF));
            }
            return new string(chars);
        }
        catch { return ""; }
    }

    /* ------------------------------------------------------------ .crx */

    private static bool IsCrxFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            if (stream.Read(magic) < 4) return false;
            return magic[0] == 'C' && magic[1] == 'r' && magic[2] == '2' && magic[3] == '4';
        }
        catch { return false; }
    }

    private static void ExtractCrxToZip(string crxPath, string zipPath)
    {
        byte[] all = File.ReadAllBytes(crxPath);
        if (all.Length < 12)
            throw new InvalidOperationException("That .crx file is too small to be valid.");
        int version = BitConverter.ToInt32(all, 4);
        long offset;
        if (version == 2)
        {
            int publicKeyLength = BitConverter.ToInt32(all, 8);
            int signatureLength = BitConverter.ToInt32(all, 12);
            offset = 16L + publicKeyLength + signatureLength;
        }
        else if (version == 3)
        {
            int headerLength = BitConverter.ToInt32(all, 8);
            offset = 12L + headerLength;
        }
        else
        {
            throw new InvalidOperationException("Unsupported .crx version.");
        }
        if (offset < 0 || offset >= all.Length)
            throw new InvalidOperationException("That .crx file has an invalid header.");
        using var output = File.Create(zipPath);
        output.Write(all, (int)offset, all.Length - (int)offset);
    }

    /* -------------------------------------------------------- reconcile */

    // Plants the desired state into this profile once per process;
    // later calls come from the extensions page after a change.
    public async Task ReconcileExtensionsOnceAsync(CoreWebView2 core, string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName)) return;
        lock (_extProfilesLock)
        {
            if (!_extReconciledProfiles.Add(profileName)) return;
        }
        await ReconcileExtensionsAsync(core, profileName);
    }

    public async Task ReconcileExtensionsAsync(CoreWebView2 core, string profileName)
    {
        try
        {
            var entries = ListExtensions();
            var byKey = entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
            var mappings = GetExtensionMappings(profileName);
            IReadOnlyList<CoreWebView2BrowserExtension> installed;
            try { installed = await core.Profile.GetBrowserExtensionsAsync(); }
            catch (Exception ex)
            {
                AppLog.Write($"GetBrowserExtensions failed {ex.GetType().Name}");
                return;
            }

            CoreWebView2BrowserExtension? FindInstalled(BrowserExtensionEntry entry)
            {
                string? resolved = mappings.TryGetValue(entry.Key, out var rid) ? rid : null;
                foreach (var ext in installed)
                {
                    if (!string.IsNullOrEmpty(resolved) &&
                        string.Equals(ext.Id, resolved, StringComparison.OrdinalIgnoreCase))
                        return ext;
                    if (!string.IsNullOrEmpty(entry.SourceId) &&
                        string.Equals(ext.Id, entry.SourceId, StringComparison.OrdinalIgnoreCase))
                        return ext;
                }
                return null;
            }

            // Orphaned mappings (extension removed from the registry):
            // unplant it here too.
            foreach (var (orphanKey, resolvedId) in mappings.ToList())
            {
                if (byKey.ContainsKey(orphanKey)) continue;
                var orphan = installed.FirstOrDefault(ext =>
                    string.Equals(ext.Id, resolvedId, StringComparison.OrdinalIgnoreCase));
                if (orphan is not null)
                {
                    try { await orphan.RemoveAsync(); } catch { }
                }
                DeleteExtensionMapping(orphanKey, profileName);
            }

            foreach (var entry in entries)
            {
                bool forThisProfile =
                    string.Equals(entry.Scope, ExtensionScopeGlobal, StringComparison.Ordinal)
                    || string.Equals(entry.ProfileName, profileName, StringComparison.OrdinalIgnoreCase);
                bool desiredHere = forThisProfile && entry.DesiredEnabled;
                var match = FindInstalled(entry);
                try
                {
                    if (desiredHere)
                    {
                        if (match is null)
                        {
                            string folder = ExtensionFolderPath(entry);
                            if (!File.Exists(Path.Combine(folder, "manifest.json")))
                            {
                                AppLog.Write($"Extension folder missing for {entry.Name}");
                                continue;
                            }
                            match = await core.Profile.AddBrowserExtensionAsync(folder);
                            UpsertExtensionMapping(entry.Key, profileName, match.Id);
                            mappings[entry.Key] = match.Id;
                        }
                        if (match.IsEnabled != entry.DesiredEnabled)
                            await match.EnableAsync(entry.DesiredEnabled);
                    }
                    else if (match is not null)
                    {
                        await match.RemoveAsync();
                        DeleteExtensionMapping(entry.Key, profileName);
                        mappings.Remove(entry.Key);
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Write($"Extension reconcile failed for {entry.Name} {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Extension reconcile failed {ex.GetType().Name}");
        }
    }
}
