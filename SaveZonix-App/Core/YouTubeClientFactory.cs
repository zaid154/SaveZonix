using System.Net;
using System.Net.Http;
using YoutubeExplode;
using Zonix.Core.Engines;

namespace Zonix.Core;

/// <summary>
/// Centralized Factory for YouTube clients with optimized network sockets,
/// compression, and live CookieVault session injection.
/// </summary>
public static class YouTubeClientFactory
{
    private sealed class CookieVaultDelegatingHandler : DelegatingHandler
    {
        public CookieVaultDelegatingHandler(HttpMessageHandler innerHandler) : base(innerHandler) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null && !request.Headers.Contains("Cookie"))
            {
                string? cookieHeader = CookieVaultEngine.DefaultInstance?.GetCookieHeaderForUri(request.RequestUri);
                if (!string.IsNullOrEmpty(cookieHeader))
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                }
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static readonly HttpClient _sharedHttpClient = CreateConfiguredHttpClient();
    private static readonly YoutubeClient _sharedClient = new(_sharedHttpClient);

    private static HttpClient CreateConfiguredHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 100,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseCookies = false
        };

        var client = new HttpClient(new CookieVaultDelegatingHandler(handler), disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        // Preserve YoutubeExplode's per-client User-Agent headers rather than pinning Android globally.
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

        return client;
    }

    /// <summary>
    /// Returns the shared, optimized YoutubeClient instance.
    /// </summary>
    public static YoutubeClient SharedClient => _sharedClient;

    /// <summary>
    /// Returns a new YoutubeClient configured with the stealth HTTP pipeline.
    /// </summary>
    public static YoutubeClient CreateClient() => new(_sharedHttpClient);

    /// <summary>
    /// Returns the underlying configured HttpClient.
    /// </summary>
    public static HttpClient SharedHttpClient => _sharedHttpClient;
}
