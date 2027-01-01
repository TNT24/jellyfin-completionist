using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Completionist.Scanning;

/// <summary>The ids a series is known by.</summary>
/// <param name="Tmdb">TMDb id.</param>
/// <param name="Tvdb">TheTVDB id.</param>
/// <param name="Imdb">IMDb id (tt…).</param>
/// <param name="Ended">Whether the show has ended, so its guide can be cached for longer.</param>
public sealed record SeriesIds(string? Tmdb, string? Tvdb, string? Imdb, bool Ended);

/// <summary>An episode list and where it came from.</summary>
/// <param name="Source">"TMDb" or "TVmaze".</param>
/// <param name="Episodes">The episodes.</param>
public sealed record EpisodeGuide(string Source, IReadOnlyList<GuideEpisode> Episodes);

/// <summary>A film in a TMDb collection.</summary>
/// <param name="TmdbId">TMDb movie id.</param>
/// <param name="Title">Title.</param>
/// <param name="ReleaseDate">Release date (UTC), if known.</param>
public sealed record CollectionPart(int TmdbId, string Title, DateTime? ReleaseDate);

/// <summary>A TMDb collection (franchise) and its films.</summary>
/// <param name="Name">Collection name.</param>
/// <param name="Parts">The films.</param>
public sealed record FilmCollection(string Name, IReadOnlyList<CollectionPart> Parts);

/// <summary>
/// Fetches episode lists from TMDb (when an API key is set) and TVmaze (free, no key), and film
/// collections from TMDb. Results are cached, in memory and on disk (so a server restart doesn't mean fetching
/// everything again), and checks after every library scan rarely hit the APIs.
/// </summary>
public sealed class GuideClient
{
    private static readonly TimeSpan ContinuingCacheTime = TimeSpan.FromHours(12);
    private static readonly TimeSpan EndedCacheTime = TimeSpan.FromDays(7);
    private static readonly TimeSpan CollectionCacheTime = TimeSpan.FromDays(3);

    // A disc release stays released; a film without one may get one, so that's looked up again sooner.
    private static readonly TimeSpan DiscCacheTime = TimeSpan.FromDays(90);
    private static readonly TimeSpan NoDiscCacheTime = TimeSpan.FromDays(7);

    // A show TVmaze didn't know may be added later, so a miss is looked up again after this long.
    private static readonly TimeSpan TvmazeMissCacheTime = TimeSpan.FromDays(7);

    // TMDb asks for at most about 40 requests a second; TVmaze 20 per 10 seconds. Each gets its own pace, so a check
    // with a TMDb key isn't slowed to TVmaze's.
    private static readonly TimeSpan TmdbGap = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan TvmazeGap = TimeSpan.FromMilliseconds(550);

    // TMDb returns up to 20 extra parts (here, seasons) with one request.
    private const int TmdbSeasonsPerRequest = 20;

    private static readonly JsonSerializerOptions CacheJson = new() { WriteIndented = false };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GuideClient> _logger;
    private readonly string _cachePath;
    private readonly ConcurrentDictionary<string, (DateTime Fetched, EpisodeGuide? Guide)> _cache = new();
    private readonly ConcurrentDictionary<string, (DateTime Fetched, FilmCollection? Collection)> _collections = new();
    private readonly ConcurrentDictionary<int, CachedDisc> _discs = new();
    private readonly ConcurrentDictionary<string, string?> _tvmazeIds = new();
    private readonly ConcurrentDictionary<string, DateTime> _tvmazeMisses = new();
    private readonly Pacer _tmdbPace = new(TmdbGap);
    private readonly Pacer _tvmazePace = new(TvmazeGap);
    private readonly object _diskLock = new();
    private bool _loaded;
    private bool _dirty;

    /// <summary>
    /// Initializes a new instance of the <see cref="GuideClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="paths">Application paths, for the cache file.</param>
    /// <param name="logger">Logger.</param>
    public GuideClient(IHttpClientFactory httpClientFactory, IApplicationPaths paths, ILogger<GuideClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _cachePath = Path.Combine(paths.PluginConfigurationsPath, "Completionist", "guides.json");
    }

    /// <summary>Gets or sets a value indicating whether TMDb refused the API key during this run.</summary>
    public bool TmdbKeyRejected { get; set; }

