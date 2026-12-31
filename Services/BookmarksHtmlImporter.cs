using System.Net;
using System.Text.RegularExpressions;

namespace BrowserUI.Services;

// Parses a Netscape bookmark file (the standard HTML export produced by
// Chrome's bookmark manager) into a title/url list that keeps the folder
// tree: FolderPath is the chain of folder names containing the bookmark,
// outermost first (empty for a bookmark at the root). The same URL may
// appear in different folders (Chrome allows that); exact duplicates
// (same folder + same URL) are collapsed.
public static partial class BookmarksHtmlImporter
{
    // The seed export kept next to the project during development. The
    // current file is MyBookMark.txt; the older Chrome export name stays
    // as a fallback so an existing copy is still found.
    public const string SeedFileName = "MyBookMark.txt";

    private static readonly string[] SeedFileNames =
        { SeedFileName, "bookmarks_12_20_26.html", "bookmarks.html" };

    // One pass over the structural tokens, in document order: a folder
    // header (<H3>) is followed by its <DL> list; </DL> closes the list
    // on top of the stack. The outermost <DL> has no header and acts as
    // the unnamed root.
    [GeneratedRegex(
        "<DL\\b[^>]*>|</DL\\s*>|<H3\\b[^>]*>(.*?)</H3>|<A\\b[^>]*?\\bHREF\\s*=\\s*\"([^\"]*)\"[^>]*>(.*?)</A>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex BookmarkTokenRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    public sealed record ImportedBookmark(string Title, string Url, IReadOnlyList<string> FolderPath);

    public static List<ImportedBookmark> Parse(string html) => ParseInternal(html).Bookmarks;

    // Every folder path in the file, in encounter order — including
    // folders that hold no bookmark (Chrome exports those too).
    public static List<IReadOnlyList<string>> ParseFolders(string html) => ParseInternal(html).Folders;

    private static (List<ImportedBookmark> Bookmarks, List<IReadOnlyList<string>> Folders) ParseInternal(string html)
    {
        var results = new List<ImportedBookmark>();
        var folders = new List<IReadOnlyList<string>>();
        var seenFolders = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(html)) return (results, folders);

        var stack = new List<string>(); // "" marks an unnamed list (root)
        string? pendingFolder = null;

        foreach (Match match in BookmarkTokenRegex().Matches(html))
        {
            string token = match.Value;
            if (token.StartsWith("</DL", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if (token.StartsWith("<DL", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(pendingFolder))
                {
                    var path = stack.Where(s => s.Length > 0).ToList();
                    path.Add(pendingFolder);
                    if (seenFolders.Add(string.Join("\u001f", path)))
                        folders.Add(path);
                }
                stack.Add(pendingFolder ?? "");
                pendingFolder = null;
                continue;
            }
            if (token.StartsWith("<H3", StringComparison.OrdinalIgnoreCase))
            {
                pendingFolder = CleanText(match.Groups[1].Value);
                continue;
            }

            // <A HREF=...>title</A>
            string url = WebUtility.HtmlDecode(match.Groups[2].Value).Trim();
            if (!IsWebUrl(url)) continue;

            var folderPath = stack.Where(s => s.Length > 0).ToList();
            string key = string.Join("\u001f", folderPath) + "\u001e" + url;
            if (!seen.Add(key)) continue;

            string title = CleanText(match.Groups[3].Value);
            if (title.Length == 0) title = url;
            results.Add(new ImportedBookmark(title, url, folderPath));
        }
        return (results, folders);
    }

    private static string CleanText(string html)
    {
        string title = WebUtility.HtmlDecode(TagRegex().Replace(html, " ")).Trim();
        return string.Join(" ", title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool IsWebUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // The seed export lives in the project's plan folder during
    // development; walk up from the executable / working directory to
    // find it. Returns null when the app runs away from the project tree
    // (no import then).
    public static string? FindSeedFile()
    {
        foreach (string root in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            string? dir = root;
            for (int i = 0; i < 10 && !string.IsNullOrEmpty(dir); i++)
            {
                foreach (string name in SeedFileNames)
                {
                    string[] candidates =
                    {
                        Path.Combine(dir, "plan", name),
                        Path.Combine(dir, "Browser UI", "plan", name),
                        Path.Combine(dir, name),
                    };
                    foreach (string candidate in candidates)
                    {
                        if (File.Exists(candidate)) return candidate;
                    }
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        return null;
    }
}
