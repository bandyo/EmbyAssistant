using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.Common
{
    public class IntroDbSegmentResult
    {
        public string Source { get; set; }
        public double? IntroStartSeconds { get; set; }
        public double? IntroEndSeconds { get; set; }
        public double? CreditsStartSeconds { get; set; }
        public DateTimeOffset CachedAtUtc { get; set; } = DateTimeOffset.UtcNow;

        public bool HasAnyMarker =>
            (IntroStartSeconds.HasValue && IntroEndSeconds.HasValue && IntroEndSeconds.Value > IntroStartSeconds.Value) ||
            (CreditsStartSeconds.HasValue && CreditsStartSeconds.Value > 0);
    }

    /// <summary>
    /// Unified IntroDb aggregator querying theintrodb.org (Tidb), introdb.app (IntroDb), and skipdb.tv (SkipDb)
    /// in configurable priority order with 6-hour LRU + disk caching.
    /// </summary>
    public class IntroDbApi
    {
        private readonly ILogger _logger;
        private readonly IHttpClient _httpClient;
        private readonly string _cacheDir;
        private readonly LruCache _memCache = new LruCache(256);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

        public IntroDbApi(IHttpClient httpClient, IApplicationPaths applicationPaths)
        {
            _logger = Plugin.Instance?.Logger;
            _httpClient = httpClient;
            _cacheDir = Path.Combine(applicationPaths.CachePath, "embyassistant_introdb");
            Directory.CreateDirectory(_cacheDir);
        }

        public async Task<IntroDbSegmentResult> FetchSegmentsAsync(BaseItem item, CancellationToken cancellationToken)
        {
            if (item == null) return null;
            var opts = Plugin.Instance.GetPluginOptions().IntroSkipOptions;
            if (!opts.EnableUnifiedIntroDb) return null;

            string tmdbId = null;
            string imdbId = null;
            int? season = null;
            int? episode = null;
            bool isMovie = item is Movie;

            if (item is Episode ep)
            {
                tmdbId = ep.Series?.GetProviderId(MetadataProviders.Tmdb);
                imdbId = ep.Series?.GetProviderId(MetadataProviders.Imdb);
                season = ep.ParentIndexNumber;
                episode = ep.IndexNumber;
                if (!season.HasValue || !episode.HasValue) return null;
            }
            else if (item is Movie mv)
            {
                tmdbId = mv.GetProviderId(MetadataProviders.Tmdb);
                imdbId = mv.GetProviderId(MetadataProviders.Imdb);
            }
            else
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(tmdbId) && string.IsNullOrWhiteSpace(imdbId)) return null;

            var cacheKey = isMovie ? $"movie_{tmdbId}_{imdbId}" : $"tv_{tmdbId}_{imdbId}_s{season}e{episode}";
            var cached = TryReadCache(cacheKey);
            if (cached != null) return cached;

            var sources = (opts.UnifiedIntroDbPriority ?? "Tidb,IntroDb,SkipDb")
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .ToArray();

            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntroDbSegmentResult result = null;

                if (source.Equals("Tidb", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(tmdbId))
                {
                    result = await QueryTheIntroDbAsync(isMovie, tmdbId, season, episode, opts.TidbApiKey, cancellationToken).ConfigureAwait(false);
                }
                else if (source.Equals("IntroDb", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(imdbId) && !isMovie)
                {
                    result = await QueryIntroDbAppAsync(imdbId, season.Value, episode.Value, opts.IntroDbApiKey, cancellationToken).ConfigureAwait(false);
                }
                else if (source.Equals("SkipDb", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(imdbId))
                {
                    result = await QuerySkipDbAsync(isMovie, imdbId, season, episode, cancellationToken).ConfigureAwait(false);
                }

                if (result != null && result.HasAnyMarker)
                {
                    WriteCache(cacheKey, result);
                    return result;
                }
            }

            // Cache empty miss for 6 hours to prevent repeated redundant requests
            WriteCache(cacheKey, new IntroDbSegmentResult { Source = "None" });
            return null;
        }

        private async Task<IntroDbSegmentResult> QueryTheIntroDbAsync(bool isMovie, string tmdbId, int? season, int? episode,
            string apiKey, CancellationToken ct)
        {
            var url = isMovie
                ? $"https://api.theintrodb.org/v1/media?tmdb_id={Uri.EscapeDataString(tmdbId)}&type=movie"
                : $"https://api.theintrodb.org/v1/media?tmdb_id={Uri.EscapeDataString(tmdbId)}&season={season}&episode={episode}";

            var json = await SendGetAsync(url, apiKey, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return ParseGenericIntroJson(json, "Tidb");
        }

        private async Task<IntroDbSegmentResult> QueryIntroDbAppAsync(string imdbId, int season, int episode,
            string apiKey, CancellationToken ct)
        {
            var url = $"https://api.introdb.app/intro?imdb_id={Uri.EscapeDataString(imdbId)}&season={season}&episode={episode}";
            var json = await SendGetAsync(url, apiKey, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return ParseGenericIntroJson(json, "IntroDb");
        }

        private async Task<IntroDbSegmentResult> QuerySkipDbAsync(bool isMovie, string imdbId, int? season, int? episode,
            CancellationToken ct)
        {
            var url = isMovie
                ? $"https://api.skipdb.tv/v1/segments?imdb_id={Uri.EscapeDataString(imdbId)}"
                : $"https://api.skipdb.tv/v1/segments?imdb_id={Uri.EscapeDataString(imdbId)}&season={season}&episode={episode}";

            var json = await SendGetAsync(url, null, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return ParseGenericIntroJson(json, "SkipDb");
        }

        public static IntroDbSegmentResult ParseGenericIntroJson(string json, string sourceName)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var result = new IntroDbSegmentResult { Source = sourceName };

                // Format A: { "start_sec": 10.5, "end_sec": 95.0 } (introdb.app)
                if (TryGetDouble(root, "start_sec", out var s1) && TryGetDouble(root, "end_sec", out var e1))
                {
                    result.IntroStartSeconds = s1;
                    result.IntroEndSeconds = e1;
                }
                else if (TryGetDouble(root, "start_ms", out var sm1) && TryGetDouble(root, "end_ms", out var em1))
                {
                    result.IntroStartSeconds = sm1 / 1000.0;
                    result.IntroEndSeconds = em1 / 1000.0;
                }

                // Format B: { "intro": { "start_sec"/"start_ms": ... }, "credits": { "start_sec"/"start_ms": ... } } (theintrodb.org)
                if (root.TryGetProperty("intro", out var introEl) && introEl.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetSeconds(introEl, "start", out var isec) && TryGetSeconds(introEl, "end", out var esec))
                    {
                        result.IntroStartSeconds = isec;
                        result.IntroEndSeconds = esec;
                    }
                }

                if (root.TryGetProperty("credits", out var credEl) && credEl.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetSeconds(credEl, "start", out var csec))
                    {
                        result.CreditsStartSeconds = csec;
                    }
                }

                // Format C: { "segments": [ { "type": "intro", "start": ..., "end": ... }, { "type": "credits", ... } ] } (skipdb.tv)
                if (root.TryGetProperty("segments", out var segsEl) && segsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var seg in segsEl.EnumerateArray())
                    {
                        var segType = seg.TryGetProperty("type", out var tp) ? tp.GetString() : string.Empty;
                        if (string.Equals(segType, "intro", StringComparison.OrdinalIgnoreCase) &&
                            TryGetSeconds(seg, "start", out var ss) && TryGetSeconds(seg, "end", out var se))
                        {
                            result.IntroStartSeconds = ss;
                            result.IntroEndSeconds = se;
                        }
                        else if ((string.Equals(segType, "credits", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(segType, "outro", StringComparison.OrdinalIgnoreCase)) &&
                                 TryGetSeconds(seg, "start", out var cs))
                        {
                            result.CreditsStartSeconds = cs;
                        }
                    }
                }

                return result;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetSeconds(JsonElement obj, string prefix, out double seconds)
        {
            if (TryGetDouble(obj, prefix + "_sec", out seconds)) return true;
            if (TryGetDouble(obj, prefix, out seconds)) return true;
            if (TryGetDouble(obj, prefix + "_ms", out var ms))
            {
                seconds = ms / 1000.0;
                return true;
            }
            seconds = 0;
            return false;
        }

        private static bool TryGetDouble(JsonElement obj, string prop, out double val)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out val))
                return true;
            val = 0;
            return false;
        }

        private async Task<string> SendGetAsync(string url, string apiKey, CancellationToken ct)
        {
            try
            {
                var req = new HttpRequestOptions
                {
                    Url = url,
                    CancellationToken = ct,
                    AcceptHeader = "application/json",
                    BufferContent = true,
                    TimeoutMs = 15000,
                    UserAgent = Plugin.Instance?.UserAgent ?? "EmbyAssistant"
                };
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.RequestHeaders["Authorization"] = $"Bearer {apiKey}";
                    req.RequestHeaders["X-API-Key"] = apiKey;
                }

                using var resp = await _httpClient.SendAsync(req, "GET").ConfigureAwait(false);
                _logger?.Debug("UnifiedIntroDb GET {0} -> {1}", url, (int)resp.StatusCode);
                if (resp.StatusCode != HttpStatusCode.OK) return null;

                using var reader = new StreamReader(resp.Content, Encoding.UTF8);
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Debug("UnifiedIntroDb request error ({0}): {1}", url, ex.Message);
                return null;
            }
        }

        private IntroDbSegmentResult TryReadCache(string cacheKey)
        {
            if (_memCache.TryGetFromCache(cacheKey, out IntroDbSegmentResult mem) &&
                DateTimeOffset.UtcNow - mem.CachedAtUtc <= CacheTtl)
            {
                return mem.HasAnyMarker ? mem : null;
            }

            var path = Path.Combine(_cacheDir, cacheKey + ".json");
            if (!File.Exists(path)) return null;

            try
            {
                var disk = JsonSerializer.Deserialize<IntroDbSegmentResult>(File.ReadAllText(path, Encoding.UTF8));
                if (disk != null && DateTimeOffset.UtcNow - disk.CachedAtUtc <= CacheTtl)
                {
                    _memCache.AddOrUpdateCache(cacheKey, disk);
                    return disk.HasAnyMarker ? disk : null;
                }
            }
            catch { }
            return null;
        }

        private void WriteCache(string cacheKey, IntroDbSegmentResult result)
        {
            _memCache.AddOrUpdateCache(cacheKey, result);
            try
            {
                var path = Path.Combine(_cacheDir, cacheKey + ".json");
                File.WriteAllText(path, JsonSerializer.Serialize(result), Encoding.UTF8);
            }
            catch { }
        }
    }
}
