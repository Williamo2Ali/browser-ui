using System.Runtime.InteropServices;

namespace BrowserUI.Services;

// Per-app Windows AppUserModelId (AUMID) for installed-app windows and
// their shortcuts.
//
// Why: every window of this process otherwise shares the default
// process AUMID, so the taskbar groups the main Browser UI window and
// all app windows under ONE button — and that button adopts the icon
// of an app window (e.g. a Google app's "G"), making Browser UI itself
// look like a Google app on the taskbar. Giving each app window its
// own AUMID (BrowserUI.App.<entry id>) and stamping the SAME AUMID
// into its .lnk property store makes Explorer treat it as a distinct
// app: its own taskbar button, with its own icon, pinnable as itself.
// The main window keeps the default (exe-based) AUMID untouched, so
// its existing pinning behaviour and browser.ico icon are unchanged.
public static class AppUserModelId
{
    private static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDB2AA442796");

    // PKEY_AppUserModel_ID = {F29F85E0-4FF9-1068-AB91-08002B27B3B4}, 4
    private static readonly PropertyKey AppUserModelIdKey = new()
    {
        fmtid = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3B4"),
        pid = 4,
    };

    // Explicit process AUMID, set once before any window is created
    // (Chrome-style): the main window's taskbar button is then
    // identified by this AUMID and resolves its icon from the exe
    // (browser.ico) instead of grouping under whatever app window
    // was opened last. Per-window stamping below is kept for builds
    // where the window property store exists; where it does not
    // (E_NOINTERFACE), this process identity is what keeps the main
    // button's icon stable.
    public static void SetProcessExplicitAumid(string aumid)
    {
        try
        {
            int hr = SetCurrentProcessExplicitAppUserModelID(aumid);
            AppLog.Write($"Process AUMID hr=0x{hr:X8}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"Process AUMID failed {ex.GetType().Name}");
        }
    }

    public static string ForApp(string? entryId)
    {
        var safe = new string((entryId ?? "").Select(c =>
            char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '.').ToArray());
        if (safe.Length == 0) safe = "app";
        if (safe.Length > 100) safe = safe[..100];
        return "BrowserUI.App." + safe;
    }

    // Stamp the AUMID onto a live window's property store. Call before
    // activating the window so the taskbar groups it correctly from
    // the first frame. Failures are silent (grouping only).
    public static void ApplyToWindow(IntPtr hwnd, string aumid)
    {
        if (hwnd == IntPtr.Zero) return;
        IPropertyStore? store = null;
        try
        {
            var iid = IID_IPropertyStore;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0 || store is null) return;
            SetOnStore(store, aumid);
        }
        catch (Exception ex)
        {
            AppLog.Write($"AUMID window failed {ex.GetType().Name}");
        }
        finally
        {
            if (store is not null && Marshal.IsComObject(store)) Marshal.ReleaseComObject(store);
        }
    }

    // Stamp the AUMID onto a saved .lnk file's property store (the
    // belt-and-braces companion to TrySetOnLinkObject, which sets it
    // on the link object before saving). Failures are silent.
    public static void ApplyToShortcut(string path, string aumid)
    {
        IPropertyStore? store = null;
        try
        {
            var iid = IID_IPropertyStore;
            if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, ref iid, out store) != 0 || store is null)
                return;
            SetOnStore(store, aumid);
        }
        catch (Exception ex)
        {
            AppLog.Write($"AUMID shortcut failed {ex.GetType().Name}");
        }
        finally
        {
            if (store is not null && Marshal.IsComObject(store)) Marshal.ReleaseComObject(store);
        }
    }

    // Stamp the AUMID on a not-yet-saved IShellLink object (shell links
    // expose IPropertyStore; values set before IPersistFile.Save are
    // persisted into the .lnk).
    internal static void TrySetOnLinkObject(object linkObject, string aumid)
    {
        try
        {
            if (linkObject is IPropertyStore store) SetOnStore(store, aumid);
        }
        catch (Exception ex)
        {
            AppLog.Write($"AUMID link failed {ex.GetType().Name}");
        }
    }

    private static void SetOnStore(IPropertyStore store, string aumid)
    {
        var key = AppUserModelIdKey;
        var value = new PropVariant
        {
            vt = 31, // VT_LPWSTR
            pointerValue = Marshal.StringToCoTaskMemUni(aumid),
        };
        try
        {
            store.SetValue(ref key, ref value);
            store.Commit();
        }
        finally
        {
            Marshal.FreeCoTaskMem(value.pointerValue);
        }
    }

    /* ------------------------------------------------------------ COM */

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr pointerValue;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDB2AA442796")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        uint GetCount(out uint cProps);
        uint GetAt(uint iProp, out PropertyKey pkey);
        uint GetValue(ref PropertyKey key, out PropVariant pv);
        uint SetValue(ref PropertyKey key, ref PropVariant pv);
        uint Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IPropertyStore? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string pszPath, IntPtr pbc, uint flags, ref Guid riid, out IPropertyStore? ppv);
}
