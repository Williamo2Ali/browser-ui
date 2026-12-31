using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;

namespace BrowserUI.Services;

// Windows 11 26H2 (build 26300, webauthn.dll 26100.9278) fails accounts.google.com
// conditional passkey sign-in with 0x8009000B after the PIN is accepted, because
// Google's conditional-UI request carries PRF salts (hmac-secret) that Ngc cannot
// evaluate for Windows Hello credentials. The same assertion without PRF succeeds.
// This guard only strips the optional PRF extension from conditional requests on
// accounts.google.com, at document creation, in page memory only: the assertion,
// user verification, RP binding and explicit passkey flows are unchanged.
// Remove once the Windows WebAuthN PRF failure is fixed upstream.
public static class PasskeyGuard
{
    private const string Script = """
        (() => {
          if (location.hostname !== 'accounts.google.com') return;
          const credentials = navigator.credentials;
          if (!credentials || credentials.get.__browserUiPasskeyGuard) return;
          const originalGet = credentials.get.bind(credentials);
          const guardedGet = (options) => {
            try {
              if (options && options.mediation === 'conditional'
                  && options.publicKey && options.publicKey.extensions
                  && 'prf' in options.publicKey.extensions) {
                const publicKey = { ...options.publicKey, extensions: { ...options.publicKey.extensions } };
                delete publicKey.extensions.prf;
                return originalGet({ ...options, publicKey });
              }
            } catch (e) { /* fall through with the original request unchanged */ }
            return originalGet(options);
          };
          try { Object.defineProperty(guardedGet, 'name', { value: 'get' }); } catch (e) {}
          try {
            Object.defineProperty(credentials, 'get', { value: guardedGet, writable: true, configurable: true });
            Object.defineProperty(guardedGet, '__browserUiPasskeyGuard', { value: true });
          } catch (e) {}
        })();
        """;

    // CoreWebView2 -> id returned by AddScriptToExecuteOnDocumentCreatedAsync.
    private static readonly ConditionalWeakTable<CoreWebView2, string> RegisteredIds = new();

    public static async Task AttachAsync(CoreWebView2 core)
    {
        if (RegisteredIds.TryGetValue(core, out _)) return;
        try
        {
            var scriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(Script);
            if (!RegisteredIds.TryAdd(core, scriptId))
                core.RemoveScriptToExecuteOnDocumentCreated(scriptId);
        }
        catch (Exception ex)
        {
            AppLog.Write($"PasskeyGuard attach failed {ex.GetType().Name}");
        }
    }
}
