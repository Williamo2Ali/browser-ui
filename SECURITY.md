# Security Policy

Browser UI is beta software distributed without code signing. Only the
latest release is supported with fixes.

## Reporting a vulnerability

Please report security vulnerabilities privately through GitHub's private
vulnerability reporting on this repository (Security → Report a
vulnerability), instead of opening a public issue. Please do not include
real passwords, tokens, cookies, or personal browsing data in a report —
use synthetic examples.

We will acknowledge the report and work on a fix before any public
disclosure.

## Scope notes

- The encrypted vault (AES-256-GCM) and the WKeepass password manager use
  custom cryptography that has not yet had an independent audit.
- The DevTools page can inspect cookies/tokens of pages you open, on
  request only; treat any build you did not build yourself with caution,
  and verify downloads against the official release page.

---

**بالعربية:** للإبلاغ عن ثغرة أمنية استخدم الإبلاغ الخاص في GitHub
(Security → Report a vulnerability) بدل issue علني، وبلا أي بيانات حقيقية
(كلمات مرور/توكنات) في التقرير. تُدعم آخر نسخة فقط، والتطبيق — وخصوصًا
خزنة التشفير وWKeepass — تجريبي بلا تدقيق أمني خارجي بعد.
