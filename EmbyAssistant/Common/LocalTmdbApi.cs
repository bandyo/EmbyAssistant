using EmbyAssistant.Options;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EmbyAssistant.Common
{
    public class EpisodeGroupEntry
    {
        public int season_number { get; set; }
        public int episode_number { get; set; }
        public int order { get; set; }
    }

    public class EpisodeGroupSeason
    {
        public string name { get; set; }
        public string overview { get; set; }
        public string air_date { get; set; }
        public int order { get; set; }
        public List<EpisodeGroupEntry> episodes { get; set; } = new List<EpisodeGroupEntry>();
    }

    public class LocalEpisodeGroup
    {
        public string id { get; set; }
        public string description { get; set; }
        public List<EpisodeGroupSeason> groups { get; set; } = new List<EpisodeGroupSeason>();
    }

    public class SpecialEpisodeOrderItem
    {
        public int episode_number { get; set; }
        public int sort_season_number { get; set; }
        public int sort_episode_number { get; set; }
    }

    public class SpecialEpisodeOrderSeason
    {
        public int season_number { get; set; }
        public List<SpecialEpisodeOrderItem> episodes { get; set; } = new List<SpecialEpisodeOrderItem>();
    }

    public class LocalEpisodeOrder
    {
        public string description { get; set; }
        public List<SpecialEpisodeOrderSeason> seasons { get; set; } = new List<SpecialEpisodeOrderSeason>();
    }

    /// <summary>
    /// Local TMDB metadata scraping source supporting:
    /// - cache/ (passive cache) and override/ (highest priority custom overrides)
    /// - patches/ (partial JSON field merge)
    /// - images/ (poster, clearlogo, fanart, landscape, banner, discart, clearart, season-N, season-N-episode-M)
    /// - tags.json, external_ids.json (imdb/tvdb/douban/bgm), episodegroup.json (extended overview/air_date),
    ///   episodeorder.json (specials placement), and {us,jp}_content_rating_fallback.json.
    /// </summary>
    public class LocalTmdbApi
    {
        private readonly ILogger _logger;
        private readonly LruCache _episodeGroupCache = new LruCache(32);
        private readonly Dictionary<string, Dictionary<string, string>> _ratingFallbackMaps =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] SupportedImageExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".tbn" };

        private static readonly Dictionary<ImageType, string> ImageTypeFileNames = new Dictionary<ImageType, string>
        {
            [ImageType.Primary] = "poster",
            [ImageType.Logo] = "clearlogo",
            [ImageType.Backdrop] = "fanart",
            [ImageType.Thumb] = "landscape",
            [ImageType.Banner] = "banner",
            [ImageType.Disc] = "discart",
            [ImageType.Art] = "clearart"
        };

        public LocalTmdbApi()
        {
            _logger = Plugin.Instance?.Logger;
            InitializeDirectoryStructure();
        }

        public void InitializeDirectoryStructure(string explicitRoot = null)
        {
            var root = explicitRoot ?? Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions?.MetadataCacheRootFolder;
            if (string.IsNullOrWhiteSpace(root)) return;

            try
            {
                var subCategories = new[] { "tmdb-movies2", "tmdb-tv", "tmdb-collections" };
                foreach (var tier in new[] { "cache", "override" })
                {
                    foreach (var cat in subCategories)
                    {
                        Directory.CreateDirectory(Path.Combine(root, tier, cat));
                    }
                }
                Directory.CreateDirectory(Path.Combine(root, "cache", "douban"));
                LoadContentRatingFallbacks(root);
            }
            catch (Exception ex)
            {
                _logger?.Warn("LocalTmdbApi init directories failed: {0}", ex.Message);
            }
        }

        public static string GetCategoryFolder(BaseItem item) => item switch
        {
            Movie _ => "tmdb-movies2",
            BoxSet _ => "tmdb-collections",
            Series _ => "tmdb-tv",
            Season _ => "tmdb-tv",
            Episode _ => "tmdb-tv",
            _ => "tmdb-movies2"
        };

        public static string GetMetadataJsonFileName(BaseItem item) => item switch
        {
            Movie _ => "all.json",
            BoxSet _ => "all.json",
            Series _ => "series.json",
            Season s => $"season-{s.IndexNumber ?? 1}.json",
            Episode e => $"season-{e.ParentIndexNumber ?? 1}-episode-{e.IndexNumber ?? 1}.json",
            _ => "all.json"
        };

        /// <summary>
        /// Resolves metadata JSON according to LocalTmdbMode (Override P1, Cache P2/Online P2, plus patches/ merge).
        /// </summary>
        public string ResolveMetadataJson(string rootFolder, LocalTmdbCacheMode mode, string category, string tmdbId,
            string fileName, Func<string> onlineFetcher = null)
        {
            if (mode == LocalTmdbCacheMode.Off || string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(tmdbId))
                return onlineFetcher?.Invoke();

            var overridePath = Path.Combine(rootFolder, "override", category, tmdbId, fileName);
            var cachePath = Path.Combine(rootFolder, "cache", category, tmdbId, fileName);
            var patchPath = Path.Combine(rootFolder, "override", category, tmdbId, "patches", fileName);

            string resolved = null;
            bool cameFromOverride = false;

            // P1: Override cache is always highest priority when mode != Off
            if (File.Exists(overridePath))
            {
                resolved = File.ReadAllText(overridePath, Encoding.UTF8);
                cameFromOverride = true;
            }
            else if (mode == LocalTmdbCacheMode.CacheFirst && File.Exists(cachePath))
            {
                resolved = File.ReadAllText(cachePath, Encoding.UTF8);
            }
            else if (onlineFetcher != null)
            {
                resolved = onlineFetcher();
            }

            // Apply partial merge patch if patches/<fileName> exists
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(patchPath))
            {
                try
                {
                    var patchJson = File.ReadAllText(patchPath, Encoding.UTF8);
                    resolved = MergeJsonPatch(resolved, patchJson);
                }
                catch (Exception ex)
                {
                    _logger?.Warn("LocalTmdbApi patch merge failed ({0}): {1}", patchPath, ex.Message);
                }
            }

            // Write back to passive cache in OnlineAndCache or CacheFirst modes
            if (!cameFromOverride && !string.IsNullOrWhiteSpace(resolved) &&
                (mode == LocalTmdbCacheMode.OnlineAndCache || mode == LocalTmdbCacheMode.CacheFirst))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                    File.WriteAllText(cachePath, resolved, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    _logger?.Debug("LocalTmdbApi write cache failed ({0}): {1}", cachePath, ex.Message);
                }
            }

            return resolved;
        }

        /// <summary>
        /// Performs RFC 7396 recursive JSON Merge Patch (used for override/.../patches/*.json).
        /// </summary>
        public static string MergeJsonPatch(string baseJson, string patchJson)
        {
            var baseNode = JsonNode.Parse(baseJson);
            var patchNode = JsonNode.Parse(patchJson);
            var merged = MergeNodes(baseNode, patchNode);
            var jsonOpts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            return merged?.ToJsonString(jsonOpts) ?? baseJson;
        }

        private static JsonNode CloneNode(JsonNode node) =>
            node == null ? null : JsonNode.Parse(node.ToJsonString());

        private static JsonNode MergeNodes(JsonNode target, JsonNode patch)
        {
            if (patch is JsonObject patchObj)
            {
                var targetObj = target as JsonObject ?? new JsonObject();
                foreach (var kvp in patchObj.ToList())
                {
                    if (kvp.Value == null)
                    {
                        targetObj.Remove(kvp.Key);
                    }
                    else if (targetObj.TryGetPropertyValue(kvp.Key, out var existing) &&
                             existing is JsonObject && kvp.Value is JsonObject)
                    {
                        targetObj[kvp.Key] = MergeNodes(existing, CloneNode(kvp.Value));
                    }
                    else
                    {
                        targetObj[kvp.Key] = CloneNode(kvp.Value);
                    }
                }
                return targetObj;
            }

            return CloneNode(patch);
        }

        public string FindOverrideImagePath(string rootFolder, string category, string tmdbId,
            ImageType imageType, int? seasonNumber = null, int? episodeNumber = null)
        {
            if (string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(tmdbId)) return null;
            var imgDir = Path.Combine(rootFolder, "override", category, tmdbId, "images");
            if (!Directory.Exists(imgDir)) return null;

            string baseName;
            if (episodeNumber.HasValue && seasonNumber.HasValue)
            {
                if (imageType != ImageType.Primary) return null;
                baseName = $"season-{seasonNumber.Value}-episode-{episodeNumber.Value}";
            }
            else if (seasonNumber.HasValue)
            {
                if (imageType != ImageType.Primary) return null;
                baseName = $"season-{seasonNumber.Value}";
            }
            else if (!ImageTypeFileNames.TryGetValue(imageType, out baseName))
            {
                return null;
            }

            foreach (var ext in SupportedImageExtensions)
            {
                var candidate = Path.Combine(imgDir, baseName + ext);
                if (File.Exists(candidate)) return candidate;
            }

            return null;
        }

        public string[] ReadCustomTags(string rootFolder, string category, string tmdbId)
        {
            if (string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(tmdbId)) return Array.Empty<string>();
            var path = Path.Combine(rootFolder, "override", category, tmdbId, "tags.json");
            if (!File.Exists(path)) return Array.Empty<string>();

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    return tagsEl.EnumerateArray().Select(e => e.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug("ReadCustomTags failed ({0}): {1}", path, ex.Message);
            }
            return Array.Empty<string>();
        }

        public Dictionary<string, string> ReadCustomExternalIds(string rootFolder, string category, string tmdbId, int? seasonNumber = null)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(tmdbId)) return result;

            var path = Path.Combine(rootFolder, "override", category, tmdbId, "external_ids.json");
            if (!File.Exists(path)) return result;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                JsonElement targetEl = default;

                if (seasonNumber.HasValue)
                {
                    if (doc.RootElement.TryGetProperty("seasons", out var seasonsEl) && seasonsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in seasonsEl.EnumerateArray())
                        {
                            if (s.TryGetProperty("season_number", out var sn) && sn.TryGetInt32(out var sv) && sv == seasonNumber.Value &&
                                s.TryGetProperty("external_ids", out var sExt))
                            {
                                targetEl = sExt;
                                break;
                            }
                        }
                    }
                }
                else if (doc.RootElement.TryGetProperty("external_ids", out var extEl))
                {
                    targetEl = extEl;
                }

                if (targetEl.ValueKind == JsonValueKind.Object)
                {
                    AddIfPresent(targetEl, "imdb_id", "Imdb", result);
                    AddIfPresent(targetEl, "tvdb_id", "Tvdb", result);
                    AddIfPresent(targetEl, "douban_id", "Douban", result);
                    AddIfPresent(targetEl, "bgm_id", "Bangumi", result);
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug("ReadCustomExternalIds failed ({0}): {1}", path, ex.Message);
            }

            return result;
        }

        private static void AddIfPresent(JsonElement obj, string jsonProp, string providerKey, Dictionary<string, string> dest)
        {
            if (!obj.TryGetProperty(jsonProp, out var val)) return;
            var str = val.ValueKind == JsonValueKind.String ? val.GetString() :
                      val.ValueKind == JsonValueKind.Number ? val.GetRawText() : null;
            if (!string.IsNullOrWhiteSpace(str)) dest[providerKey] = str.Trim();
        }

        public LocalEpisodeGroup LoadEpisodeGroup(string seriesFolderPath, string rootFolder, string tmdbId)
        {
            var cacheKey = $"{tmdbId ?? string.Empty}|{seriesFolderPath ?? string.Empty}";
            if (_episodeGroupCache.TryGetFromCache(cacheKey, out LocalEpisodeGroup cached)) return cached;

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(rootFolder) && !string.IsNullOrWhiteSpace(tmdbId))
                candidates.Add(Path.Combine(rootFolder, "override", "tmdb-tv", tmdbId, "episodegroup.json"));
            if (!string.IsNullOrWhiteSpace(seriesFolderPath))
                candidates.Add(Path.Combine(seriesFolderPath, "episodegroup.json"));

            foreach (var file in candidates)
            {
                if (!File.Exists(file)) continue;
                try
                {
                    var group = JsonSerializer.Deserialize<LocalEpisodeGroup>(File.ReadAllText(file, Encoding.UTF8));
                    if (group != null)
                    {
                        _episodeGroupCache.AddOrUpdateCache(cacheKey, group);
                        return group;
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Warn("LoadEpisodeGroup parse failed ({0}): {1}", file, ex.Message);
                }
            }

            return null;
        }

        public (int RealSeason, int RealEpisode)? MapEpisodeFromGroup(LocalEpisodeGroup group, int localSeason, int localEpisode)
        {
            if (group?.groups == null) return null;
            var g = group.groups.FirstOrDefault(s => s.order == localSeason);
            if (g?.episodes == null) return null;

            // Spec: inner order is localEpisode - 1 (0-based)
            var ep = g.episodes.FirstOrDefault(e => e.order == localEpisode - 1);
            if (ep == null) return null;
            return (ep.season_number, ep.episode_number);
        }

        public (int SortSeason, int SortEpisode)? GetSpecialEpisodeSortPlacement(string rootFolder, string tmdbId, int specialEpisodeNumber)
        {
            if (string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(tmdbId)) return null;
            var path = Path.Combine(rootFolder, "override", "tmdb-tv", tmdbId, "episodeorder.json");
            if (!File.Exists(path)) return null;

            try
            {
                var order = JsonSerializer.Deserialize<LocalEpisodeOrder>(File.ReadAllText(path, Encoding.UTF8));
                var season0 = order?.seasons?.FirstOrDefault(s => s.season_number == 0);
                var entry = season0?.episodes?.FirstOrDefault(e => e.episode_number == specialEpisodeNumber);
                if (entry != null) return (entry.sort_season_number, entry.sort_episode_number);
            }
            catch (Exception ex)
            {
                _logger?.Debug("GetSpecialEpisodeSortPlacement failed: {0}", ex.Message);
            }

            return null;
        }

        public void LoadContentRatingFallbacks(string rootFolder)
        {
            _ratingFallbackMaps.Clear();
            foreach (var cat in new[] { "tmdb-movies2", "tmdb-tv" })
            {
                foreach (var country in new[] { "us", "jp" })
                {
                    var path = Path.Combine(rootFolder, "override", cat, $"{country}_content_rating_fallback.json");
                    if (!File.Exists(path)) continue;
                    try
                    {
                        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path, Encoding.UTF8));
                        if (map != null)
                        {
                            _ratingFallbackMaps[$"{cat}:{country}"] = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.Debug("LoadContentRatingFallback failed ({0}): {1}", path, ex.Message);
                    }
                }
            }
        }

        public string MapContentRatingFallback(string category, string targetCountry, string sourceRating)
        {
            if (string.IsNullOrWhiteSpace(sourceRating) || string.IsNullOrWhiteSpace(targetCountry)) return sourceRating;
            var key = $"{category}:{targetCountry.ToLowerInvariant()}";
            if (_ratingFallbackMaps.TryGetValue(key, out var map) && map.TryGetValue(sourceRating.Trim(), out var mapped))
            {
                return mapped;
            }
            return sourceRating;
        }
    }
}
