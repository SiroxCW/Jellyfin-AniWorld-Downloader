using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Abstract base class for streaming site services.
/// The default implementations target the platform shared by aniworld.to and s.to: both sites run
/// the same backend (search API, provider buttons with /r?t= redirect links, browse sections) and
/// differ in URL paths, languages and the markup of series and episode pages. Services for other
/// sites override every public member.
/// </summary>
public abstract class StreamingSiteService
{
    /// <summary>Heading of the most-watched section on the popular page.</summary>
    private const string PopularSectionHeading = "Meistgesehen";

    /// <summary>The language keys the plugin knows: 1 = German Dub, 2 = English, 3 = German Sub.</summary>
    private static readonly IReadOnlySet<string> DefaultLanguageKeys = new HashSet<string> { "1", "2", "3" };

    // <button ... data-play-url="/r?t=..." data-provider-name="VOE" data-language-id="1" ...>
    private static readonly Regex ProviderButtonPattern = new(
        @"<button\b[^>]*\bdata-play-url=""[^""]*""[^>]*>",
        RegexOptions.Compiled);

    private static readonly Regex DataAttributePattern = new(
        @"\b(?<name>data-[a-z\-]+)=""(?<value>[^""]*)""",
        RegexOptions.Compiled);

    // First desktop-size channel image: the series poster on aniworld and s.to series pages.
    private static readonly Regex CoverImagePattern = new(
        @"<img[^>]+\b(?:data-)?src=""(?<src>(?:https?://[^/""]+)?/media/images/channel/desktop/[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex SeasonNumberPattern = new(@"staffel-(\d+)", RegexOptions.Compiled);

    private static readonly Regex EpisodeNumberPattern = new(@"episode-(\d+)", RegexOptions.Compiled);

    private static readonly Regex NextHeadingPattern = new(@"<h[23][\s>]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;

    /// <summary>Gets the HTTP client for derived classes.</summary>
    protected HttpClient HttpClient => _httpClient;

    /// <summary>
    /// Logger instance for derived classes.
    /// </summary>
    protected readonly ILogger Logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamingSiteService"/> class.
    /// </summary>
    protected StreamingSiteService(HttpClient httpClient, ILogger logger)
    {
        _httpClient = httpClient;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        Logger = logger;
    }

    // ── Abstract site-specific members ──────────────────────────

    /// <summary>Gets the source identifier ("aniworld" or "sto").</summary>
    public abstract string SourceName { get; }

    /// <summary>Gets the base URL (e.g. "https://aniworld.to").</summary>
    protected abstract string BaseUrl { get; }

    /// <summary>Gets the search URL.</summary>
    protected abstract string SearchUrl { get; }

    /// <summary>Gets the series path prefix (e.g. "/anime/" or "/serie/").</summary>
    protected abstract string SeriesPathPrefix { get; }

    /// <summary>Gets the popular page path (e.g. "/beliebte-animes").</summary>
    protected abstract string PopularPath { get; }

    /// <summary>Gets the heading text of the new releases section (e.g. "Neu auf AniWorld").</summary>
    protected abstract string NewSectionHeading { get; }

    /// <summary>Gets the path of the page holding the new releases section.</summary>
    protected virtual string NewReleasesPath => "/";

    /// <summary>Gets the language keys (data-language-id values) offered for this site.</summary>
    protected virtual IReadOnlySet<string> LanguageKeys => DefaultLanguageKeys;

    /// <summary>Gets the user agent string.</summary>
    protected virtual string UserAgent => "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // ── Shared regex patterns ───────────────────────────────────

    /// <summary>Gets the season link pattern. Overridable for different path prefixes.</summary>
    protected abstract Regex SeasonLinkPattern { get; }

    /// <summary>Gets the episode list pattern. Overridable for different path prefixes.</summary>
    protected abstract Regex EpisodeListPattern { get; }

    /// <summary>Gets the search result URL filter pattern.</summary>
    protected abstract Regex SearchFilterPattern { get; }

    // ── Public API ──────────────────────────────────────────────

    /// <summary>
    /// Searches for series on the site.
    /// GET {SearchUrl}?term=keyword answers {"shows": [{"name": "...", "url": "/anime/..."}], ...}.
    /// </summary>
    public virtual async Task<List<SearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        var url = $"{SearchUrl}?term={Uri.EscapeDataString(keyword)}";
        var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        // A non-JSON body means the search API changed. Report it as "no results" instead of
        // an error, so the UI shows "No results found." rather than "Search failed".
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            Logger.LogDebug(ex, "{Source} search for {Keyword} returned invalid JSON", SourceName, keyword);
            return new List<SearchResult>();
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("shows", out var shows)
                || shows.ValueKind != JsonValueKind.Array)
            {
                return new List<SearchResult>();
            }

            var results = new List<SearchResult>();
            foreach (var show in shows.EnumerateArray())
            {
                var name = show.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var link = NormalizeSeriesLink(show.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty);

                if (!SearchFilterPattern.IsMatch(link))
                {
                    continue;
                }

                results.Add(new SearchResult
                {
                    Title = StripHtml(name),
                    Url = $"{BaseUrl}{link}",
                    Description = string.Empty,
                    Source = SourceName,
                });
            }

            return results;
        }
    }

    /// <summary>
    /// Gets detailed information about a series.
    /// </summary>
    public abstract Task<SeriesInfo> GetSeriesInfoAsync(string seriesUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets episodes for a given season.
    /// </summary>
    public virtual async Task<List<EpisodeRef>> GetEpisodesAsync(string seasonUrl, CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync(seasonUrl, cancellationToken).ConfigureAwait(false);
        var isMovies = IsMovieSection(seasonUrl);

        return EpisodeListPattern.Matches(html)
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .Select(path => new EpisodeRef
            {
                Url = $"{BaseUrl}{path}",
                Number = ParseNumber(EpisodeNumberPattern, path),
                IsMovie = isMovies,
            })
            .OrderBy(e => e.Number)
            .ToList();
    }

    /// <summary>
    /// Gets provider links for an episode.
    /// </summary>
    public abstract Task<EpisodeDetails> GetEpisodeDetailsAsync(string episodeUrl, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the popular series list (most-watched section of the popular page).
    /// </summary>
    public virtual async Task<List<BrowseItem>> GetPopularAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{BaseUrl}{PopularPath}", cancellationToken).ConfigureAwait(false);
        return ParseBrowseSection(html, PopularSectionHeading);
    }

    /// <summary>
    /// Gets newly added series.
    /// </summary>
    public virtual async Task<List<BrowseItem>> GetNewReleasesAsync(CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync($"{BaseUrl}{NewReleasesPath}", cancellationToken).ConfigureAwait(false);
        return ParseBrowseSection(html, NewSectionHeading);
    }

    /// <summary>
    /// Resolves a redirect URL to the actual provider embed URL.
    /// </summary>
    /// <exception cref="CaptchaGateException">The site withholds the hoster link behind its captcha.</exception>
    public virtual async Task<string> ResolveRedirectAsync(string redirectUrl, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, redirectUrl);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var resolved = response.RequestMessage?.RequestUri ?? new Uri(redirectUrl);

        // An IP that requested many links recently gets a page handing the link to the site's
        // Turnstile captcha instead of a redirect, so there is no hoster to extract from.
        if (resolved.Host.Equals(new Uri(BaseUrl).Host, StringComparison.OrdinalIgnoreCase))
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (body.Contains("frameBridge", StringComparison.Ordinal))
            {
                throw new CaptchaGateException(
                    $"{SourceName} asks this server's IP to solve a captcha before it reveals hoster links.");
            }

            throw new InvalidOperationException(
                $"{SourceName} did not redirect to a hoster (HTTP {(int)response.StatusCode}).");
        }

        return resolved.ToString();
    }

    // ── Protected helpers ───────────────────────────────────────

    /// <summary>
    /// Returns true when the season URL is the site's film section, whose entries are movies.
    /// </summary>
    protected virtual bool IsMovieSection(string seasonUrl) => false;

    /// <summary>
    /// Rewrites a URL from an older site layout (e.g. stored in the download history) to the
    /// current one before it is fetched.
    /// </summary>
    protected virtual string MapLegacyUrl(string url) => url;

    /// <summary>
    /// Parses the season links of a series page, ordered by season number.
    /// </summary>
    protected List<SeasonRef> ParseSeasons(string html)
    {
        return SeasonLinkPattern.Matches(html)
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .Select(path => new SeasonRef
            {
                Url = $"{BaseUrl}{path}",
                Number = ParseNumber(SeasonNumberPattern, path),
            })
            .OrderBy(s => s.Number)
            .ToList();
    }

    /// <summary>
    /// Parses the series poster URL of a series page.
    /// </summary>
    protected string ParseCoverUrl(string html)
    {
        var match = CoverImagePattern.Match(html);
        return match.Success ? ToAbsoluteUrl(match.Groups["src"].Value) : string.Empty;
    }

    /// <summary>
    /// Parses the provider buttons of an episode page, grouped by language key.
    /// Each button carries data-play-url, data-provider-name and data-language-id.
    /// </summary>
    protected Dictionary<string, Dictionary<string, string>> ParseProviders(string html)
    {
        var providers = new Dictionary<string, Dictionary<string, string>>();

        foreach (Match button in ProviderButtonPattern.Matches(html))
        {
            var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match attribute in DataAttributePattern.Matches(button.Value))
            {
                attributes.TryAdd(attribute.Groups["name"].Value, WebUtility.HtmlDecode(attribute.Groups["value"].Value));
            }

            // Placeholder entries ("Anbieter" / "Provider") are not embeddable; their links answer 410 Gone.
            if (attributes.GetValueOrDefault("data-auto-embed") == "0"
                || !attributes.TryGetValue("data-play-url", out var playUrl)
                || !attributes.TryGetValue("data-provider-name", out var provider)
                || !attributes.TryGetValue("data-language-id", out var langKey)
                || !LanguageKeys.Contains(langKey))
            {
                continue;
            }

            if (!providers.TryGetValue(langKey, out var languageProviders))
            {
                languageProviders = new Dictionary<string, string>();
                providers[langKey] = languageProviders;
            }

            // Pages repeat some buttons (desktop and mobile layout); the first one wins.
            languageProviders.TryAdd(provider.Trim(), ToAbsoluteUrl(playUrl));
        }

        return providers;
    }

    /// <summary>
    /// Fetches a page from the site.
    /// </summary>
    protected async Task<string> FetchPageAsync(string url, CancellationToken cancellationToken)
    {
        url = MapLegacyUrl(url);
        Logger.LogDebug("Fetching page: {Url}", url);
        var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a site-relative path absolute.
    /// </summary>
    protected string ToAbsoluteUrl(string pathOrUrl)
    {
        return pathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? pathOrUrl
            : $"{BaseUrl}{pathOrUrl}";
    }

    /// <summary>
    /// Returns the tag-stripped, decoded text of a regex group, or null when it did not match or is empty.
    /// </summary>
    protected static string? MatchedText(Match match, string groupName)
    {
        if (!match.Success)
        {
            return null;
        }

        var text = StripHtml(match.Groups[groupName].Value);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>
    /// Strips HTML tags and decodes entities.
    /// </summary>
    protected static string StripHtml(string input)
    {
        var stripped = Regex.Replace(input, "<.*?>", string.Empty).Trim();
        return DecodeHtml(stripped);
    }

    /// <summary>
    /// Decodes HTML entities, handling double/triple-encoded content.
    /// </summary>
    protected static string DecodeHtml(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var decoded = input;
        for (int i = 0; i < 5; i++)
        {
            var next = WebUtility.HtmlDecode(decoded);
            if (next == decoded)
            {
                break;
            }

            decoded = next;
        }

        return decoded;
    }

    // ── Private helpers ─────────────────────────────────────────

    private static int ParseNumber(Regex pattern, string path)
    {
        var match = pattern.Match(path);
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    /// <summary>
    /// Reduces a series link to "{SeriesPathPrefix}{slug}". Accepts deeper links
    /// ("/serie/{slug}/staffel-1") and the older "{SeriesPathPrefix}stream/{slug}" form.
    /// </summary>
    private string NormalizeSeriesLink(string link)
    {
        if (!link.StartsWith(SeriesPathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return link;
        }

        var segments = link[SeriesPathPrefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var slug = segments.Length > 1 && segments[0].Equals("stream", StringComparison.OrdinalIgnoreCase)
            ? segments[1]
            : segments.FirstOrDefault();

        return string.IsNullOrEmpty(slug) ? link : $"{SeriesPathPrefix}{slug}";
    }

    /// <summary>
    /// Parses the series cards of the page section under the h2 heading containing
    /// <paramref name="heading"/>, up to the next h2 or h3 (the popular page continues
    /// with per-genre lists under h3 headings).
    /// </summary>
    private List<BrowseItem> ParseBrowseSection(string html, string heading)
    {
        var headingMatch = Regex.Match(html, @"<h2[^>]*>[^<]*" + Regex.Escape(heading), RegexOptions.IgnoreCase);
        if (!headingMatch.Success)
        {
            Logger.LogWarning("Could not find '{Heading}' section on {Source}", heading, SourceName);
            return new List<BrowseItem>();
        }

        var start = headingMatch.Index + headingMatch.Length;
        var end = NextHeadingPattern.Match(html, start);
        var sectionHtml = end.Success ? html[start..end.Index] : html[start..];

        var cardPattern = new Regex(
            @"<a\s[^>]*href=""(?:https?://[^/""]+)?(?<path>" + Regex.Escape(SeriesPathPrefix) + @"[^""]+)""[^>]*>(?<inner>.*?)</a>",
            RegexOptions.Singleline);

        var items = new List<BrowseItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match card in cardPattern.Matches(sectionHtml))
        {
            var link = NormalizeSeriesLink(card.Groups["path"].Value);
            if (!SearchFilterPattern.IsMatch(link) || seen.Contains(link))
            {
                continue;
            }

            var inner = card.Groups["inner"].Value;

            // Title: poster alt text, else a title attribute (aniworld homepage cards leave alt empty)
            var titleMatch = Regex.Match(inner, @"<img[^>]+\balt=""(?<text>[^""]+)""");
            if (!titleMatch.Success)
            {
                titleMatch = Regex.Match(inner, @"\btitle=""(?<text>[^""]+)""");
            }

            // Poster: lazy-loaded data-src, else src (skipping inline placeholder images)
            var posterMatch = Regex.Match(inner, @"<img[^>]+\bdata-src=""(?<src>/[^""]+)""");
            if (!posterMatch.Success)
            {
                posterMatch = Regex.Match(inner, @"<img[^>]+\bsrc=""(?<src>(?:https?://|/)[^""]+)""");
            }

            var genreMatch = Regex.Match(inner, @"class=""v2-poster__sub""[^>]*>(?<text>[^<]+)<");

            var title = titleMatch.Success ? DecodeHtml(titleMatch.Groups["text"].Value.Trim()) : string.Empty;
            var posterUrl = posterMatch.Success ? ToAbsoluteUrl(posterMatch.Groups["src"].Value.Trim()) : string.Empty;

            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(posterUrl))
            {
                continue;
            }

            seen.Add(link);
            items.Add(new BrowseItem
            {
                Title = title,
                Url = $"{BaseUrl}{link}",
                CoverImageUrl = posterUrl,
                Genre = genreMatch.Success ? DecodeHtml(genreMatch.Groups["text"].Value.Trim()) : string.Empty,
                Source = SourceName,
            });
        }

        return items;
    }
}

// ── DTO classes ─────────────────────────────────────────────────

/// <summary>
/// Raw search result from the API.
/// </summary>
public class SearchResultRaw
{
    /// <summary>Gets or sets the title.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the link.</summary>
    public string? Link { get; set; }

    /// <summary>Gets or sets the description.</summary>
    public string? Description { get; set; }
}

/// <summary>
/// Search result.
/// </summary>
public class SearchResult
{
    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the description.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Gets or sets the source site ("aniworld" or "sto").</summary>
    public string Source { get; set; } = "aniworld";
}

/// <summary>
/// Series information.
/// </summary>
public class SeriesInfo
{
    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the cover image URL.</summary>
    public string CoverImageUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the description.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Gets or sets the genres.</summary>
    public List<string> Genres { get; set; } = new();

    /// <summary>Gets or sets the seasons.</summary>
    public List<SeasonRef> Seasons { get; set; } = new();

    /// <summary>Gets or sets the URL of the series' film section, or null when it has none.</summary>
    public string? MoviesUrl { get; set; }

    /// <summary>Gets a value indicating whether the series has a film section.</summary>
    public bool HasMovies => !string.IsNullOrEmpty(MoviesUrl);
}

/// <summary>
/// Season reference.
/// </summary>
public class SeasonRef
{
    /// <summary>Gets or sets the URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the season number.</summary>
    public int Number { get; set; }
}

/// <summary>
/// Episode reference.
/// </summary>
public class EpisodeRef
{
    /// <summary>Gets or sets the URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the episode number.</summary>
    public int Number { get; set; }

    /// <summary>Gets or sets whether this is a movie.</summary>
    public bool IsMovie { get; set; }
}

/// <summary>
/// A series item from the browse (popular/new) lists.
/// </summary>
public class BrowseItem
{
    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the cover image URL.</summary>
    public string CoverImageUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the genre label.</summary>
    public string Genre { get; set; } = string.Empty;

    /// <summary>Gets or sets the source site ("aniworld" or "sto").</summary>
    public string Source { get; set; } = "aniworld";
}

/// <summary>
/// Episode details with provider links.
/// </summary>
public class EpisodeDetails
{
    /// <summary>Gets or sets the URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the German title.</summary>
    public string? TitleDe { get; set; }

    /// <summary>Gets or sets the English title.</summary>
    public string? TitleEn { get; set; }

    /// <summary>
    /// Gets or sets the providers grouped by language key.
    /// Key: language key (1=German Dub, 2=English Sub/Dub, 3=German Sub).
    /// Value: dictionary of provider name to redirect URL.
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> ProvidersByLanguage { get; set; } = new();
}