    /// <summary>
    /// Gets a series' episode list: TMDb first if there's a key (it matches Jellyfin's default numbering),
    /// then TVmaze by TheTVDB or IMDb id.
    /// </summary>
    /// <param name="ids">The series' ids.</param>
    /// <param name="tmdbApiKey">TMDb API key or read access token; empty to skip TMDb.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The guide, or null if no source knows the show.</returns>
    public async Task<EpisodeGuide?> GetAsync(SeriesIds ids, string tmdbApiKey, CancellationToken cancellationToken)
    {
        var useTmdb = !string.IsNullOrWhiteSpace(tmdbApiKey) && !string.IsNullOrEmpty(ids.Tmdb) && !TmdbKeyRejected;
        var cacheKey = string.Join('|', ids.Tmdb, ids.Tvdb, ids.Imdb, useTmdb ? "tmdb" : "tvmaze");
        EnsureLoaded();
        if (_cache.TryGetValue(cacheKey, out var cached)
            && DateTime.UtcNow - cached.Fetched < (ids.Ended ? EndedCacheTime : ContinuingCacheTime))
        {
            return cached.Guide;
        }

        EpisodeGuide? guide = null;
        var tmdbFailed = false;
        if (useTmdb)
        {
            try
            {
                guide = await GetFromTmdbAsync(ids.Tmdb!, tmdbApiKey.Trim(), cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                // A wrong key would fail every show the same way; fall back to TVmaze for the rest of the run.
                TmdbKeyRejected = true;
                tmdbFailed = true;
            }
        }

        if (guide is null)
        {
            var tvmazeId = await FindTvmazeIdAsync(ids, cancellationToken).ConfigureAwait(false);
            if (tvmazeId is not null)
            {
                guide = await GetFromTvmazeAsync(tvmazeId, cancellationToken).ConfigureAwait(false);
            }
        }

        // If TMDb refused the key part-way, this came from TVmaze: cache it under the TVmaze key, so a later run
        // with a working key doesn't take it for a TMDb guide.
        if (tmdbFailed)
        {
            cacheKey = string.Join('|', ids.Tmdb, ids.Tvdb, ids.Imdb, "tvmaze");
        }

        _cache[cacheKey] = (DateTime.UtcNow, guide);
        _dirty = true;
        return guide;
    }

    /// <summary>Gets a TMDb collection's films.</summary>
    /// <param name="collectionId">TMDb collection id.</param>
    /// <param name="tmdbApiKey">TMDb API key or read access token.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The collection, or null if TMDb doesn't know it.</returns>
    public async Task<FilmCollection?> GetCollectionAsync(string collectionId, string tmdbApiKey, CancellationToken cancellationToken)
    {
        EnsureLoaded();
        if (_collections.TryGetValue(collectionId, out var cached) && DateTime.UtcNow - cached.Fetched < CollectionCacheTime)
        {
            return cached.Collection;
        }

        var (url, token) = TmdbUrl($"collection/{Uri.EscapeDataString(collectionId)}", tmdbApiKey.Trim());
        var json = await GetJsonAsync(url, token, cancellationToken).ConfigureAwait(false);
        var collection = json is null ? null : ParseTmdbCollection(json);
        _collections[collectionId] = (DateTime.UtcNow, collection);
        _dirty = true;
        return collection;
    }

    /// <summary>Gets a film's Blu-ray (or unspecified disc) release from TMDb.</summary>
    /// <param name="filmId">TMDb movie id.</param>
    /// <param name="tmdbApiKey">TMDb API key or read access token.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The release, or null if TMDb lists none so far.</returns>
    public async Task<DiscRelease?> GetDiscReleaseAsync(int filmId, string tmdbApiKey, CancellationToken cancellationToken)
    {
        EnsureLoaded();
        var now = DateTime.UtcNow;
        if (_discs.TryGetValue(filmId, out var cached) && IsFresh(cached, now))
        {
            return cached.Release;
        }

        var (url, token) = TmdbUrl($"movie/{filmId.ToString(CultureInfo.InvariantCulture)}/release_dates", tmdbApiKey.Trim());
        var json = await GetJsonAsync(url, token, cancellationToken).ConfigureAwait(false);
        var release = json is null ? null : UpgradeFinder.ParseDiscRelease(json, now);
        _discs[filmId] = new CachedDisc { Fetched = now, Release = release };
        _dirty = true;
        return release;
    }

    private static bool IsFresh(CachedDisc disc, DateTime now)
        => now - disc.Fetched < (disc.Release is null ? NoDiscCacheTime : DiscCacheTime);

    /// <summary>Forgets cached episode lists and collections, so the next check fetches everything again.</summary>
    public void ClearCache()
    {
        lock (_diskLock)
        {
            _cache.Clear();
            _collections.Clear();
            _discs.Clear();
            _tvmazeIds.Clear();
            _tvmazeMisses.Clear();
            _loaded = true;
            _dirty = false;
            try
            {
                File.Delete(_cachePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Couldn't delete the episode guide cache {Path}", _cachePath);
            }
        }
    }

    /// <summary>
    /// Writes the cache to disk if it changed, so a server restart doesn't mean fetching every guide again.
    /// Entries too old to be used are left out.
    /// </summary>
    public void SaveCache()
    {
        lock (_diskLock)
        {
            if (!_dirty)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var file = new CacheFile
            {
                Guides = _cache.Where(kv => now - kv.Value.Fetched < EndedCacheTime)
                    .ToDictionary(kv => kv.Key, kv => new CachedGuide { Fetched = kv.Value.Fetched, Guide = kv.Value.Guide }),
                Collections = _collections.Where(kv => now - kv.Value.Fetched < CollectionCacheTime)
                    .ToDictionary(kv => kv.Key, kv => new CachedCollection { Fetched = kv.Value.Fetched, Collection = kv.Value.Collection }),
                Discs = _discs.Where(kv => IsFresh(kv.Value, now)).ToDictionary(kv => kv.Key, kv => kv.Value),
                TvmazeIds = new Dictionary<string, string?>(_tvmazeIds),
                TvmazeMisses = new Dictionary<string, DateTime>(_tvmazeMisses),
            };

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                var tmp = _cachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(file, CacheJson));
                File.Move(tmp, _cachePath, true);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Couldn't save the episode guide cache {Path}", _cachePath);
            }
        }
    }

