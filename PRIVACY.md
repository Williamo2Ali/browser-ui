# Privacy — سياسة الخصوصية

Browser UI is a local-first browser: there is no Browser UI account, server,
analytics, or telemetry. Your browsing data stays on your own machine.

## What is stored locally

All data lives in `%LOCALAPPDATA%\BrowserUI\`:

- `global.db` — accounts registry, settings, and site permissions (SQLite).
- `vaults\<id>\repo.dcrepo` — each account's encrypted SQLite vault
  (apps, bookmarks, history, restored tabs). The vault password is optional;
  without one the vault key is stored in plain form inside the file
  (obfuscation, not protection).
- `webview-data\` — WebView2 profile data (cookies/sessions). Never copied
  into any Browser UI database and never included in backups.
- WKeepass entries live inside the account vault under a separate,
  mandatory master password that is never stored. WKeepass locks
  automatically after 5 minutes of inactivity.

The crash log is local and records only exception type/HResult/stack frames —
deliberately no URLs or page content.

Uninstalling Browser UI intentionally keeps `%LOCALAPPDATA%\BrowserUI`
untouched; delete that folder yourself to erase everything.

## Network requests the app itself initiates

- The pages, downloads, and media you request while browsing.
- Security blocklists (phishing/malware host lists), refreshed at most
  once a day.
- Site icons (favicons), fetched from the sites themselves or public icon
  services, when you add a site/app.
- Page translation, only when you use that feature, via public translation
  endpoints.

## Unsigned builds

Release installers are not code-signed, so Windows SmartScreen may show an
"unknown publisher" warning. Only download from the project's official
release page.

## Beta notice

Browser UI — including the WKeepass password manager and its custom
encryption — has not had an independent security audit yet. Treat it as
beta software and keep backups of anything important.

---

**بالعربية باختصار:** التطبيق محلي بالكامل — لا حساب ولا خادم ولا تتبّع ولا
تحليلات؛ بياناتك في `%LOCALAPPDATA%\BrowserUI` على جهازك فقط. الطلبات
الخارجية تقتصر على الصفحات التي تفتحها، قوائم الحظر الأمنية، أيقونات
المواقع عند إضافتها، والترجمة عند استخدامها. سجل الأعطال محلي ولا يحتوي
روابط أو محتوى صفحات. إلغاء التثبيت لا يحذف بياناتك — احذف مجلد
`%LOCALAPPDATA%\BrowserUI` يدويًا للإزالة الكاملة. المثبّت غير موقّع
رقميًا، ومدير كلمات المرور WKeepass في مرحلة تجريبية بلا تدقيق أمني خارجي بعد.
