using EmbyAssistant.Options;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Common.LanguageUtility;
using static EmbyAssistant.Options.MetadataEnhanceOptions;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.Common
{
    public class DoubanPersonCredit
    {
        public string Name { get; set; }
        public string LatinName { get; set; }
        public string Character { get; set; }
        public string Role { get; set; }
    }

    public class DoubanSubjectMetadata
    {
        public string DoubanId { get; set; }
        public string ImdbId { get; set; }
        public string Title { get; set; }
        public string OriginalTitle { get; set; }
        public string Overview { get; set; }
        public float? Rating { get; set; }
        public int? RatingCount { get; set; }
        public float? RottenTomatoesCriticRating { get; set; }
        public string PosterUrl { get; set; }
        public int? Year { get; set; }
        public List<string> Genres { get; set; } = new List<string>();
        public List<DoubanPersonCredit> Credits { get; set; } = new List<DoubanPersonCredit>();
        public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Pre-built local Douban cache & auxiliary scraping engine:
    /// - Cache directory: <MetadataCacheRoot>/cache/douban/<doubanId>_<imdbId>/subject.json + seasons.json
    /// - Negative cache placeholder: 0_<imdbId>
    /// - Rate-limited single-thread cache builder with lookback window, 30d/8h refresh cooldown, Rotten Tomatoes sync,
    ///   season table builder ("第X季"), single-item on-edit build, and bulk library application.
    /// </summary>
    public class DoubanApi
    {
        public const string DoubanProviderKey = "Douban";

        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IHttpClient _httpClient;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;

        private readonly Dictionary<string, string> _imdbToDoubanDir = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _doubanIdToDir = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _indexLock = new object();

        public DoubanApi(ILibraryManager libraryManager, IHttpClient httpClient,
            IProviderManager providerManager, IFileSystem fileSystem)
        {
            _logger = Plugin.Instance?.Logger;
            _libraryManager = libraryManager;
            _httpClient = httpClient;
            _providerManager = providerManager;
            _fileSystem = fileSystem;

            RebuildCacheDirectoryIndex();
        }

        public string GetDoubanCacheRoot()
        {
            var root = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions?.MetadataCacheRootFolder;
            if (string.IsNullOrWhiteSpace(root)) return null;
            return Path.Combine(root, "cache", "douban");
        }

        public void RebuildCacheDirectoryIndex()
        {
            var doubanRoot = GetDoubanCacheRoot();
            if (string.IsNullOrWhiteSpace(doubanRoot) || !Directory.Exists(doubanRoot)) return;

            lock (_indexLock)
            {
                _imdbToDoubanDir.Clear();
                _doubanIdToDir.Clear();

                foreach (var dir in Directory.EnumerateDirectories(doubanRoot))
                {
                    var name = Path.GetFileName(dir);
                    var parts = name.Split('_');
                    if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]) && parts[0] != "0")
                    {
                        _doubanIdToDir[parts[0]] = dir;
                    }
                    if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    {
                        _imdbToDoubanDir[parts[1]] = dir;
                    }
                }
            }
        }

        public bool IsNegativeCachedImdb(string imdbId)
        {
            if (string.IsNullOrWhiteSpace(imdbId)) return false;
            lock (_indexLock)
            {
                return _imdbToDoubanDir.TryGetValue(imdbId, out var dir) &&
                       Path.GetFileName(dir).StartsWith("0_", StringComparison.Ordinal);
            }
        }

        public string GetCachedSubjectDirectory(string doubanId, string imdbId)
        {
            lock (_indexLock)
            {
                if (!string.IsNullOrWhiteSpace(doubanId) && _doubanIdToDir.TryGetValue(doubanId, out var byDouban))
                    return byDouban;
                if (!string.IsNullOrWhiteSpace(imdbId) && _imdbToDoubanDir.TryGetValue(imdbId, out var byImdb) &&
                    !Path.GetFileName(byImdb).StartsWith("0_", StringComparison.Ordinal))
                    return byImdb;
            }
            return null;
        }

        public DoubanSubjectMetadata LoadCachedMetadata(string doubanId, string imdbId)
        {
            var dir = GetCachedSubjectDirectory(doubanId, imdbId);
            if (string.IsNullOrEmpty(dir)) return null;

            var jsonPath = Path.Combine(dir, "subject.json");
            if (!File.Exists(jsonPath)) return null;

            try
            {
                return JsonSerializer.Deserialize<DoubanSubjectMetadata>(File.ReadAllText(jsonPath, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        public Dictionary<string, string> LoadSeasonTable(string doubanId, string imdbId)
        {
            var dir = GetCachedSubjectDirectory(doubanId, imdbId);
            if (string.IsNullOrEmpty(dir)) return null;

            var seasonsPath = Path.Combine(dir, "seasons.json");
            if (!File.Exists(seasonsPath)) return null;

            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(seasonsPath, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        public bool ShouldRefreshRating(BaseItem item, string subjectJsonPath, DoubanSubjectMetadata existing, int lookbackDays)
        {
            if (!File.Exists(subjectJsonPath)) return true;

            var premiere = item.PremiereDate ?? item.DateCreated;
            var now = DateTimeOffset.UtcNow;
            if ((now - premiere).TotalDays > lookbackDays) return false;

            var lastWrite = File.GetLastWriteTimeUtc(subjectJsonPath);
            var age = DateTime.UtcNow - lastWrite;

            // Unrated & premiered within 30 days -> 8-hour cooldown
            if ((existing?.Rating == null || existing.Rating <= 0) && (now - premiere).TotalDays <= 30)
            {
                return age >= TimeSpan.FromHours(8);
            }

            // Standard cooldown -> 30 days
            return age >= TimeSpan.FromDays(30);
        }

        public void SaveCachedMetadata(DoubanSubjectMetadata meta)
        {
            var root = GetDoubanCacheRoot();
            if (string.IsNullOrWhiteSpace(root) || meta == null) return;

            var doubanId = string.IsNullOrWhiteSpace(meta.DoubanId) ? "0" : meta.DoubanId.Trim();
            var folderName = string.IsNullOrWhiteSpace(meta.ImdbId) ? doubanId : $"{doubanId}_{meta.ImdbId.Trim()}";
            var dir = Path.Combine(root, folderName);
            Directory.CreateDirectory(dir);

            if (doubanId != "0")
            {
                var jsonPath = Path.Combine(dir, "subject.json");
                var jsonOpts = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                File.WriteAllText(jsonPath, JsonSerializer.Serialize(meta, jsonOpts), Encoding.UTF8);
            }

            lock (_indexLock)
            {
                if (doubanId != "0") _doubanIdToDir[doubanId] = dir;
                if (!string.IsNullOrWhiteSpace(meta.ImdbId)) _imdbToDoubanDir[meta.ImdbId.Trim()] = dir;
            }
        }

        public void SaveSeasonTable(string doubanId, string imdbId, Dictionary<string, string> seasons)
        {
            var dir = GetCachedSubjectDirectory(doubanId, imdbId);
            if (string.IsNullOrEmpty(dir)) return;

            var path = Path.Combine(dir, "seasons.json");
            File.WriteAllText(path, JsonSerializer.Serialize(seasons ?? new Dictionary<string, string>(), new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }

        public async Task<DoubanSubjectMetadata> FetchAndCacheDoubanSubjectAsync(string doubanId, string imdbId,
            CancellationToken cancellationToken)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(doubanId) && !string.IsNullOrWhiteSpace(imdbId))
                {
                    doubanId = await LookupDoubanIdByImdbAsync(imdbId, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(doubanId))
                    {
                        // Create negative cache placeholder 0_<imdbId>
                        SaveCachedMetadata(new DoubanSubjectMetadata { DoubanId = "0", ImdbId = imdbId });
                        return null;
                    }
                }

                if (string.IsNullOrWhiteSpace(doubanId)) return null;

                var subjectUrl = $"https://frodo.douban.com/api/v2/movie/{doubanId}?apikey=0ac44ae016490db2204ce0a042db2916";
                var json = await SendDoubanGetAsync(subjectUrl, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json)) return null;

                var meta = ParseDoubanSubjectJson(json, doubanId, imdbId);
                if (meta == null) return null;

                // Optionally sync Rotten Tomatoes critic score from OMDb/Wikidata or Douban metadata if available
                if (!string.IsNullOrWhiteSpace(meta.ImdbId))
                {
                    meta.RottenTomatoesCriticRating = await FetchRottenTomatoesRatingAsync(meta.ImdbId, cancellationToken).ConfigureAwait(false);
                }

                SaveCachedMetadata(meta);
                return meta;
            }
            catch (Exception ex)
            {
                _logger?.Debug("FetchAndCacheDoubanSubjectAsync failed (douban={0}, imdb={1}): {2}", doubanId, imdbId, ex.Message);
                return null;
            }
        }

        private async Task<string> LookupDoubanIdByImdbAsync(string imdbId, CancellationToken ct)
        {
            var url = $"https://api.douban.com/v2/movie/imdb/{Uri.EscapeDataString(imdbId)}?apikey=0ac44ae016490db2204ce0a042db2916";
            var json = await SendDoubanGetAsync(url, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("id", out var idEl))
                {
                    var raw = idEl.GetString() ?? string.Empty;
                    var match = Regex.Match(raw, @"(\d+)");
                    if (match.Success) return match.Groups[1].Value;
                }
            }
            catch { }
            return null;
        }

        public static DoubanSubjectMetadata ParseDoubanSubjectJson(string json, string fallbackDoubanId = null, string fallbackImdbId = null)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var meta = new DoubanSubjectMetadata
            {
                DoubanId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? fallbackDoubanId : fallbackDoubanId,
                ImdbId = fallbackImdbId,
                Title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() : null,
                OriginalTitle = root.TryGetProperty("original_title", out var otEl) ? otEl.GetString() : null,
                Overview = root.TryGetProperty("intro", out var introEl) ? introEl.GetString() :
                           (root.TryGetProperty("summary", out var sumEl) ? sumEl.GetString() : null),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            if (root.TryGetProperty("year", out var yEl) && int.TryParse(yEl.GetString(), out var yr))
                meta.Year = yr;

            if (root.TryGetProperty("rating", out var rEl) && rEl.ValueKind == JsonValueKind.Object)
            {
                if (rEl.TryGetProperty("value", out var vEl) && vEl.TryGetSingle(out var val) && val > 0)
                    meta.Rating = val;
                if (rEl.TryGetProperty("count", out var cEl) && cEl.TryGetInt32(out var cnt))
                    meta.RatingCount = cnt;
            }

            if (root.TryGetProperty("pic", out var picEl) && picEl.ValueKind == JsonValueKind.Object)
            {
                meta.PosterUrl = picEl.TryGetProperty("large", out var lp) ? lp.GetString() :
                                 (picEl.TryGetProperty("normal", out var np) ? np.GetString() : null);
            }

            if (root.TryGetProperty("genres", out var gEl) && gEl.ValueKind == JsonValueKind.Array)
            {
                meta.Genres = gEl.EnumerateArray().Select(x => x.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            }

            if (root.TryGetProperty("actors", out var actorsEl) && actorsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in actorsEl.EnumerateArray())
                {
                    meta.Credits.Add(new DoubanPersonCredit
                    {
                        Name = a.TryGetProperty("name", out var n) ? n.GetString() : null,
                        LatinName = a.TryGetProperty("latin_name", out var ln) ? ln.GetString() : null,
                        Character = a.TryGetProperty("character", out var ch) ? ch.GetString() : null,
                        Role = "Actor"
                    });
                }
            }

            if (root.TryGetProperty("directors", out var dirsEl) && dirsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in dirsEl.EnumerateArray())
                {
                    meta.Credits.Add(new DoubanPersonCredit
                    {
                        Name = d.TryGetProperty("name", out var n) ? n.GetString() : null,
                        LatinName = d.TryGetProperty("latin_name", out var ln) ? ln.GetString() : null,
                        Role = "Director"
                    });
                }
            }

            return meta;
        }

        private async Task<float?> FetchRottenTomatoesRatingAsync(string imdbId, CancellationToken ct)
        {
            try
            {
                using var resp = await _httpClient.SendAsync(new HttpRequestOptions
                {
                    Url = $"https://www.omdbapi.com/?i={Uri.EscapeDataString(imdbId)}&apikey=trilogy",
                    CancellationToken = ct,
                    AcceptHeader = "application/json",
                    BufferContent = true
                }, "GET").ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.OK) return null;

                using var reader = new StreamReader(resp.Content);
                var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("Ratings", out var ratings) && ratings.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in ratings.EnumerateArray())
                    {
                        if (r.TryGetProperty("Source", out var src) &&
                            string.Equals(src.GetString(), "Rotten Tomatoes", StringComparison.OrdinalIgnoreCase) &&
                            r.TryGetProperty("Value", out var val))
                        {
                            var raw = (val.GetString() ?? string.Empty).TrimEnd('%');
                            if (float.TryParse(raw, out var score)) return score;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private async Task<string> SendDoubanGetAsync(string url, CancellationToken ct)
        {
            var opts = new HttpRequestOptions
            {
                Url = url,
                CancellationToken = ct,
                AcceptHeader = "application/json",
                BufferContent = true,
                UserAgent = "MicroMessenger/8.0.47(0x18002f2c) NetType/WIFI Language/zh_CN",
                EnableDefaultUserAgent = false,
                RequestHeaders =
                {
                    ["Referer"] = "https://servicewechat.com/wx2f9b06c1de1ccfca/91/page-frame.html"
                }
            };

            using var response = await _httpClient.SendAsync(opts, "GET").ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            using var reader = new StreamReader(response.Content, Encoding.UTF8);
            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        public bool ApplyDoubanMetadataToItem(BaseItem item, DoubanSubjectMetadata meta, bool forceOverwriteChinese = false)
        {
            if (item == null || meta == null) return false;
            bool modified = false;
            var preferTrad = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions?.PreferTraditionalChinese ?? false;

            if (!string.IsNullOrWhiteSpace(meta.DoubanId) &&
                (!item.ProviderIds.TryGetValue(DoubanProviderKey, out var existingId) || existingId != meta.DoubanId))
            {
                item.ProviderIds[DoubanProviderKey] = meta.DoubanId;
                modified = true;
            }

            if (IsDoubanFieldSelected(DoubanScrapeField.Rating))
            {
                if (meta.Rating.HasValue && meta.Rating.Value > 0 && item.CommunityRating != meta.Rating.Value)
                {
                    item.CommunityRating = meta.Rating.Value;
                    modified = true;
                }
                if (meta.RottenTomatoesCriticRating.HasValue && meta.RottenTomatoesCriticRating.Value > 0 &&
                    item.CriticRating != meta.RottenTomatoesCriticRating.Value)
                {
                    item.CriticRating = meta.RottenTomatoesCriticRating.Value;
                    modified = true;
                }
            }

            if (IsDoubanFieldSelected(DoubanScrapeField.NameOverview))
            {
                if (!item.IsFieldLocked(MetadataFields.Name) && !string.IsNullOrWhiteSpace(meta.Title) &&
                    (forceOverwriteChinese || !IsChinese(item.Name)))
                {
                    item.Name = ApplyChineseVariantPreference(meta.Title, preferTrad);
                    modified = true;
                }

                if (!item.IsFieldLocked(MetadataFields.Overview) && !string.IsNullOrWhiteSpace(meta.Overview) &&
                    (forceOverwriteChinese || !IsChinese(item.Overview)))
                {
                    item.Overview = ApplyChineseVariantPreference(meta.Overview, preferTrad);
                    modified = true;
                }
            }

            if (IsDoubanFieldSelected(DoubanScrapeField.CastCharacter) && meta.Credits != null && meta.Credits.Count > 0)
            {
                var people = _libraryManager.GetItemPeople(item);
                bool peopleChanged = false;

                foreach (var person in people)
                {
                    var match = meta.Credits.FirstOrDefault(c =>
                        (!string.IsNullOrWhiteSpace(c.LatinName) && string.Equals(c.LatinName, person.Name, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(c.Name) && string.Equals(c.Name, person.Name, StringComparison.OrdinalIgnoreCase)));
                    if (match == null) continue;

                    if (!string.IsNullOrWhiteSpace(match.Name) && (forceOverwriteChinese || !IsChinese(person.Name)))
                    {
                        person.Name = ApplyChineseVariantPreference(CleanPersonName(match.Name), preferTrad);
                        peopleChanged = true;
                    }
                    if (!string.IsNullOrWhiteSpace(match.Character) && (forceOverwriteChinese || !IsChinese(person.Role)))
                    {
                        person.Role = ApplyChineseVariantPreference(match.Character, preferTrad);
                        peopleChanged = true;
                    }
                }

                if (peopleChanged)
                {
                    _libraryManager.UpdatePeople(item, people);
                    modified = true;
                }
            }

            if (modified)
            {
                _libraryManager.UpdateItems(new List<BaseItem> { item }, null,
                    ItemUpdateType.MetadataDownload, false, false, null, CancellationToken.None);
            }

            return modified;
        }

        public int ApplyCachedDoubanMetadataToLibrary()
        {
            RebuildCacheDirectoryIndex();
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Movie), nameof(Series), nameof(Season) },
                Recursive = true
            });

            int updated = 0;
            foreach (var item in items)
            {
                item.ProviderIds.TryGetValue(DoubanProviderKey, out var doubanId);
                item.ProviderIds.TryGetValue(MetadataProviders.Imdb.ToString(), out var imdbId);

                var meta = LoadCachedMetadata(doubanId, imdbId);
                if (meta != null && ApplyDoubanMetadataToItem(item, meta))
                {
                    updated++;
                }

                // Populate Season Douban IDs from Series seasons.json
                if (item is Series series)
                {
                    var seasonTable = LoadSeasonTable(doubanId, imdbId);
                    if (seasonTable != null && seasonTable.Count > 0)
                    {
                        var seasons = _libraryManager.GetItemList(new InternalItemsQuery
                        {
                            ParentIds = new[] { series.InternalId },
                            IncludeItemTypes = new[] { nameof(Season) }
                        }).OfType<Season>();
                        foreach (var season in seasons)
                        {
                            string sDoubanId = null;
                            if (season.IndexNumber.HasValue &&
                                seasonTable.TryGetValue(season.IndexNumber.Value.ToString(), out sDoubanId) &&
                                !string.IsNullOrWhiteSpace(sDoubanId))
                            {
                                var sMeta = LoadCachedMetadata(sDoubanId, null);
                                if (sMeta != null)
                                {
                                    if (ApplyDoubanMetadataToItem(season, sMeta)) updated++;
                                }
                                else if (!season.ProviderIds.ContainsKey(DoubanProviderKey))
                                {
                                    season.ProviderIds[DoubanProviderKey] = sDoubanId;
                                    _libraryManager.UpdateItems(new List<BaseItem> { season }, null,
                                        ItemUpdateType.MetadataEdit, false, false, null, CancellationToken.None);
                                }
                            }
                        }
                    }
                }
            }

            _logger?.Info("DoubanApi - Bulk applied cached metadata to {0} items.", updated);
            return updated;
        }
    }
}
