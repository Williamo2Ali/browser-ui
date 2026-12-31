using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BrowserUI.Services;

// Registers ".wbpage" for the CURRENT Windows user only (HKCU\Software\Classes,
// no administrator rights). Idempotent: it rewrites the keys only when the
// registered command no longer points at this exe (moved/rebuilt build), so it
// is safe to call on every startup.
//
// The same keys are available as tools/register-wbpage.reg for a manual setup.
public static class FileAssociation
{
    private const string Extension = ".wbpage";
    private const string ProgId = "BrowserUI.WebPage";
    private const string ClassesRoot = @"Software\Classes";
    private const string FriendlyName = "Browser UI Web Page";
    private const string ContentType = "application/x-browserui-webpage";

    private const int SHCNE_ASSOCCHANGED = 0x08000000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static void EnsureRegistered()
    {
        try
        {
            var exe = Environment.ProcessPath;
            // `dotnet BrowserUI.dll` would register dotnet.exe: only the real exe.
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe) ||
                !Path.GetFileName(exe).Equals("BrowserUI.exe", StringComparison.OrdinalIgnoreCase))
                return;

            string command = $"\"{exe}\" \"%1\"";
            if (IsCurrent(command)) return;

            Register(exe, command);
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            AppLog.Write($"File association registration failed {ex.GetType().Name}");
        }
    }

    // Removes every key written by EnsureRegistered (for an uninstall step).
    public static void Unregister()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{ClassesRoot}\{Extension}", false);
            Registry.CurrentUser.DeleteSubKeyTree($@"{ClassesRoot}\{ProgId}", false);
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            AppLog.Write($"File association removal failed {ex.GetType().Name}");
        }
    }

    private static bool IsCurrent(string command)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\{ProgId}\shell\open\command");
        var registered = key?.GetValue("") as string;
        return string.Equals(registered, command, StringComparison.OrdinalIgnoreCase);
    }

    private static void Register(string exe, string command)
    {
        // .wbpage -> ProgId
        using (var ext = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\{Extension}"))
        {
            ext.SetValue("", ProgId);
            ext.SetValue("Content Type", ContentType);
            using var withProgIds = ext.CreateSubKey("OpenWithProgids");
            withProgIds.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
        }

        // ProgId: name, icon, open command
        string iconPath = Path.Combine(Path.GetDirectoryName(exe)!, "Assets", "browser.ico");
        string icon = File.Exists(iconPath) ? iconPath : $"{exe},0";

        using (var prog = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\{ProgId}"))
        {
            prog.SetValue("", FriendlyName);
            prog.SetValue("FriendlyTypeName", FriendlyName);

            using (var defaultIcon = prog.CreateSubKey("DefaultIcon"))
                defaultIcon.SetValue("", icon);

            using (var open = prog.CreateSubKey(@"shell\open"))
            {
                open.SetValue("", "Open");
                open.SetValue("Icon", icon);
                using var cmd = open.CreateSubKey("command");
                cmd.SetValue("", command);
            }
        }

        // Lets "Open with" list the app for this extension.
        using (var app = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\Applications\BrowserUI.exe"))
        {
            app.SetValue("FriendlyAppName", "Browser UI");
            using (var cmd = app.CreateSubKey(@"shell\open\command"))
                cmd.SetValue("", command);
            using (var types = app.CreateSubKey("SupportedTypes"))
                types.SetValue(Extension, "");
        }
    }
}
