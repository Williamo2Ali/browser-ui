using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BrowserUI.Services;

// Pulls a website's own icon for a custom sidebar button (the sidebar
// page calls this when a website button is added/edited with the "auto"
// icon source). Sources, in order:
//   1. the <link rel="icon"> / apple-touch-icon declared by the site
//      itself (its homepage HTML, resolved against the page URL),
//   2. <origin>/favicon.ico,
//   3. DuckDuckGo's icon service, then Google's favicon service.
// Only real raster images (PNG/JPEG/GIF/ICO magic bytes, sane size) are
// accepted — the placeholder globes those services return for unknown
// hosts are rejected by size, and SVG is skipped because WinUI's
// BitmapImage cannot decode it in the sidebar strip. Returns null when
// nothing usable was found; callers fall back to the chosen Material
// icon / letter tile. Network failures never throw.
public static class SiteFaviconFetcher
{
    private const int MaxImageBytes = 256 * 1024;
    private const int MaxPageBytes = 512 * 1024;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(8);

    public static async Task<byte[]?> FetchAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var pageUri) ||
            pageUri.Scheme is not ("http" or "https"))
            return null;
        try
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
            };
            using var client = new HttpClient(handler) { Timeout = FetchTimeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("BrowserUI-SidebarIcon");

            // 1. The site's own declared icons, in document order.
            try
            {
                var page = await client.GetAsync(pageUri);
                if (page.IsSuccessStatusCode)
                {
                    string html = Encoding.UTF8.GetString(
                        await ReadLimitedAsync(page, MaxPageBytes));
                    foreach (var href in DeclaredIconHrefs(html))
                    {
                        if (!Uri.TryCreate(pageUri, href, out var iconUri)) continue;
                        if (iconUri.Scheme is not ("http" or "https")) continue;
                        var bytes = await DownloadImageAsync(client, iconUri, minBytes: 100);
                        if (bytes is not null) return bytes;
                    }
                }
            }
            catch { /* fall through to the well-known locations */ }

            string origin = pageUri.GetLeftPart(UriPartial.Authority);

            // 2. <origin>/favicon.ico — the oldest convention, still the
            //    most common real favicon.
            var ico = await DownloadImageAsync(
                client, new Uri(origin + "/favicon.ico"), minBytes: 100);
            if (ico is not null) return ico;

            // 3. Icon services (their unknown-host placeholder is a small
            //    generic globe, hence the larger minimum size).
            var duck = await DownloadImageAsync(
                client,
                new Uri($"https://icons.duckduckgo.com/ip3/{pageUri.Host}.ico"),
                minBytes: 800);
            if (duck is not null) return duck;

            return await DownloadImageAsync(
                client,
                new Uri("https://www.google.com/s2/favicons?domain_url=" +
                        Uri.EscapeDataString(origin) + "&sz=128"),
                minBytes: 800);
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> DeclaredIconHrefs(string html)
    {
        foreach (Match link in Regex.Matches(html, "<link\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            string tag = link.Value;
            var rel = Regex.Match(tag, "rel\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase);
            if (!rel.Success) continue;
            string relValue = rel.Groups[1].Value.ToLowerInvariant();
            if (!relValue.Contains("icon")) continue;
            var href = Regex.Match(tag, "href\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase);
            if (href.Success && href.Groups[1].Value.Length > 0)
                yield return href.Groups[1].Value.Trim();
        }
    }

    // Best icon for an installed app (the wizard calls this so the
    // shortcut/window/tray icon is crisp at desktop sizes instead of
    // the 16px tab favicon). Priority is deliberately NOT pure size:
    // the site's OWN icons (declared links, then /favicon.ico) win
    // whenever they are at least 64px, because third-party services
    // happily return a generic placeholder — Google's "G"/globe — at
    // 256px for subdomains and unknown hosts, which must never beat
    // the site's real (even smaller) icon. Services are consulted only
    // below 64px, accepted at 64px+, and their tiny placeholders
    // (<32px, the unknown-host globe) are rejected outright. Returns
    // null when nothing usable was found; callers keep what they have.
    public static async Task<byte[]?> FetchBestAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var pageUri) ||
            pageUri.Scheme is not ("http" or "https"))
            return null;

        byte[]? siteBest = null;
        var siteDim = 0;
        void ConsiderSite(byte[]? bytes)
        {
            if (bytes is null) return;
            var dim = ImageMaxDimension(bytes);
            if (dim > siteDim) { siteDim = dim; siteBest = bytes; }
        }

        try
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
            };
            using var client = new HttpClient(handler) { Timeout = FetchTimeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("BrowserUI-AppIcon");

            // 1. The site's own declared icons (largest wins).
            try
            {
                var page = await client.GetAsync(pageUri);
                if (page.IsSuccessStatusCode)
                {
                    string html = Encoding.UTF8.GetString(
                        await ReadLimitedAsync(page, MaxPageBytes));
                    var taken = 0;
                    foreach (var href in DeclaredIconHrefs(html))
                    {
                        if (taken++ >= 8) break;
                        if (!Uri.TryCreate(pageUri, href, out var iconUri)) continue;
                        if (iconUri.Scheme is not ("http" or "https")) continue;
                        ConsiderSite(await DownloadImageAsync(client, iconUri, minBytes: 100, maxBytes: 1024 * 1024));
                    }
                }
            }
            catch { /* fall through to the well-known locations */ }

            string origin = pageUri.GetLeftPart(UriPartial.Authority);

            // 2. The site's own /favicon.ico.
            ConsiderSite(await DownloadImageAsync(client,
                new Uri(origin + "/favicon.ico"), minBytes: 100, maxBytes: 1024 * 1024));

            if (siteDim >= 64) return siteBest;

            // 3. Icon services, only as a low-resolution fallback filler.
            byte[]? serviceBest = null;
            var serviceDim = 0;
            void ConsiderService(byte[]? bytes)
            {
                if (bytes is null) return;
                var dim = ImageMaxDimension(bytes);
                if (dim >= 32 && dim > serviceDim) { serviceDim = dim; serviceBest = bytes; }
            }
            ConsiderService(await DownloadImageAsync(client,
                new Uri("https://www.google.com/s2/favicons?domain_url=" +
                        Uri.EscapeDataString(origin) + "&sz=256"),
                minBytes: 800, maxBytes: 1024 * 1024));
            if (serviceDim < 64)
            {
                ConsiderService(await DownloadImageAsync(client,
                    new Uri($"https://icons.duckduckgo.com/ip3/{pageUri.Host}.ico"),
                    minBytes: 800, maxBytes: 1024 * 1024));
            }

            if (serviceDim >= 64) return serviceBest;
            return siteBest ?? serviceBest;
        }
        catch
        {
            return siteBest;
        }
    }

    // Largest side (px) of a raster image: PNG IHDR, GIF logical screen,
    // the biggest entry of an ICO, or the first JPEG SOF segment.
    private static int ImageMaxDimension(byte[] bytes)
    {
        if (bytes.Length < 4) return 0;
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            if (bytes.Length < 24) return 0;
            var w = BigEndian32(bytes, 16);
            var h = BigEndian32(bytes, 20);
            return (int)Math.Max(w, h);
        }
        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F')
        {
            if (bytes.Length < 10) return 0;
            int w = bytes[4] | (bytes[5] << 8);
            int h = bytes[6] | (bytes[7] << 8);
            return Math.Max(w, h);
        }
        if (bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0x01 && bytes[3] == 0x00)
        {
            if (bytes.Length < 6) return 0;
            int count = bytes[4] | (bytes[5] << 8);
            var max = 0;
            for (var i = 0; i < count; i++)
            {
                int at = 6 + i * 16;
                if (at >= bytes.Length) break;
                max = Math.Max(max, bytes[at] == 0 ? 256 : bytes[at]);
            }
            return max;
        }
        if (bytes.Length >= 30 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' &&
            bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            // WebP canvas size: VP8X stores (size-1) as 24-bit LE at
            // 24/27; VP8L packs 14-bit (size-1) fields after its 0x2F
            // signature; lossy VP8 carries the frame size at 26/28.
            string fourCc = Encoding.ASCII.GetString(bytes, 12, 4);
            if (fourCc == "VP8X" && bytes.Length >= 30)
            {
                int w = 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
                int h = 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16));
                return Math.Max(w, h);
            }
            if (fourCc == "VP8L" && bytes.Length >= 25 && bytes[20] == 0x2F)
            {
                int bits = bytes[21] | (bytes[22] << 8) | (bytes[23] << 16) | (bytes[24] << 24);
                return Math.Max((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1);
            }
            if (fourCc == "VP8 " && bytes.Length >= 34)
            {
                int w = (bytes[26] | (bytes[27] << 8)) & 0x3FFF;
                int h = (bytes[28] | (bytes[29] << 8)) & 0x3FFF;
                return Math.Max(w, h);
            }
            return 0;
        }
        if (bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var at = 2;
            while (at + 9 < bytes.Length)
            {
                if (bytes[at] != 0xFF) { at++; continue; }
                int marker = bytes[at + 1];
                bool sof = marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC);
                if (sof)
                {
                    int h = (bytes[at + 5] << 8) | bytes[at + 6];
                    int w = (bytes[at + 7] << 8) | bytes[at + 8];
                    return Math.Max(w, h);
                }
                if (marker is 0xD9 or 0xDA) break;
                int segment = (bytes[at + 2] << 8) | bytes[at + 3];
                if (segment < 2) break;
                at += 2 + segment;
            }
        }
        return 0;
    }

    private static uint BigEndian32(byte[] bytes, int at) =>
        (uint)((bytes[at] << 24) | (bytes[at + 1] << 16) | (bytes[at + 2] << 8) | bytes[at + 3]);

    private static async Task<byte[]?> DownloadImageAsync(HttpClient client, Uri uri, int minBytes, int maxBytes = MaxImageBytes)
    {
        try
        {
            using var response = await client.GetAsync(uri);
            if (!response.IsSuccessStatusCode) return null;
            string contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (contentType.Length > 0 && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && !contentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
                && !contentType.Equals("image/x-icon", StringComparison.OrdinalIgnoreCase))
                return null;
            byte[] bytes = await ReadLimitedAsync(response, maxBytes);
            return bytes.Length >= minBytes && HasRasterMagic(bytes) ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasRasterMagic(byte[] bytes)
    {
        if (bytes.Length < 4) return false;
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true; // PNG
        if (bytes[0] == 0xFF && bytes[1] == 0xD8) return true; // JPEG
        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F') return true; // GIF
        if (bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0x01 && bytes[3] == 0x00) return true; // ICO
        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P') return true; // WEBP
        return false;
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int maxBytes)
    {
        using var stream = await response.Content.ReadAsStreamAsync();
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            memory.Write(buffer, 0, read);
            if (memory.Length >= maxBytes) break;
        }
        return memory.ToArray();
    }
}
