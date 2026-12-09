namespace Zonix.Core.Extractors;

public class ExtractorDispatcher
{
    private static readonly System.Text.RegularExpressions.Regex BareYouTubeIdRegex =
        new(@"^[a-zA-Z0-9_-]{11}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private readonly List<IVideoExtractor> _extractors;
    private readonly IVideoExtractor _fallbackExtractor;

    public ExtractorDispatcher(IEnumerable<IVideoExtractor> extractors)
    {
        // Order by priority descending (highest priority first)
        _extractors = (extractors ?? Enumerable.Empty<IVideoExtractor>()).OrderByDescending(e => e.Priority).ToList();
        if (_extractors.Count == 0)
        {
            throw new ArgumentException("At least one video extractor must be registered.", nameof(extractors));
        }

        _fallbackExtractor = _extractors.FirstOrDefault(e => e is OtherSitesExtractor)
                             ?? _extractors.Last();
    }

    public static string NormalizeTargetUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        string trimmed = url.Trim();
        if (BareYouTubeIdRegex.IsMatch(trimmed))
        {
            return $"https://www.youtube.com/watch?v={trimmed}";
        }
        return trimmed;
    }

    public IVideoExtractor GetExtractor(string url)
    {
        string normalized = NormalizeTargetUrl(url);
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            foreach (var extractor in _extractors)
            {
                // Skip fallback during domain-specific check
                if (extractor is OtherSitesExtractor) continue;

                if (extractor.CanHandle(uri))
                {
                    Console.WriteLine($"[ExtractorDispatcher] Routed to dedicated module: {extractor.Name}");
                    return extractor;
                }
            }
        }

        Console.WriteLine($"[ExtractorDispatcher] Routed to fallback module: {_fallbackExtractor.Name}");
        return _fallbackExtractor;
    }

    public async Task<StreamAnalysisResult> DispatchAsync(string url, int retryCount = 0, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeTargetUrl(url);
        var extractor = GetExtractor(normalized);
        return await extractor.ExtractAsync(normalized, retryCount, cancellationToken);
    }
}
