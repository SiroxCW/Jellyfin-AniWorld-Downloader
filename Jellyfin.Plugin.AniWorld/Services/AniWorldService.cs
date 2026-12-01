using System;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Service for interacting with the aniworld.to website.
/// aniworld runs on the same platform as s.to (see <see cref="StreamingSiteService"/>);
/// only the series and episode page markup differ. Its season 0 ("Filme") is the film section.
/// </summary>
public class AniWorldService : StreamingSiteService
{
    private static readonly Regex AniWorldSeasonLinkPattern = new(
        @"href=""(?:https?://aniworld\.to)?(/anime/[^""/]+/staffel-\d+)/?""",
        RegexOptions.Compiled);

    private static readonly Regex AniWorldEpisodeListPattern = new(
        @"href=""(?:https?://aniworld\.to)?(/anime/[^""/]+/staffel-\d+/episode-\d+)""",
        RegexOptions.Compiled);

    private static readonly Regex AniWorldSearchFilterPattern = new(
        @"^/anime/[a-zA-Z0-9\-]+/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ── Series page ──────────────────────────────────────────────────
    private static readonly Regex TitlePattern = new(
        @"<h1[^>]*class=""series-hero__title[^""]*""[^>]*>(?<title>.*?)</h1>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex DescriptionPattern = new(
        @"<span[^>]*\bdata-desc-body\b[^>]*>(?<desc>.*?)</span>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex GenrePattern = new(
        @"<a[^>]*class=""series-genre-tag\b[^""]*""[^>]*>(?<genre>[^<]+)</a>",
        RegexOptions.Compiled);

    // ── Episode page: German title in __main, English title in __alt ──
    private static readonly Regex EpisodeTitleMainPattern = new(
        @"class=""episode-title__main""[^>]*>(?<title>[^<]*)",
        RegexOptions.Compiled);

    private static readonly Regex EpisodeTitleAltPattern = new(
        @"class=""episode-title__alt""[^>]*>(?<title>[^<]*)",
        RegexOptions.Compiled);

    // ── Former layout: /anime/stream/{slug}, films under /filme/film-{n} ──
    private static readonly Regex LegacyStreamPathPattern = new(
        @"/anime/stream/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LegacyFilmPattern = new(
        @"/filme/film-(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LegacyFilmSectionPattern = new(
        @"/filme/?(?=[?#]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Initializes a new instance of the <see cref="AniWorldService"/> class.
    /// </summary>
    public AniWorldService(IHttpClientFactory httpClientFactory, ILogger<AniWorldService> logger)
        : base(httpClientFactory.CreateClient("AniWorld"), logger)
    {
    }

    /// <inheritdoc />
    public override string SourceName => "aniworld";

    /// <inheritdoc />
    protected override string BaseUrl => "https://aniworld.to";

    /// <inheritdoc />
    protected override string SearchUrl => "https://aniworld.to/api/search/suggest";

    /// <inheritdoc />
    protected override string SeriesPathPrefix => "/anime/";

    /// <inheritdoc />
    protected override string PopularPath => "/beliebte-animes";

    /// <inheritdoc />
    protected override string NewSectionHeading => "Neu auf AniWorld";

    /// <inheritdoc />
    protected override Regex SeasonLinkPattern => AniWorldSeasonLinkPattern;

    /// <inheritdoc />
    protected override Regex EpisodeListPattern => AniWorldEpisodeListPattern;

    /// <inheritdoc />
    protected override Regex SearchFilterPattern => AniWorldSearchFilterPattern;

    /// <inheritdoc />
    public override async Task<SeriesInfo> GetSeriesInfoAsync(string seriesUrl, CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync(seriesUrl, cancellationToken).ConfigureAwait(false);

        // Season 0 is the film section: offer it as movies, not as a season.
        var seasons = ParseSeasons(html);
        var films = seasons.FirstOrDefault(s => s.Number == 0);
        if (films != null)
        {
            seasons.Remove(films);
        }

        return new SeriesInfo
        {
            Title = MatchedText(TitlePattern.Match(html), "title") ?? "Unknown",
            Url = seriesUrl,
            CoverImageUrl = ParseCoverUrl(html),
            Description = MatchedText(DescriptionPattern.Match(html), "desc") ?? string.Empty,
            Genres = GenrePattern.Matches(html)
                .Select(m => DecodeHtml(m.Groups["genre"].Value.Trim()))
                .Distinct()
                .ToList(),
            Seasons = seasons,
            MoviesUrl = films?.Url,
        };
    }

    /// <inheritdoc />
    public override async Task<EpisodeDetails> GetEpisodeDetailsAsync(string episodeUrl, CancellationToken cancellationToken = default)
    {
        var html = await FetchPageAsync(episodeUrl, cancellationToken).ConfigureAwait(false);

        return new EpisodeDetails
        {
            Url = episodeUrl,
            TitleDe = MatchedText(EpisodeTitleMainPattern.Match(html), "title"),
            TitleEn = MatchedText(EpisodeTitleAltPattern.Match(html), "title"),
            ProvidersByLanguage = ParseProviders(html),
        };
    }

    /// <inheritdoc />
    protected override bool IsMovieSection(string seasonUrl)
    {
        return seasonUrl.TrimEnd('/').EndsWith("/staffel-0", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Maps the former layout to the current one, so downloads queued or recorded before the
    /// switch still resolve: /anime/stream/{slug} became /anime/{slug}, and the film section
    /// /filme/film-{n} became season 0 (/staffel-0/episode-{n}).
    /// </summary>
    protected override string MapLegacyUrl(string url)
    {
        url = LegacyStreamPathPattern.Replace(url, "/anime/");
        url = LegacyFilmPattern.Replace(url, "/staffel-0/episode-$1");
        return LegacyFilmSectionPattern.Replace(url, "/staffel-0");
    }
}
