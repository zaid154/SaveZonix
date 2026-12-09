namespace Zonix.Core.Extractors;

public class OtherSitesExtractor : IVideoExtractor
{
    private readonly M3U8Parser _parser;

    public string Name => "OtherSites";
    public int Priority => 0; // Lowest priority -> universal fallback

    public OtherSitesExtractor(M3U8Parser parser)
    {
        _parser = parser;
    }

    public bool CanHandle(Uri uri)
    {
        return uri != null && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    public async Task<StreamAnalysisResult> ExtractAsync(string url, int retryCount = 0, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Please enter a valid HTTP or HTTPS video URL.");
        }

        Console.WriteLine($"[OtherSites Extractor] Handling generic stream for: {url}");
        return await _parser.ParseInternalAsync(url, retryCount, cancellationToken);
    }
}
