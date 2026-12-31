using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
using BrowserUI.Models;

namespace BrowserUI.Services;

// Windows shortcut (.lnk) for an installed app: a shell link on the
// Desktop and in the Start menu (Programs\Browser UI) that targets
// BrowserUI.exe with --app=<AppEntry.Id>, so double-clicking it opens
// the standalone app window (MainWindow.OpenInstalledApp) without the
// main window.
//
// The link (and the app window / tray) carry the site's own icon as a
// generated multi-size .ico under
// %LOCALAPPDATA%\BrowserUI\app-icons\<id>.ico: the fetched site icon is
// center-cropped to a square (never stretched) and area-averaged down
// to 256/128/64/48/32/16 PNG entries, so the Desktop, taskbar and tray
// each pick a crisp size. The synchronous EnsureIcon only wraps the
// stored favicon at its TRUE size (the multi-size build is async WinRT
// decoding, used at install time and as a one-shot upgrade on launch).
//
// No new dependency: the link is created through the shell's IShellLink
// COM object via P/Invoke. Only the real BrowserUI.exe can be targeted
// (`dotnet BrowserUI.dll` would point the link at dotnet.exe) — the
// same guard FileAssociation uses.
public static class AppShortcut
{
    private const string StartMenuFolderName = "Browser UI";
    private const string AppArgumentPrefix = "--app=";
    private static readonly int[] IconSizes = { 256, 128, 64, 48, 32, 16 };

    /* ------------------------------------------------------------ create */

    // Creates (or rewrites) the Desktop + Start menu shortcuts for an
    // installed app. Returns false with a user-facing error when the
    // shell link cannot be written; the installed app itself is not
    // affected by a shortcut failure.
    public static bool TryCreate(AppEntry app, out string? error)
    {
        if (!TryGetExe(out var exe, out error)) return false;
        var iconPath = EnsureIcon(app) ?? FallbackIconPath(exe);
        return CreateLinks(app, exe, iconPath, out error);
    }

    // Same as TryCreate, but first upgrades the icon file to the
    // multi-size build (async WinRT decode/resize) — used by the
    // install wizard and the Apps-page shortcut toggle. Returns null
    // on success, or the user-facing error (async methods cannot take
    // an out parameter).
    public static async Task<string?> TryCreateAsync(AppEntry app)
    {
        if (!TryGetExe(out var exe, out var error)) return error;
        var iconPath = await EnsureIconAsync(app) ?? EnsureIcon(app) ?? FallbackIconPath(exe);
        return CreateLinks(app, exe, iconPath, out var createError) ? null : createError;
    }

