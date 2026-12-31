using BrowserUI.Services;
using Xunit;

// The seed importer feeds the shared (global.db) bookmarks table, so its
// folder handling, de-duplication and scheme filtering are covered here
// without the UI.
public sealed class BookmarkHtmlImporterTests
{
    private const string SampleHtml = """
        <!DOCTYPE NETSCAPE-Bookmark-file-1>
        <DL><p>
            <DT><H3>AI</H3>
            <DL><p>
                <DT><A HREF="https://example.com/?a=1&amp;b=2">Fish &amp; Chips</A>
                <DT><A HREF="https://example.com/?a=1&amp;b=2">Duplicate entry</A>
                <DT><A HREF="chrome://settings/privacy">Settings</A>
                <DT><A HREF="chrome-native://newtab/">New tab</A>
                <DT><A HREF="http://localhost:3000/">Local &lt;dev&gt;</A>
            </DL><p>
        </DL><p>
        """;

    [Fact]
    public void ParseDecodesDeduplicatesAndSkipsNonWebUrls()
    {
        var parsed = BookmarksHtmlImporter.Parse(SampleHtml);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Fish & Chips", parsed[0].Title);
        Assert.Equal("https://example.com/?a=1&b=2", parsed[0].Url);
        Assert.Equal(new[] { "AI" }, parsed[0].FolderPath);
        Assert.Equal("Local <dev>", parsed[1].Title);
        Assert.Equal("http://localhost:3000/", parsed[1].Url);
        Assert.Equal(new[] { "AI" }, parsed[1].FolderPath);
    }

    [Fact]
    public void ParseKeepsNestedFolderPathsAndRootBookmarks()
    {
        const string html = """
            <!DOCTYPE NETSCAPE-Bookmark-file-1>
            <DL><p>
                <DT><H3 ADD_DATE="1" PERSONAL_TOOLBAR_FOLDER="true">Bookmarks bar</H3>
                <DL><p>
                    <DT><H3 ADD_DATE="1">React Learning</H3>
                    <DL><p>
                        <DT><H3 ADD_DATE="1">Codevolution</H3>
                        <DL><p>
                            <DT><A HREF="https://example.com/react">React</A>
                        </DL><p>
                    </DL><p>
                    <DT><A HREF="https://example.com/loose">Loose in bar</A>
                </DL><p>
                <DT><H3 ADD_DATE="1">API</H3>
                <DL><p>
                    <DT><A HREF="https://example.com/hub">Hub</A>
                </DL><p>
                <DT><A HREF="https://example.com/root">Root link</A>
            </DL><p>
            """;

        var parsed = BookmarksHtmlImporter.Parse(html);

        Assert.Equal(4, parsed.Count);
        Assert.Equal(new[] { "Bookmarks bar", "React Learning", "Codevolution" }, parsed[0].FolderPath);
        Assert.Equal(new[] { "Bookmarks bar" }, parsed[1].FolderPath);
        Assert.Equal(new[] { "API" }, parsed[2].FolderPath);
        Assert.Empty(parsed[3].FolderPath);
        Assert.Equal("Root link", parsed[3].Title);
    }

    [Fact]
    public void ParseKeepsSameUrlInDifferentFoldersButCollapsesSameFolderDuplicates()
    {
        const string html = """
            <DL><p>
                <DT><H3>Imported</H3>
                <DL><p>
                    <DT><A HREF="https://example.com/page">In Imported</A>
                    <DT><A HREF="https://example.com/page">Same folder again</A>
                </DL><p>
                <DT><A HREF="https://example.com/page">At root</A>
            </DL><p>
            """;

        var parsed = BookmarksHtmlImporter.Parse(html);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(new[] { "Imported" }, parsed[0].FolderPath);
        Assert.Empty(parsed[1].FolderPath);
    }

    [Fact]
    public void ParseFoldersIncludesEmptyFoldersInEncounterOrder()
    {
        const string html = """
            <DL><p>
                <DT><H3>Outer</H3>
                <DL><p>
                    <DT><H3>Empty One</H3>
                    <DL><p>
                    </DL><p>
                    <DT><A HREF="https://example.com/a">A</A>
                </DL><p>
                <DT><H3>Second</H3>
                <DL><p>
                    <DT><A HREF="https://example.com/b">B</A>
                </DL><p>
            </DL><p>
            """;

        var folders = BookmarksHtmlImporter.ParseFolders(html);

        Assert.Equal(3, folders.Count);
        Assert.Equal(new[] { "Outer" }, folders[0]);
        Assert.Equal(new[] { "Outer", "Empty One" }, folders[1]);
        Assert.Equal(new[] { "Second" }, folders[2]);
    }

    [Fact]
    public void ParseEmptyInputReturnsNoBookmarks()
    {
        Assert.Empty(BookmarksHtmlImporter.Parse(""));
    }
}
