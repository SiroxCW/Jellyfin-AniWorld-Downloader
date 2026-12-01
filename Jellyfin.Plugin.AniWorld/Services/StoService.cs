using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Service for interacting with the s.to (SerienStream) website.
/// s.to runs on the same platform as aniworld.to (see <see cref="StreamingSiteService"/>);
/// only the series and episode page markup differ.
/// </summary>
public class StoService : StreamingSiteService
{
    // s.to also lists German subtitles (data-language-id 3, "Ger-Sub"), which the plugin's
    // s.to language settings do not offer: only German (1) and English (2) are used.
    private static readonly IReadOnlySet<string> StoLanguageKeys = new HashSet<string> { "1", "2" };

    // ── Season/episode link patterns (relative or absolute) ──────────
    private static readonly Regex StoSeasonLinkPattern = new(
        @"href=""(?:https?://(?:serienstream|s)\.to)?(/serie/[^""]+/staffel-\d+)/?""",
        RegexOptions.Compiled);

    private static readonly Regex StoEpisodeListPattern = new(
        @"href=""(?:https?://(?:serienstream|s)\.to)?(/serie/[^""]+/staffel-\d+/episode-\d+)""",
        RegexOptions.Compiled);

    private static readonly Regex StoSearchFilterPattern = new(
        @"^/serie/[a-zA-Z0-9\-]+/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ── Series page ──────────────────────────────────────────────────
    private static readonly Regex StoTitlePattern = new(
        @"<h1[^>]*class=""[^""]*h2[^""]*""[^>]*>\s*(?<title>.+?)\s*</h1>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex StoDescriptionPattern = new(
        @"<span[^>]*class=""description-text""[^>]*>\s*(?<desc>.*?)\s*</span>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex StoGenrePattern = new(
        @"<li[^>]*class=""series-group""[^>]*>\s*<strong[^>]*>Genre:</strong>(?<genres>.*?)</li>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex StoGenreLinkPattern = new(
        @"<a[^>]*class=""link-light""[^>]*>(?<genre>[^<]+)</a>",
        RegexOptions.Compiled);

    // ── Episode page: <h2 class="h4 mb-1">S01E01: German Title (English Title) </h2> ──
    private static readonly Regex StoEpTitleDePattern = new(
        @"S\d{2}E\d{2}:\s(?<title>.*?)(?:\s\(|</h2>)",
        RegexOptions.Compiled);

    private static readonly Regex StoEpTitleEnPattern = new(
        @"S\d{2}E\d{2}:\s.*\((?<title>.*?)\)",
        RegexOptions.Compiled);

    /// <summary>
    /// Initializes a new instance of the <see cref="StoService"/> class.
    /// </summary>
    public StoService(IHttpClientFactory httpClientFactory, ILogger<StoService> logger)
        : base(httpClientFactory.CreateClient("STO"), logger)
    {
    }

    /// <inheritdoc />
    public override string SourceName => "sto";

    /// <inheritdoc />
    protected override string BaseUrl
    {
        get
        {
            var custom = Plugin.Instance?.Configuration?.StoBaseUrl;
            return string.IsNullOrWhiteSpace(custom) ? "https://serienstream.to" : custom.TrimEnd('/');
        }
    }

    /// <inheritdoc />
    protected override string SearchUrl => $"{BaseUrl}/api/search/suggest";

    /// <inheritdoc />
    protected override string SeriesPathPrefix => "/serie/";

    /// <inheritdoc />
    protected override string PopularPath => "/beliebte-serien";

    /// <inheritdoc />
    protected override string NewSectionHeading => "Neue Staffeln";

    /// <inheritdoc />
    protected override string NewReleasesPath => PopularPath;

    /// <inheritdoc />
    protected override IReadOnlySet<string> LanguageKeys => StoLanguageKeys;

    /// <inheritdoc />
    protected override Regex SeasonLinkPattern => StoSeasonLinkPattern;

    /// <inheritdoc />
    protected override Regex EpisodeListPattern => StoEpisodeListPattern;

    /// <inheritdoc />
    protected override Regex SearchFilterPattern => StoSearchFilterPattern;

    /// <inheritdoc />
    public override async Task<SeriesInfo> GetSeriesInfoAsync(string seriesUrl, CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync(seriesUrl, cancellationToken).ConfigureAwait(false);

        // Genres: <li class="series-group"><strong>Genre:</strong> <a class="link-light">Horror</a>
        var genres = new List<string>();
        var genreSectionMatch = StoGenrePattern.Match(html);
        if (genreSectionMatch.Success)
        {
            genres = StoGenreLinkPattern.Matches(genreSectionMatch.Groups["genres"].Value)
                .Select(m => DecodeHtml(m.Groups["genre"].Value.Trim()))
                .Distinct()
                .ToList();
        }

        return new SeriesInfo
        {
            Title = MatchedText(StoTitlePattern.Match(html), "title") ?? "Unknown",
            Url = seriesUrl,
            CoverImageUrl = ParseCoverUrl(html),
            Description = MatchedText(StoDescriptionPattern.Match(html), "desc") ?? string.Empty,
            Genres = genres,
            Seasons = ParseSeasons(html),
        };
    }

    /// <inheritdoc />
    public override async Task<EpisodeDetails> GetEpisodeDetailsAsync(string episodeUrl, CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync(episodeUrl, cancellationToken).ConfigureAwait(false);

        return new EpisodeDetails
        {
            Url = episodeUrl,
            TitleDe = MatchedText(StoEpTitleDePattern.Match(html), "title"),
            TitleEn = MatchedText(StoEpTitleEnPattern.Match(html), "title"),
            ProvidersByLanguage = ParseProviders(html),
        };
    }
}