    private static bool TryGetExe(out string exe, out string? error)
    {
        exe = Environment.ProcessPath ?? "";
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe) ||
            !Path.GetFileName(exe).Equals("BrowserUI.exe", StringComparison.OrdinalIgnoreCase))
        {
            error = "Windows shortcuts need the built BrowserUI.exe. Build the app (dotnet build) and install it from there.";
            return false;
        }
        error = null;
        return true;
    }

    private static bool CreateLinks(AppEntry app, string exe, string iconPath, out string? error)
    {
        error = null;
        var name = DisplayName(app);
        var workingDirectory = Path.GetDirectoryName(exe) ?? "";
        var arguments = $"{AppArgumentPrefix}\"{app.Id}\"";

        var aumid = AppUserModelId.ForApp(app.Id);
        var created = 0;
        foreach (var path in ShortcutPaths(name))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                CreateLink(path, exe, arguments, workingDirectory, name, iconPath, aumid);
                AppUserModelId.ApplyToShortcut(path, aumid);
                created++;
            }
            catch (Exception ex)
            {
                AppLog.Write($"Shortcut create failed {ex.GetType().Name}");
            }
        }

        if (created == 0)
        {
            error = "Could not create the Windows shortcut. Check that the Desktop and Start menu folders are writable.";
            return false;
        }
        return true;
    }

    private static void CreateLink(string path, string exe, string arguments,
        string workingDirectory, string description, string iconPath, string aumid)
    {
        var linkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
        object? linkObject = Activator.CreateInstance(linkType!);
        if (linkObject is null) throw new InvalidOperationException("IShellLink is unavailable.");
        try
        {
            var link = (IShellLinkW)linkObject;
            link.SetPath(exe);
            link.SetArguments(arguments);
            link.SetWorkingDirectory(workingDirectory);
            link.SetDescription(description);
            link.SetIconLocation(iconPath, 0);
            // Same AUMID the app window will carry, so the taskbar
            // button for this shortcut is its own (and pinnable).
            AppUserModelId.TrySetOnLinkObject(linkObject, aumid);
            ((IPersistFile)linkObject).Save(path, true);
        }
        finally
        {
            if (Marshal.IsComObject(linkObject)) Marshal.ReleaseComObject(linkObject);
        }
    }

    /* ------------------------------------------------------------ exists / delete */

    public static bool Exists(AppEntry app) => ExistsNamed(DisplayName(app));

    public static bool ExistsNamed(string? name) =>
        ShortcutPaths(name).Any(File.Exists);

    // Removes the app's shortcuts and its generated icon.
    public static void Delete(AppEntry app)
    {
        DeleteNamed(DisplayName(app));
        try { File.Delete(IconPathFor(app.Id)); } catch { }
    }

    public static void DeleteNamed(string? name)
    {
        foreach (var path in ShortcutPaths(name))
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    private static IEnumerable<string> ShortcutPaths(string? name)
    {
        var fileName = WebPageFile.SafeFileName(string.IsNullOrWhiteSpace(name) ? "app" : name) + ".lnk";
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrEmpty(desktop)) yield return Path.Combine(desktop, fileName);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (!string.IsNullOrEmpty(programs))
            yield return Path.Combine(programs, StartMenuFolderName, fileName);
    }

    private static string DisplayName(AppEntry app) =>
        string.IsNullOrWhiteSpace(app.Name) ? ServiceCatalog.HostOf(app.Url) : app.Name;

    private static string FallbackIconPath(string exe)
    {
        var bundled = Path.Combine(Path.GetDirectoryName(exe) ?? "", "Assets", "browser.ico");
        return File.Exists(bundled) ? bundled : $"{exe},0";
    }

    /* ------------------------------------------------------------ icon file */

    // Synchronous fast path: returns the generated .ico (building a
    // single-entry one at the favicon's TRUE pixel size when none
    // exists yet — never a tiny image claiming to be 256px). Null when
    // the stored favicon cannot be wrapped (.ico originals are written
    // as-is; JPEG/GIF need the async build).
    public static string? EnsureIcon(AppEntry app)
    {
        var path = IconPathFor(app.Id);
        if (File.Exists(path)) return path;
        if (!TryDecodeFavicon(app, out var source)) return null;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (IsIco(source))
            {
                File.WriteAllBytes(path, source);
                return path;
            }
            if (!IsPng(source) || !TryPngSize(source, out var w, out var h)) return null;
            WriteIco(path, new[] { (w, h, source) });
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Write($"Shortcut icon write failed {ex.GetType().Name}");
            return null;
        }
    }

    // Async build: decodes the stored favicon (PNG/JPEG/GIF or the
    // largest PNG inside an .ico), center-crops it to a square and
    // area-averages it into a multi-size .ico at IconPathFor. Falls
    // back to the synchronous wrap when decoding is unavailable.
    public static async Task<string?> EnsureIconAsync(AppEntry app)
    {
        if (!TryDecodeFavicon(app, out var source)) return null;
        var ico = await BuildMultiSizeIconAsync(source);
        if (ico is null)
        {
            if (IsIco(source))
            {
                try
                {
                    var icoPath = IconPathFor(app.Id);
                    Directory.CreateDirectory(Path.GetDirectoryName(icoPath)!);
                    File.WriteAllBytes(icoPath, source);
                    return icoPath;
                }
                catch { return EnsureIcon(app); }
            }
            return EnsureIcon(app);
        }
        try
        {
            var path = IconPathFor(app.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, ico);
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Write($"Shortcut icon write failed {ex.GetType().Name}");
            return EnsureIcon(app);
        }
    }

    // Normalizes an arbitrary fetched icon to a square PNG (largest
    // side capped at 256) for storage in AppEntry.FaviconBase64.
    public static async Task<byte[]?> NormalizePngAsync(byte[] source)
    {
        var decoded = await DecodeAsync(source);
        if (decoded is null) return null;
        int side = Math.Min(256, Math.Min(decoded.Width, decoded.Height));
        if (side <= 0) return null;
        return await EncodePngAsync(ResizeCrop(decoded, side), side, side);
    }

    // Dominant color of an icon image as "#RRGGBB" (for app-window
    // header tinting), or null when nothing usable is found — callers
    // keep their fallback color then. Transparent pixels are ignored;
    // near-black/near-white buckets are deprioritized and saturation
    // weighted, so a glyph on a plain ground tints by the glyph color.
    public static async Task<string?> ExtractDominantColorHexAsync(byte[] source)
    {
        var img = await DecodeAsync(source);
        if (img is null || img.Bgra.Length == 0) return null;

        var buckets = new Dictionary<int, (int Count, int R, int G, int B)>();
        var step = Math.Max(1, Math.Max(img.Width, img.Height) / 64);
        for (var y = 0; y < img.Height; y += step)
        {
            var row = y * img.Stride;
            for (var x = 0; x < img.Width; x += step)
            {
                var at = row + x * 4;
                if (at + 3 >= img.Bgra.Length || img.Bgra[at + 3] < 128) continue;
                int b = img.Bgra[at], g = img.Bgra[at + 1], r = img.Bgra[at + 2];
                var key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                var cur = buckets.TryGetValue(key, out var v) ? v : default;
                buckets[key] = (cur.Count + 1, cur.R + r, cur.G + g, cur.B + b);
            }
        }
        if (buckets.Count == 0) return null;

        string? best = null;
        var bestScore = -1.0;
        foreach (var (_, v) in buckets)
        {
            if (v.Count == 0) continue;
            int r = v.R / v.Count, g = v.G / v.Count, b = v.B / v.Count;
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            double lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
            if (lum > 0.96) continue; // pure ground white
            double sat = max == 0 ? 0 : (double)(max - min) / max;
            var score = v.Count * (0.15 + sat) * (lum < 0.04 ? 0.25 : 1.0);
            if (score > bestScore)
            {
                bestScore = score;
                best = $"#{r:X2}{g:X2}{b:X2}";
            }
        }
        return best;
    }

    private static bool TryDecodeFavicon(AppEntry app, out byte[] source)
    {
        source = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(app.FaviconBase64)) return false;
        try { source = Convert.FromBase64String(app.FaviconBase64); }
        catch (FormatException) { return false; }
        return source.Length > 8;
    }

    private static async Task<byte[]?> BuildMultiSizeIconAsync(byte[] source)
    {
        var decoded = await DecodeAsync(source);
        if (decoded is null) return null;
        int side = Math.Min(decoded.Width, decoded.Height);
        if (side <= 0) return null;

        var entries = new List<(int Size, byte[] Png)>();
        foreach (var size in IconSizes)
        {
            if (size > side) continue;
            var png = await EncodePngAsync(ResizeCrop(decoded, size), size, size);
            if (png is not null) entries.Add((size, png));
        }
        if (entries.Count == 0)
        {
            var png = await EncodePngAsync(ResizeCrop(decoded, side), side, side);
            if (png is not null) entries.Add((side, png));
        }
        if (entries.Count == 0) return null;

        var path = IconPathFor("tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteIco(path, entries.Select(e => (e.Size, e.Size, e.Png)).ToArray());
            return File.ReadAllBytes(path);
        }
        catch { return null; }
        finally { try { File.Delete(path); } catch { } }
    }

    private static void WriteIco(string path, (int W, int H, byte[] Data)[] entries)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);                       // reserved
        writer.Write((ushort)1);                       // type: icon
        writer.Write((ushort)entries.Length);
        var offset = 6 + 16 * entries.Length;
        foreach (var (w, h, _) in entries)
        {
            writer.Write((byte)(w >= 256 ? 0 : w));
            writer.Write((byte)(h >= 256 ? 0 : h));
            writer.Write((byte)0);                     // palette colors
            writer.Write((byte)0);                     // reserved
            writer.Write((ushort)1);                   // color planes
            writer.Write((ushort)32);                  // bits per pixel
            writer.Write(entries.First(e => e.W == w && e.H == h).Data.Length);
            writer.Write(offset);
            offset += entries.First(e => e.W == w && e.H == h).Data.Length;
        }
        foreach (var (_, _, data) in entries) writer.Write(data);
    }

    public static string IconPathFor(string appId)
    {
        var safe = new string((appId ?? "").Select(c =>
            char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        if (safe.Length == 0) safe = "app";
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BrowserUI", "app-icons", safe + ".ico");
    }

    /* ------------------------------------------------------------ raster helpers */

    private sealed class DecodedImage
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int Stride { get; init; }
        public required byte[] Bgra { get; init; }
    }

    private static async Task<DecodedImage?> DecodeAsync(byte[] source)
    {
        try
        {
            if (IsIco(source))
            {
                var png = LargestPngInIco(source);
                if (png is null) return null;
                source = png;
            }

            // Write through the System.IO view and keep it alive until the
            // pixels are copied out: a DataWriter in a using block disposed
            // the underlying stream (ObjectDisposedException at Seek), so
            // this always returned null and every caller silently kept its
            // fallback (header tint, PNG normalization, multi-size icons).
            // Pixels are read back with CryptographicBuffer (the old
            // DataReader path failed the same way).
            var stream = new InMemoryRandomAccessStream();
            using (var fs = stream.AsStream())
            {
                await fs.WriteAsync(source);
                await fs.FlushAsync();
                fs.Seek(0, SeekOrigin.Begin);

                var decoder = await BitmapDecoder.CreateAsync(stream);
                var frame = await decoder.GetFrameAsync(0);
                using var bitmap = await frame.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);

                int stride;
                using (var locked = bitmap.LockBuffer(BitmapBufferAccessMode.Read))
                    stride = locked.GetPlaneDescription(0).Stride;
                if (stride <= 0 || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return null;

                var capacity = stride * bitmap.PixelHeight;
                var buffer = new Windows.Storage.Streams.Buffer((uint)capacity)
                {
                    Length = (uint)capacity,
                };
                bitmap.CopyToBuffer(buffer);
                CryptographicBuffer.CopyToByteArray(buffer, out var bytes);
                return new DecodedImage
                {
                    Width = bitmap.PixelWidth,
                    Height = bitmap.PixelHeight,
                    Stride = stride,
                    Bgra = bytes,
                };
            }
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> EncodePngAsync(byte[] bgraTight, int width, int height)
    {
        try
        {
            using var bitmap = new SoftwareBitmap(
                BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Straight);
            bitmap.CopyFromBuffer(CryptographicBuffer.CreateFromByteArray(bgraTight));

            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
            stream.Seek(0);
            using var memory = new MemoryStream();
            using (var pngStream = stream.AsStream())
                await pngStream.CopyToAsync(memory);
            return memory.ToArray();
        }
        catch
        {
            return null;
        }
    }

    // Center-crops to a square and area-averages (premultiplied, so
    // transparent edges do not bleed black) down to dstSize.
    private static byte[] ResizeCrop(DecodedImage src, int dstSize)
    {
        int side = Math.Min(src.Width, src.Height);
        int ox = (src.Width - side) / 2;
        int oy = (src.Height - side) / 2;
        var output = new byte[dstSize * dstSize * 4];
        for (var y = 0; y < dstSize; y++)
        {
            int sy0 = oy + y * side / dstSize;
            int sy1 = Math.Max(sy0 + 1, oy + (y + 1) * side / dstSize);
            sy1 = Math.Min(sy1, oy + side);
            for (var x = 0; x < dstSize; x++)
            {
                int sx0 = ox + x * side / dstSize;
                int sx1 = Math.Max(sx0 + 1, ox + (x + 1) * side / dstSize);
                sx1 = Math.Min(sx1, ox + side);

                double sumA = 0, sumR = 0, sumG = 0, sumB = 0;
                var count = 0;
                for (var sy = sy0; sy < sy1; sy++)
                {
                    var row = sy * src.Stride;
                    for (var sx = sx0; sx < sx1; sx++)
                    {
                        int at = row + sx * 4;
                        if (at + 3 >= src.Bgra.Length) continue;
                        double a = src.Bgra[at + 3];
                        sumA += a;
                        sumB += src.Bgra[at] * a;
                        sumG += src.Bgra[at + 1] * a;
                        sumR += src.Bgra[at + 2] * a;
                        count++;
                    }
                }
                int dst = (y * dstSize + x) * 4;
                if (count == 0 || sumA <= 0) continue;
                output[dst] = (byte)Math.Round(sumB / sumA);
                output[dst + 1] = (byte)Math.Round(sumG / sumA);
                output[dst + 2] = (byte)Math.Round(sumR / sumA);
                output[dst + 3] = (byte)Math.Round(sumA / count);
            }
        }
        return output;
    }

    /* ------------------------------------------------------------ magic / sizing */

    private static bool IsPng(byte[] b) =>
        b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47;

    private static bool IsIco(byte[] b) =>
        b.Length > 8 && b[0] == 0x00 && b[1] == 0x00 && b[2] == 0x01 && b[3] == 0x00;

    private static bool TryPngSize(byte[] png, out int width, out int height)
    {
        width = height = 0;
        if (!IsPng(png) || png.Length < 24) return false;
        width = (int)BigEndian32(png, 16);
        height = (int)BigEndian32(png, 20);
        return width > 0 && height > 0;
    }

    private static uint BigEndian32(byte[] bytes, int at) =>
        (uint)((bytes[at] << 24) | (bytes[at + 1] << 16) | (bytes[at + 2] << 8) | bytes[at + 3]);

    // Largest PNG entry inside an .ico, or null when the icon holds
    // only legacy BMP entries (Windows displays those fine as-is).
    private static byte[]? LargestPngInIco(byte[] ico)
    {
        if (!IsIco(ico) || ico.Length < 6) return null;
        int count = ico[4] | (ico[5] << 8);
        byte[]? best = null;
        var bestSize = 0;
        for (var i = 0; i < count; i++)
        {
            int at = 6 + i * 16;
            if (at + 16 > ico.Length) break;
            int size = ico[at] == 0 ? 256 : ico[at];
            uint bytesInRes = BitConverter.ToUInt32(ico, at + 8);
            uint offset = BitConverter.ToUInt32(ico, at + 12);
            if (offset + bytesInRes > (uint)ico.Length) continue;
            var data = ico.AsSpan((int)offset, (int)bytesInRes).ToArray();
            if (IsPng(data) && size > bestSize)
            {
                bestSize = size;
                best = data;
            }
        }
        return best;
    }

    /* ------------------------------------------------------------ launch argument */

    // First --app=<id> token among already-tokenized args (an app id is
    // plain ASCII, so a whitespace split of a redirected command line
    // is enough; surrounding quotes are trimmed).
    public static string? FindAppId(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            var token = (arg ?? "").Trim().Trim('"');
            if (!token.StartsWith(AppArgumentPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var id = token[AppArgumentPrefix.Length..].Trim().Trim('"');
            if (id.Length is > 0 and <= 64 && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
                return id;
        }
        return null;
    }

    /* ------------------------------------------------------------ shell COM */

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, out IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxPath);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotKey(out short pwHotkey);
        void SetHotKey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchMaxPath, out int piIcon, out uint pwShowCmd);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        void IsDirty();
        void Load(string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