    // Read the saved cache once, the first time it's needed.
    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        lock (_diskLock)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                if (!File.Exists(_cachePath))
                {
                    return;
                }

                var file = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(_cachePath), CacheJson);
                if (file is null)
                {
                    return;
                }

                foreach (var (key, g) in file.Guides)
                {
                    _cache.TryAdd(key, (g.Fetched, g.Guide));
                }

                foreach (var (key, c) in file.Collections)
                {
                    _collections.TryAdd(key, (c.Fetched, c.Collection));
                }

                foreach (var (key, d) in file.Discs ?? [])
                {
                    _discs.TryAdd(key, d);
                }

                foreach (var (key, id) in file.TvmazeIds)
                {
                    _tvmazeIds.TryAdd(key, id);
                }

                // Caches saved by older versions have no times for misses, so those are looked up again.
                foreach (var (key, fetched) in file.TvmazeMisses ?? [])
                {
                    _tvmazeMisses.TryAdd(key, fetched);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                // A damaged cache only costs a fresh fetch.
                _logger.LogWarning(ex, "Couldn't read the episode guide cache {Path}; fetching again", _cachePath);
            }
        }
    }

    /// <summary>Parses a TMDb collection.</summary>
    /// <param name="json">The /collection/{id} response.</param>
    /// <returns>The collection.</returns>
    internal static FilmCollection ParseTmdbCollection(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var parts = new List<CollectionPart>();
        if (doc.RootElement.TryGetProperty("parts", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in list.EnumerateArray())
            {
                if (Int(p, "id") is int id)
                {
                    parts.Add(new CollectionPart(id, Str(p, "title") ?? Str(p, "name") ?? string.Empty, ParseDate(Str(p, "release_date"))));
                }
            }
        }

        return new FilmCollection(Str(doc.RootElement, "name") ?? string.Empty, parts);
    }

    /// <summary>Parses a TVmaze episode list. Specials have no number on TVmaze, so they're left out.</summary>
    /// <param name="json">The /shows/{id}/episodes response.</param>
    /// <returns>The episodes.</returns>
    internal static List<GuideEpisode> ParseTvmazeEpisodes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var episodes = new List<GuideEpisode>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (Int(e, "season") is not int season || Int(e, "number") is not int number)
            {
                continue;
            }

            var airDate = Str(e, "airstamp") is string stamp
                && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                ? at.UtcDateTime
                : ParseDate(Str(e, "airdate"));
            episodes.Add(new GuideEpisode(season, number, Str(e, "name"), airDate));
        }

        return episodes;
    }

    /// <summary>Parses the episodes of one TMDb season.</summary>
    /// <param name="json">The /tv/{id}/season/{n} response.</param>
    /// <returns>The episodes.</returns>
    internal static List<GuideEpisode> ParseTmdbSeason(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseTmdbSeason(doc.RootElement);
    }

    /// <summary>
    /// Parses the seasons TMDb sent along with a show (append_to_response=season/1,season/2,...), in the order asked for.
    /// A season TMDb couldn't find is simply missing from the response.
    /// </summary>
    /// <param name="json">The /tv/{id}?append_to_response=... response.</param>
    /// <param name="seasons">The season numbers asked for.</param>
    /// <returns>The episodes.</returns>
    internal static List<GuideEpisode> ParseTmdbAppendedSeasons(string json, IEnumerable<int> seasons)
    {
        using var doc = JsonDocument.Parse(json);
        var episodes = new List<GuideEpisode>();
        foreach (var season in seasons)
        {
            if (doc.RootElement.TryGetProperty("season/" + season.ToString(CultureInfo.InvariantCulture), out var s) && s.ValueKind == JsonValueKind.Object)
            {
                episodes.AddRange(ParseTmdbSeason(s));
            }
        }

        return episodes;
    }

    private static List<GuideEpisode> ParseTmdbSeason(JsonElement root)
    {
        var episodes = new List<GuideEpisode>();
        if (!root.TryGetProperty("episodes", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return episodes;
        }

        foreach (var e in list.EnumerateArray())
        {
            if (Int(e, "season_number") is int season && Int(e, "episode_number") is int number)
            {
                episodes.Add(new GuideEpisode(season, number, Str(e, "name"), ParseDate(Str(e, "air_date"))));
            }
        }

        return episodes;
    }

    private static DateTime? ParseDate(string? date)
        => DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? d
            : null;

    private static int? Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static (string Url, string? Token) TmdbUrl(string path, string apiKey, string? query = null)
    {
        // A v4 read access token is a long JWT and goes in a header; a v3 key is short and goes in the query.
        var isToken = apiKey.Length > 40;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(query))
        {
            parts.Add(query);
        }

        if (!isToken)
        {
            parts.Add("api_key=" + Uri.EscapeDataString(apiKey));
        }

        var url = "https://api.themoviedb.org/3/" + path + (parts.Count > 0 ? "?" + string.Join('&', parts) : string.Empty);
        return (url, isToken ? apiKey : null);
    }

    private async Task<EpisodeGuide?> GetFromTmdbAsync(string tmdbId, string apiKey, CancellationToken cancellationToken)
    {
        var (showUrl, token) = TmdbUrl($"tv/{Uri.EscapeDataString(tmdbId)}", apiKey);
        var show = await GetJsonAsync(showUrl, token, cancellationToken).ConfigureAwait(false);
        if (show is null)
        {
            return null;
        }

        List<int> seasons;
        using (var doc = JsonDocument.Parse(show))
        {
            seasons = doc.RootElement.TryGetProperty("seasons", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(s => Int(s, "season_number")).OfType<int>().ToList()
                : [];
        }

        // Up to 20 seasons per request, instead of one request each.
        var episodes = new List<GuideEpisode>();
        foreach (var batch in seasons.Chunk(TmdbSeasonsPerRequest))
        {
            var append = "append_to_response=" + string.Join(',', batch.Select(s => "season/" + s.ToString(CultureInfo.InvariantCulture)));
            var (url, _) = TmdbUrl($"tv/{Uri.EscapeDataString(tmdbId)}", apiKey, append);
            var json = await GetJsonAsync(url, token, cancellationToken).ConfigureAwait(false);
            if (json is not null)
            {
                episodes.AddRange(ParseTmdbAppendedSeasons(json, batch));
            }
        }

        return new EpisodeGuide("TMDb", episodes);
    }

    private async Task<string?> FindTvmazeIdAsync(SeriesIds ids, CancellationToken cancellationToken)
    {
        var lookups = new List<string>();
        if (!string.IsNullOrEmpty(ids.Tvdb))
        {
            lookups.Add("thetvdb=" + Uri.EscapeDataString(ids.Tvdb));
        }

        if (!string.IsNullOrEmpty(ids.Imdb))
        {
            lookups.Add("imdb=" + Uri.EscapeDataString(ids.Imdb));
        }

        foreach (var lookup in lookups)
        {
            if (!_tvmazeIds.TryGetValue(lookup, out var id)
                || (id is null && !IsFreshMiss(_tvmazeMisses.TryGetValue(lookup, out var missed) ? missed : null, DateTime.UtcNow)))
            {
                // The lookup answers with a redirect to the show, which the HTTP client follows.
                var json = await GetJsonAsync("https://api.tvmaze.com/lookup/shows?" + lookup, null, cancellationToken).ConfigureAwait(false);
                if (json is not null)
                {
                    using var doc = JsonDocument.Parse(json);
                    id = Int(doc.RootElement, "id")?.ToString(CultureInfo.InvariantCulture);
                }

                _tvmazeIds[lookup] = id;
                if (id is null)
                {
                    _tvmazeMisses[lookup] = DateTime.UtcNow;
                }
                else
                {
                    _tvmazeMisses.TryRemove(lookup, out _);
                }

                _dirty = true;
            }

            if (id is not null)
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>Whether a "TVmaze doesn't know this show" answer is recent enough to keep using.</summary>
    /// <param name="missedAt">When the lookup came back empty; null if unknown (caches saved by older versions).</param>
    /// <param name="now">The current time (UTC).</param>
    /// <returns>True to keep the miss; false to look the show up again.</returns>
    internal static bool IsFreshMiss(DateTime? missedAt, DateTime now)
        => missedAt is DateTime at && now - at < TvmazeMissCacheTime;

    private async Task<EpisodeGuide?> GetFromTvmazeAsync(string tvmazeId, CancellationToken cancellationToken)
    {
        var json = await GetJsonAsync($"https://api.tvmaze.com/shows/{tvmazeId}/episodes?specials=1", null, cancellationToken).ConfigureAwait(false);
        return json is null ? null : new EpisodeGuide("TVmaze", ParseTvmazeEpisodes(json));
    }

    /// <summary>Sends a GET, spaced out and retried on rate limits. Returns null for 404.</summary>
    private async Task<string?> GetJsonAsync(string url, string? bearerToken, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        var pace = url.StartsWith("https://api.themoviedb.org/", StringComparison.Ordinal) ? _tmdbPace : _tvmazePace;
        for (var attempt = 0; ; attempt++)
        {
            await pace.WaitTurnAsync(cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (bearerToken is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            }

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
            {
                await Task.Delay(RetryAfter.FromHeader(response.Headers.RetryAfter) ?? TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                continue;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Keeps requests to one service at least a set gap apart.</summary>
    private sealed class Pacer
    {
        private readonly TimeSpan _gap;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private DateTime _last = DateTime.MinValue;

        public Pacer(TimeSpan gap) => _gap = gap;

        public async Task WaitTurnAsync(CancellationToken cancellationToken)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var wait = _last + _gap - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }

                _last = DateTime.UtcNow;
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    /// <summary>The cache as saved on disk.</summary>
    internal sealed class CacheFile
    {
        public Dictionary<string, CachedGuide> Guides { get; set; } = [];

        public Dictionary<string, CachedCollection> Collections { get; set; } = [];

        // Missing in caches saved by older versions.
        public Dictionary<int, CachedDisc>? Discs { get; set; } = [];

        public Dictionary<string, string?> TvmazeIds { get; set; } = [];

        // When each lookup in TvmazeIds without an id was made. Missing in caches saved by older versions.
        public Dictionary<string, DateTime>? TvmazeMisses { get; set; } = [];
    }

    /// <summary>A saved episode guide and when it was fetched.</summary>
    internal sealed class CachedGuide
    {
        public DateTime Fetched { get; set; }

        public EpisodeGuide? Guide { get; set; }
    }

    /// <summary>A film's saved disc release (null if it had none) and when it was fetched.</summary>
    internal sealed class CachedDisc
    {
        public DateTime Fetched { get; set; }

        public DiscRelease? Release { get; set; }
    }

    /// <summary>A saved film collection and when it was fetched.</summary>
    internal sealed class CachedCollection
    {
        public DateTime Fetched { get; set; }

        public FilmCollection? Collection { get; set; }
    }
}
