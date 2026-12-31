namespace BrowserUI.Services;

// Minimal daily file logging under %LOCALAPPDATA%\BrowserUI\logs.
// Never log URLs, query strings, tokens or any browsing content.
public static class AppLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var dir = Path.Combine(AppStore.DataDir, "logs");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"browserui-{DateTime.Now:yyyy-MM-dd}.log");
                File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");

                foreach (var file in Directory.GetFiles(dir, "browserui-*.log"))
                {
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-30))
                        File.Delete(file);
                }
            }
        }
        catch
        {
            // Logging must never affect the app.
        }
    }
}
