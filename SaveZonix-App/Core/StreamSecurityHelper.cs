using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zonix.Core;

public static class StreamSecurityHelper
{
    private static readonly string[] BlockedHostSuffixes =
    {
        ".localhost",
        ".local",
        ".internal",
        ".localdomain",
        ".nip.io",
        ".sslip.io",
        ".xip.io",
        ".localtest.me",
        ".lvh.me"
    };

    private static readonly HashSet<string> BlockedExactHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "ip6-localhost",
        "ip6-loopback",
        "localhost.localdomain",
        "metadata.google.internal",
        "metadata",
        "127.0.0.1",
        "::1",
        "::",
        "0.0.0.0",
        "localtest.me",
        "lvh.me"
    };

    /// <summary>
    /// Constant-time UTF-8 string comparison using fixed-length SHA-256 hashes.
    /// </summary>
    public static bool ConstantTimeEquals(string? a, string? b)
    {
        if (a == null || b == null) return false;
        byte[] hashA = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        byte[] hashB = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(hashA, hashB);
    }

    /// <summary>
    /// Validates whether a request Origin header is local desktop, chrome/edge extension, or trusted host.
    /// </summary>
    public static bool IsTrustedLocalOrigin(string? originHeader, string? requestHost = null)
    {
        if (string.IsNullOrWhiteSpace(originHeader)) return true; // Non-browser clients / native host / curl

        if (originHeader.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
            originHeader.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase) ||
            originHeader.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(originHeader, UriKind.Absolute, out var originUri))
            return false;

        if (originUri.Scheme != Uri.UriSchemeHttp && originUri.Scheme != Uri.UriSchemeHttps)
            return false;

        string originHost = originUri.DnsSafeHost.ToLowerInvariant();
        if (originHost is "localhost" or "127.0.0.1" or "::1" or "savezonix.onrender.com" or "savezonix-pro.vercel.app")
            return true;

        if (!string.IsNullOrWhiteSpace(requestHost))
        {
            var hostOnly = requestHost.Split(':')[0].Trim('[', ']').ToLowerInvariant();
            if (string.Equals(originHost, hostOnly, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static List<string> GetCandidateReferers(Uri uri, string? originalPageUrl = null)
    {
        var host = uri.DnsSafeHost.ToLowerInvariant();
        var full = uri.ToString().ToLowerInvariant();
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(originalPageUrl) &&
            !ContainsControlChars(originalPageUrl) &&
            Uri.TryCreate(originalPageUrl.Trim(), UriKind.Absolute, out var origUri) &&
            (origUri.Scheme == Uri.UriSchemeHttp || origUri.Scheme == Uri.UriSchemeHttps))
        {
            candidates.Add(origUri.AbsoluteUri);
            candidates.Add($"{origUri.Scheme}://{origUri.Authority}/");
        }

        // 1. Dynamic extraction from URL parameters (e.g. referer=force,.xhcdn.com,.xhamster1.desi)
        var refMatch = Regex.Match(full, @"referer=(?:force,)?([^/&]+)");
        if (refMatch.Success)
        {
            var raw = Uri.UnescapeDataString(refMatch.Groups[1].Value);
            var domains = raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var d in domains)
            {
                var cleanD = d.Trim().TrimStart('.');
                if (!string.IsNullOrEmpty(cleanD) &&
                    !ContainsControlChars(cleanD) &&
                    cleanD.Contains('.') &&
                    Uri.CheckHostName(cleanD) != UriHostNameType.Unknown)
                {
                    candidates.Add($"https://{cleanD}/");
                    candidates.Add($"https://www.{cleanD}/");
                }
            }
        }

        if (host.Contains("xhpingcdn") || host.Contains("xhcdn") || host.Contains("xhaccess") || host.Contains("xhamster") || full.Contains("xhamster"))
        {
            candidates.Add("https://xhamster.com/");
            candidates.Add("https://www.xhamster.com/");
            candidates.Add("https://xhamster1.desi/");
            candidates.Add("https://xhamster.desi/");
            candidates.Add("https://xhaccess.com/");
        }
        else if (host.Contains("phcdn") || host.Contains("okxxx") || host.Contains("ok.xxx") || full.Contains("ok.xxx") || full.Contains("okxxx"))
        {
            candidates.Add("https://okxxx1.com/");
            candidates.Add("https://www.okxxx1.com/");
            candidates.Add("https://hi.okxxx1.com/");
            candidates.Add("https://www.ok.xxx/");
            candidates.Add("https://ok.xxx/");
        }
        else if (host.Contains("phncdn") || host.Contains("pornhub") || full.Contains("pornhub"))
        {
            candidates.Add("https://www.pornhub.org/");
            candidates.Add("https://www.pornhub.com/");
            candidates.Add("https://pornhub.com/");
        }
        else if (host.Contains("spankbang") || host.Contains("sb-cd") || full.Contains("spankbang"))
        {
            candidates.Add("https://spankbang.com/");
        }
        else if (host.Contains("mat6tube") || host.Contains("mat6") || host.Contains("pvvstream") || full.Contains("mat6tube"))
        {
            candidates.Add("https://mat6tube.com/");
        }
        else if (host.Contains("xnxx") || full.Contains("xnxx"))
        {
            candidates.Add("https://www.xnxx.com/");
            candidates.Add("https://xnxx.com/");
        }
        else if (host.Contains("xvideos") || full.Contains("xvideos"))
        {
            candidates.Add("https://www.xvideos.com/");
            candidates.Add("https://xvideos.com/");
        }
        else if (host.Contains("pixelflix") || full.Contains("pixelflix"))
        {
            candidates.Add("https://pixelflix.cc/");
        }
        else if (host.Contains("hakunaymatata") || host.Contains("aoneroom") || host.Contains("moviebox") || full.Contains("vegamovies"))
        {
            candidates.Add("https://pixelflix.cc/");
            candidates.Add("https://embed.reelsdownload.online/");
            candidates.Add("https://h5.aoneroom.com/");
            candidates.Add("https://moviebox.ng/");
            candidates.Add(string.Empty);
        }
        else if (host.Contains("freepornvideo.sex") || full.Contains("freepornvideo.sex"))
        {
            candidates.Add("https://www.freepornvideo.sex/");
            candidates.Add("https://freepornvideo.sex/");
        }
        else if (host.Contains("area51") || full.Contains("area51"))
        {
            candidates.Add("https://area51.porn/");
            candidates.Add("https://www.area51.porn/");
        }
        else if (host.Contains("googlevideo"))
        {
            candidates.Add("https://www.youtube.com/");
            candidates.Add(string.Empty);
        }
        else if (host.Contains("youtube"))
        {
            candidates.Add("https://www.youtube.com/");
        }
        else if (host.Contains("instagram") || host.Contains("cdninstagram") || host.Contains("fbcdn"))
        {
            candidates.Add("https://www.instagram.com/");
        }

        candidates.Add($"{uri.Scheme}://{uri.Authority}/");
        candidates.Add(string.Empty);

        return candidates.Distinct().ToList();
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c)) return true;
        }
        return false;
    }

    /// <summary>
    /// Strict SSRF & Loopback Protection: Validates scheme, host syntax, literal IP ranges,
    /// blocked local/rebind domains, and any resolvable DNS records.
    /// </summary>
    public static bool IsSafePublicDownloadUrl(string? rawUrl, out string? errorMessage, bool allowBareYouTubeId = true)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            errorMessage = "URL cannot be empty.";
            return false;
        }

        string trimmed = rawUrl.Trim();
        if (ContainsControlChars(trimmed))
        {
            errorMessage = "URL contains invalid control characters.";
            return false;
        }

        if (allowBareYouTubeId && Regex.IsMatch(trimmed, @"^[a-zA-Z0-9_-]{11}$"))
        {
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            errorMessage = "Malformatted URL.";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            errorMessage = $"Restricted URL scheme '{uri.Scheme}'. Only HTTP and HTTPS are permitted.";
            return false;
        }

        string host = uri.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || BlockedExactHosts.Contains(host))
        {
            errorMessage = "Loopback, metadata, and localhost targets are strictly prohibited.";
            return false;
        }

        foreach (var suffix in BlockedHostSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Local or DNS-rebind hostnames are prohibited.";
                return false;
            }
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IsPrivateOrRestrictedIp(ip))
            {
                errorMessage = "Access to private, local, or cloud metadata IP addresses is prohibited.";
                return false;
            }
            return true;
        }

        // Best-effort synchronous DNS check: rejects hosts resolving locally while remaining safe when offline
        try
        {
            var resolved = Dns.GetHostAddresses(host);
            foreach (var addr in resolved)
            {
                if (IsPrivateOrRestrictedIp(addr))
                {
                    errorMessage = "Resolved target IP belongs to a prohibited private or loopback network.";
                    return false;
                }
            }
        }
        catch
        {
            // Runtime SocketsHttpHandler.ConnectCallback enforces actual connection-time IP verification
        }

        return true;
    }

    public static async Task<(bool Safe, string? ErrorMessage)> IsSafePublicDownloadUrlAsync(string? rawUrl, CancellationToken ct = default, bool allowBareYouTubeId = true)
    {
        if (!IsSafePublicDownloadUrl(rawUrl, out var syntaxError, allowBareYouTubeId))
            return (false, syntaxError);

        string trimmed = rawUrl!.Trim();
        if (allowBareYouTubeId && Regex.IsMatch(trimmed, @"^[a-zA-Z0-9_-]{11}$"))
            return (true, null);

        var uri = new Uri(trimmed, UriKind.Absolute);
        string host = uri.DnsSafeHost.Trim().TrimEnd('.');
        if (IPAddress.TryParse(host, out _)) return (true, null);

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct);
            if (addresses.Length == 0)
                return (false, "Host resolved to no IP addresses.");

            foreach (var addr in addresses)
            {
                if (IsPrivateOrRestrictedIp(addr))
                    return (false, "Access to private, local, or cloud metadata IP addresses is prohibited.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"DNS resolution failed: {ex.Message}");
        }

        return (true, null);
    }

    /// <summary>
    /// Creates an HttpClient with standard TLS validation and SSRF-pinned ConnectCallback.
    /// Manual redirect handling validates every redirect hop against SSRF rules.
    /// </summary>
    public static HttpClient CreatePublicHttpClient(
        TimeSpan? timeout = null,
        CookieContainer? cookieContainer = null,
        bool allowAutoRedirect = false)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
            },
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = cookieContainer != null,
            CookieContainer = cookieContainer ?? new CookieContainer(),
            AllowAutoRedirect = allowAutoRedirect,
            MaxConnectionsPerServer = 200,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ValidatePublicConnectAsync
        };

        var client = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Accept", "*/*");
        client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
        return client;
    }

    /// <summary>
    /// Executes an HTTP request while manually validating every 3xx redirect Location against SSRF policy.
    /// </summary>
    public static async Task<HttpResponseMessage> SendPublicWithSafeRedirectsAsync(
        HttpClient client,
        Func<Uri, HttpRequestMessage> requestFactory,
        Uri initialUri,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseHeadersRead,
        CancellationToken ct = default,
        int maxRedirects = 5)
    {
        Uri currentUri = initialUri;
        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            if (!IsSafePublicDownloadUrl(currentUri.AbsoluteUri, out var err, allowBareYouTubeId: false))
                throw new InvalidOperationException(err ?? "Blocked unsafe redirect target.");

            using var req = requestFactory(currentUri);
            var resp = await client.SendAsync(req, completionOption, ct);

            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                Uri nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(currentUri, resp.Headers.Location);
                resp.Dispose();

                if (!IsSafePublicDownloadUrl(nextUri.AbsoluteUri, out var redirectErr, allowBareYouTubeId: false))
                    throw new InvalidOperationException(redirectErr ?? "Blocked unsafe redirect target.");

                currentUri = nextUri;
                continue;
            }

            return resp;
        }

        throw new HttpRequestException($"Exceeded maximum redirect count ({maxRedirects}).");
    }

    private static async ValueTask<Stream> ValidatePublicConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host.Trim().TrimEnd('.');
        IPAddress[] addresses;

        if (IPAddress.TryParse(host, out var literalIp))
        {
            addresses = new[] { literalIp };
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
            if (addresses.Length == 0)
                throw new HttpRequestException($"DNS resolution returned no addresses for {host}.");
        }

        foreach (var addr in addresses)
        {
            if (IsPrivateOrRestrictedIp(addr))
                throw new HttpRequestException($"Blocked connection to private/restricted IP address ({addr}) for host {host}.");
        }

        Exception? lastEx = null;
        foreach (var addr in addresses)
        {
            var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(addr, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastEx = ex;
            }
        }

        throw lastEx ?? new HttpRequestException($"Failed to connect to {host}:{context.DnsEndPoint.Port}.");
    }

    public static bool IsPrivateOrRestrictedIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] bytes = ip.GetAddressBytes();
            if (bytes[0] == 10) return true; // 10.0.0.0/8
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true; // 172.16.0.0/12
            if (bytes[0] == 192 && bytes[1] == 168) return true; // 192.168.0.0/16
            if (bytes[0] == 169 && bytes[1] == 254) return true; // 169.254.0.0/16 link-local / IMDS
            if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return true; // 100.64.0.0/10 CGNAT
            if (bytes[0] == 127) return true; // 127.0.0.0/8 loopback
            if (bytes[0] == 0) return true; // 0.0.0.0/8
            if (bytes[0] >= 224) return true; // Multicast & broadcast (224.0.0.0 - 255.255.255.255)
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any)) return true; // ::
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return true;

            byte[] bytes = ip.GetAddressBytes();
            // fc00::/7 Unique Local Addresses (includes AWS fd00:ec2::254 IPv6 IMDS)
            if ((bytes[0] & 0xFE) == 0xFC) return true;
        }

        return false;
    }
}
