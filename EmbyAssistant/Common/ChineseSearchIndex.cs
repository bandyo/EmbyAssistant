using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TinyPinyin;

namespace EmbyAssistant.Common
{
    public class SearchIndexEntry
    {
        public long InternalId { get; set; }
        public string ItemType { get; set; }
        public string SimplifiedCleaned { get; set; }
        public string DigitNormalized { get; set; }
        public string FullPinyin { get; set; }
        public string FuzzyPinyin { get; set; }
        public string[] PinyinInitialVariants { get; set; }
        public string[] CharSyllables { get; set; }
        public string OriginalTitleCleaned { get; set; }
        public string ProductionYear { get; set; }
        public string ExtraKeywords { get; set; }
    }

    public class SearchIndexCacheSnapshot
    {
        public int SchemaVersion { get; set; } = 2;
        public bool IncludeEpisodesAndSeasons { get; set; }
        public DateTimeOffset SavedUtc { get; set; }
        public List<SearchIndexEntry> Entries { get; set; } = new List<SearchIndexEntry>();
    }

    /// <summary>
    /// High-speed, zero-native-dependency in-memory Chinese &amp; Pinyin search index with persistent disk cache.
    /// Features:
    /// 1) Fast startup (&lt;1s) via on-demand item indexing (optional Episodes/Seasons) + persistent cache file
    /// 2) Relevance-scored matching (exact &gt; prefix &gt; initials &gt; full pinyin &gt; hybrid &gt; fuzzy &gt; contains)
    /// 3) Hybrid CJK+Pinyin matching (哈利bt, 蜘蛛xia, zhizhu侠), multi-word space AND search (蜘蛛侠 2021),
    ///    Chinese↔Arabic numeral equivalence (蜘蛛侠3 ↔ 蜘蛛侠三), and Mandarin fuzzy Pinyin tolerance
    /// </summary>
    public class ChineseSearchIndex
    {
        private static readonly Regex CleanSymbolRegex =
            new Regex(@"[\s·•・∙⋅‧\.\-_:/\\\|""'‘’“”《》〈〉「」『』【】\[\]\(\)（）,，。！!？?~～@#\$%\^&\*\+=;；:：]+",
                RegexOptions.Compiled);

        private static readonly Regex PureAsciiLettersRegex =
            new Regex(@"^[a-zA-Z0-9]+$", RegexOptions.Compiled);

        private static readonly Regex FuzzyNasalRegex =
            new Regex(@"(a|e|i)ng(?![aeiouv])", RegexOptions.Compiled);

        private static readonly Regex ChineseNumeralSeqRegex =
            new Regex(@"[零〇一二两三四五六七八九十壹贰叁肆伍陆柒捌玖拾]+", RegexOptions.Compiled);

        private static readonly char[] TokenSplitChars = { ' ', '\t', '\r', '\n', '\u3000' };

        private static readonly JsonSerializerOptions CacheJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly string[] CoreIndexedItemTypes =
        {
            nameof(Movie), nameof(Series), nameof(BoxSet), nameof(Person),
            nameof(MusicAlbum), nameof(MusicArtist), nameof(Audio), nameof(Video), nameof(MusicVideo)
        };

        private static readonly string[] AllIndexedItemTypes =
        {
            nameof(Movie), nameof(Series), nameof(Season), nameof(Episode),
            nameof(BoxSet), nameof(Person), nameof(MusicAlbum), nameof(MusicArtist),
            nameof(Audio), nameof(Video), nameof(MusicVideo)
        };

        // Common polyphonic Chinese characters in movie/TV/actor titles so initials match all readings
        private static readonly Dictionary<char, char[]> PolyphoneInitials = new Dictionary<char, char[]>
        {
            ['长'] = new[] { 'c', 'z' },
            ['重'] = new[] { 'c', 'z' },
            ['乐'] = new[] { 'l', 'y' },
            ['行'] = new[] { 'x', 'h' },
            ['藏'] = new[] { 'c', 'z' },
            ['传'] = new[] { 'c', 'z' },
            ['都'] = new[] { 'd', 'z' },
            ['还'] = new[] { 'h', 'x' },
            ['觉'] = new[] { 'j', 'g' },
            ['调'] = new[] { 'd', 't' },
            ['阿'] = new[] { 'a', 'e' },
            ['单'] = new[] { 'd', 's' },
            ['曾'] = new[] { 'z', 'c' },
            ['解'] = new[] { 'j', 'x' },
            ['查'] = new[] { 'c', 'z' },
            ['仇'] = new[] { 'c', 'q' },
            ['区'] = new[] { 'q', 'o' },
            ['繁'] = new[] { 'f', 'p' },
            ['秘'] = new[] { 'm', 'b' },
            ['朝'] = new[] { 'c', 'z' },
            ['校'] = new[] { 'x', 'j' },
            ['降'] = new[] { 'j', 'x' },
            ['弹'] = new[] { 'd', 't' },
            ['恶'] = new[] { 'e', 'w' },
            ['奇'] = new[] { 'q', 'j' },
            ['车'] = new[] { 'c', 'j' },
            ['将'] = new[] { 'j', 'q' },
            ['率'] = new[] { 'l', 's' },
            ['角'] = new[] { 'j', 'g' },
            ['说'] = new[] { 's', 'y' },
            ['着'] = new[] { 'z', 'c' },
            ['参'] = new[] { 'c', 's' },
            ['佛'] = new[] { 'f', 'b' },
            ['宿'] = new[] { 's', 'x' },
            ['盛'] = new[] { 's', 'c' },
            ['艾'] = new[] { 'a', 'y' },
            ['茜'] = new[] { 'q', 'x' },
            ['晟'] = new[] { 's', 'c' },
            ['柏'] = new[] { 'b', 'p' },
            ['贾'] = new[] { 'j', 'g' },
            ['尉'] = new[] { 'w', 'y' },
            ['华'] = new[] { 'h', 'h' },
            ['血'] = new[] { 'x', 'x' }
        };

        public static readonly AsyncLocal<bool> IsInternalIndexScan = new AsyncLocal<bool>();

        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;
        private readonly string _cacheFilePath;
        private readonly ConcurrentDictionary<long, SearchIndexEntry> _entries = new ConcurrentDictionary<long, SearchIndexEntry>();
        private readonly object _saveLock = new object();

        private int _isBuilding;
        private int _pendingSave;
        private volatile bool _hasBuiltOnce;
        private volatile bool _loadedFromCache;
        private volatile bool _currentIncludeEpisodesAndSeasons;

        public int IndexedCount => _entries.Count;
        public bool IsReady => _hasBuiltOnce;
        public bool LoadedFromCache => _loadedFromCache;
        public bool CurrentIncludeEpisodesAndSeasons => _currentIncludeEpisodesAndSeasons;

        public ChineseSearchIndex(ILibraryManager libraryManager, ILogger logger = null, string cacheDirectory = null)
        {
            _libraryManager = libraryManager;
            _logger = logger;
            if (!string.IsNullOrWhiteSpace(cacheDirectory))
            {
                _cacheFilePath = Path.Combine(cacheDirectory, "embyassistant_search_index_v2.json");
            }
        }

        private bool ShouldIncludeEpisodesAndSeasons()
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.SearchOptions;
            if (opts == null) return false;
            if (opts.IndexEpisodesAndSeasons) return true;
            if (!string.IsNullOrWhiteSpace(opts.SearchScope))
            {
                var scope = opts.SearchScope.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim());
                if (scope.Any(s => string.Equals(s, nameof(Episode), StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(s, nameof(Season), StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        public bool TryLoadFromCache(bool? expectedIncludeEpisodes = null)
        {
            if (string.IsNullOrWhiteSpace(_cacheFilePath) || !File.Exists(_cacheFilePath))
                return false;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var json = File.ReadAllText(_cacheFilePath, Encoding.UTF8);
                var snapshot = JsonSerializer.Deserialize<SearchIndexCacheSnapshot>(json, CacheJsonOptions);
                if (snapshot == null || snapshot.SchemaVersion != 2 || snapshot.Entries == null || snapshot.Entries.Count == 0)
                    return false;

                bool wantEpisodes = expectedIncludeEpisodes ?? ShouldIncludeEpisodesAndSeasons();
                if (snapshot.IncludeEpisodesAndSeasons != wantEpisodes)
                    return false;

                _entries.Clear();
                foreach (var entry in snapshot.Entries)
                {
                    if (entry != null && entry.InternalId > 0)
                    {
                        _entries[entry.InternalId] = entry;
                    }
                }

                _currentIncludeEpisodesAndSeasons = snapshot.IncludeEpisodesAndSeasons;
                _hasBuiltOnce = true;
                _loadedFromCache = true;
                sw.Stop();
                _logger?.Info("ChineseSearchIndex - Fast-loaded {0} cached items in {1} ms (Episodes={2})",
                    _entries.Count, sw.ElapsedMilliseconds, _currentIncludeEpisodesAndSeasons);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.Debug("ChineseSearchIndex - Cache load skipped: {0}", ex.Message);
                return false;
            }
        }

        public void SaveCacheSync()
        {
            if (string.IsNullOrWhiteSpace(_cacheFilePath) || (!_hasBuiltOnce && _entries.IsEmpty)) return;

            lock (_saveLock)
            {
                try
                {
                    var dir = Path.GetDirectoryName(_cacheFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    var snapshot = new SearchIndexCacheSnapshot
                    {
                        SchemaVersion = 2,
                        IncludeEpisodesAndSeasons = _currentIncludeEpisodesAndSeasons,
                        SavedUtc = DateTimeOffset.UtcNow,
                        Entries = _entries.Values.ToList()
                    };

                    var tmpPath = _cacheFilePath + ".tmp";
                    var json = JsonSerializer.Serialize(snapshot, CacheJsonOptions);
                    File.WriteAllText(tmpPath, json, Encoding.UTF8);

                    if (File.Exists(_cacheFilePath)) File.Delete(_cacheFilePath);
                    File.Move(tmpPath, _cacheFilePath);
                }
                catch (Exception ex)
                {
                    _logger?.Debug("ChineseSearchIndex - Cache save skipped: {0}", ex.Message);
                }
            }
        }

        private void ScheduleDebouncedCacheSave()
        {
            if (string.IsNullOrWhiteSpace(_cacheFilePath) || !_hasBuiltOnce) return;
            if (Interlocked.CompareExchange(ref _pendingSave, 1, 0) != 0) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(5000).ConfigureAwait(false);
                    SaveCacheSync();
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _pendingSave, 0);
                }
            });
        }

        public void InitializeFastAndRefreshInBackground()
        {
            if (_libraryManager == null) return;

            bool wantEpisodes = ShouldIncludeEpisodesAndSeasons();
            if (TryLoadFromCache(wantEpisodes))
            {
                // Already ready in <1s! Run a low-priority delayed sync to pick up offline changes.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(15000).ConfigureAwait(false);
                    TriggerBackgroundRebuild(force: true);
                });
                return;
            }

            TriggerBackgroundRebuild(force: true);
        }

        public void TriggerBackgroundRebuild(bool force = false)
        {
            if (_libraryManager == null) return;
            if (!force && _hasBuiltOnce && _currentIncludeEpisodesAndSeasons == ShouldIncludeEpisodesAndSeasons())
                return;
            if (Interlocked.CompareExchange(ref _isBuilding, 1, 0) != 0) return;

            Task.Run(() =>
            {
                try
                {
                    RebuildSync();
                }
                catch (Exception ex)
                {
                    _logger?.Warn("ChineseSearchIndex rebuild failed: {0}", ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _isBuilding, 0);
                }
            });
        }

        public void EnsureBuiltSync()
        {
            if (_hasBuiltOnce || _libraryManager == null) return;
            if (TryLoadFromCache()) return;
            if (Interlocked.CompareExchange(ref _isBuilding, 1, 0) != 0) return;
            try
            {
                RebuildSync();
            }
            catch (Exception ex)
            {
                _logger?.Warn("ChineseSearchIndex sync build failed: {0}", ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _isBuilding, 0);
            }
        }

        public void RebuildSync()
        {
            if (_libraryManager == null) return;

            bool includeEpisodes = ShouldIncludeEpisodesAndSeasons();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            IsInternalIndexScan.Value = true;
            try
            {
                var items = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = includeEpisodes ? AllIndexedItemTypes : CoreIndexedItemTypes,
                    Recursive = true
                });

                var fresh = new Dictionary<long, SearchIndexEntry>(items.Length);
                foreach (var item in items)
                {
                    var entry = BuildEntryFromBaseItem(item);
                    if (entry != null) fresh[entry.InternalId] = entry;
                }

                _entries.Clear();
                foreach (var kvp in fresh)
                {
                    _entries[kvp.Key] = kvp.Value;
                }

                _currentIncludeEpisodesAndSeasons = includeEpisodes;
                _hasBuiltOnce = true;
                sw.Stop();
                _logger?.Info("ChineseSearchIndex - Indexed {0} items in {1} ms (Episodes={2})",
                    _entries.Count, sw.ElapsedMilliseconds, includeEpisodes);

                SaveCacheSync();
            }
            finally
            {
                IsInternalIndexScan.Value = false;
            }
        }

        public void IndexItem(BaseItem item)
        {
            if (item == null || item.InternalId <= 0) return;
            if (!_currentIncludeEpisodesAndSeasons && (item is Episode || item is Season)) return;

            var entry = BuildEntryFromBaseItem(item);
            if (entry != null)
            {
                _entries[item.InternalId] = entry;
                ScheduleDebouncedCacheSave();
            }
        }

        private static SearchIndexEntry BuildEntryFromBaseItem(BaseItem item)
        {
            if (item == null || item.InternalId <= 0) return null;
            if (string.IsNullOrWhiteSpace(item.Name) && string.IsNullOrWhiteSpace(item.OriginalTitle)) return null;

            string extra = BuildExtraKeywords(item.Genres, item.Tags);
            string year = item.ProductionYear.HasValue && item.ProductionYear.Value > 1800
                ? item.ProductionYear.Value.ToString()
                : null;

            return BuildEntry(item.InternalId, item.GetType().Name, item.Name, item.OriginalTitle, year, extra);
        }

        private static string BuildExtraKeywords(string[] genres, string[] tags)
        {
            if ((genres == null || genres.Length == 0) && (tags == null || tags.Length == 0))
                return null;

            var parts = new List<string>();
            if (genres != null)
            {
                foreach (var g in genres)
                {
                    var c = CleanAndSimplify(g);
                    if (!string.IsNullOrEmpty(c)) parts.Add(c);
                }
            }
            if (tags != null)
            {
                foreach (var t in tags)
                {
                    var c = CleanAndSimplify(t);
                    if (!string.IsNullOrEmpty(c)) parts.Add(c);
                }
            }
            return parts.Count > 0 ? string.Join(" ", parts.Distinct(StringComparer.Ordinal)) : null;
        }

        public void IndexRaw(long id, string itemType, string name, string originalTitle = null, string productionYear = null, string extraKeywords = null)
        {
            var cleanedExtra = string.IsNullOrWhiteSpace(extraKeywords)
                ? null
                : string.Join(" ", extraKeywords.Split(TokenSplitChars, StringSplitOptions.RemoveEmptyEntries)
                    .Select(CleanAndSimplify).Where(s => !string.IsNullOrEmpty(s)));

            var entry = BuildEntry(id, itemType, name, originalTitle, productionYear, cleanedExtra);
            if (entry != null) _entries[id] = entry;
        }

        public void RemoveItem(long internalId)
        {
            if (_entries.TryRemove(internalId, out _))
            {
                ScheduleDebouncedCacheSave();
            }
        }

        public static SearchIndexEntry BuildEntry(long id, string itemType, string name, string originalTitle,
            string productionYear = null, string extraKeywords = null)
        {
            var cleanedName = CleanAndSimplify(name);
            var cleanedOrig = CleanAndSimplify(originalTitle);

            if (string.IsNullOrEmpty(cleanedName) && string.IsNullOrEmpty(cleanedOrig))
                return null;

            var digitNorm = NormalizeChineseNumerals(cleanedName);
            if (string.Equals(digitNorm, cleanedName, StringComparison.Ordinal))
                digitNorm = null;

            var (fullPinyin, initialVariants, syllables) = BuildPinyinTokens(cleanedName);
            var fuzzyPinyin = string.IsNullOrEmpty(fullPinyin) ? string.Empty : CanonicalizeFuzzyText(fullPinyin);

            return new SearchIndexEntry
            {
                InternalId = id,
                ItemType = itemType ?? string.Empty,
                SimplifiedCleaned = cleanedName,
                DigitNormalized = digitNorm,
                FullPinyin = fullPinyin,
                FuzzyPinyin = fuzzyPinyin,
                PinyinInitialVariants = initialVariants,
                CharSyllables = syllables,
                OriginalTitleCleaned = cleanedOrig,
                ProductionYear = string.IsNullOrWhiteSpace(productionYear) ? null : productionYear.Trim(),
                ExtraKeywords = extraKeywords
            };
        }

        public static string CleanAndSimplify(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var cleaned = CleanSymbolRegex.Replace(text, string.Empty);
            if (LanguageUtility.IsChinese(cleaned))
            {
                cleaned = LanguageUtility.ConvertTraditionalToSimplified(cleaned);
            }
            return cleaned.ToLowerInvariant();
        }

        /// <summary>
        /// Converts Chinese numerals inside a title/query to Arabic digits so "蜘蛛侠3" ↔ "蜘蛛侠三"
        /// and "碟中谍5" ↔ "碟中谍五" match bidirectionally.
        /// </summary>
        public static string NormalizeChineseNumerals(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return ChineseNumeralSeqRegex.Replace(text, m =>
            {
                int val = ParseChineseNumber(m.Value);
                return val >= 0 ? val.ToString() : m.Value;
            });
        }

        private static int ParseChineseNumber(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            if (s.Length == 1)
            {
                int single = ChineseDigitValue(s[0]);
                return single;
            }

            // Handle 10..99 (十, 十一, 二十, 二十三, etc.)
            int total = 0;
            int current = 0;
            bool sawTen = false;
            foreach (var ch in s)
            {
                if (ch == '十' || ch == '拾')
                {
                    sawTen = true;
                    total += (current == 0 ? 1 : current) * 10;
                    current = 0;
                }
                else
                {
                    int d = ChineseDigitValue(ch);
                    if (d < 0) return -1;
                    if (!sawTen && current > 0)
                    {
                        // Sequential digits like 一九九五 -> 1995
                        current = current * 10 + d;
                    }
                    else
                    {
                        current = d;
                    }
                }
            }
            return total + current;
        }

        private static int ChineseDigitValue(char ch) => ch switch
        {
            '零' or '〇' => 0,
            '一' or '壹' => 1,
            '二' or '两' or '贰' => 2,
            '三' or '叁' => 3,
            '四' or '肆' => 4,
            '五' or '伍' => 5,
            '六' or '陆' => 6,
            '七' or '柒' => 7,
            '八' or '捌' => 8,
            '九' or '玖' => 9,
            '十' or '拾' => 10,
            _ => -1
        };

        /// <summary>
        /// Canonicalizes Mandarin fuzzy Pinyin pairs symmetrically:
        /// zh/z -> z, ch/c -> c, sh/s -> s, l/n -> n, ing/in -> in, eng/en -> en, ang/an -> an.
        /// Preserves syllable boundaries (e.g. "sanguo" stays "sanguo").
        /// </summary>
        public static string CanonicalizeFuzzyText(string asciiLower)
        {
            if (string.IsNullOrEmpty(asciiLower)) return string.Empty;
            var s = asciiLower
                .Replace("zh", "z")
                .Replace("ch", "c")
                .Replace("sh", "s")
                .Replace('l', 'n');
            s = FuzzyNasalRegex.Replace(s, "$1n");
            return s;
        }

        private static (string FullPinyin, string[] InitialVariants, string[] CharSyllables) BuildPinyinTokens(string simplifiedLower)
        {
            if (string.IsNullOrEmpty(simplifiedLower))
                return (string.Empty, Array.Empty<string>(), Array.Empty<string>());

            var fullSb = new StringBuilder(simplifiedLower.Length * 3);
            var variants = new List<StringBuilder> { new StringBuilder(simplifiedLower.Length) };
            var syllables = new string[simplifiedLower.Length];
            const int maxVariants = 16;

            for (int idx = 0; idx < simplifiedLower.Length; idx++)
            {
                var ch = simplifiedLower[idx];
                if (PinyinHelper.IsChinese(ch))
                {
                    var py = PinyinHelper.GetPinyin(ch)?.ToLowerInvariant();
                    if (!string.IsNullOrEmpty(py))
                    {
                        syllables[idx] = py;
                        fullSb.Append(py);
                        char primaryInit = py[0];

                        if (PolyphoneInitials.TryGetValue(ch, out var altInits) && variants.Count < maxVariants)
                        {
                            var distinctInits = new HashSet<char>(altInits) { primaryInit };
                            var nextVariants = new List<StringBuilder>();
                            foreach (var sb in variants)
                            {
                                bool first = true;
                                var prefix = sb.ToString();
                                foreach (var init in distinctInits)
                                {
                                    if (first)
                                    {
                                        sb.Append(init);
                                        nextVariants.Add(sb);
                                        first = false;
                                    }
                                    else if (nextVariants.Count < maxVariants)
                                    {
                                        var clone = new StringBuilder(prefix, prefix.Length + 8);
                                        clone.Append(init);
                                        nextVariants.Add(clone);
                                    }
                                }
                            }
                            variants = nextVariants;
                        }
                        else
                        {
                            foreach (var sb in variants) sb.Append(primaryInit);
                        }
                    }
                    else
                    {
                        syllables[idx] = ch.ToString();
                    }
                }
                else if (char.IsLetterOrDigit(ch))
                {
                    syllables[idx] = ch.ToString();
                    fullSb.Append(ch);
                    foreach (var sb in variants) sb.Append(ch);
                }
                else
                {
                    syllables[idx] = string.Empty;
                }
            }

            var initialList = variants.Select(v => v.ToString()).Where(s => s.Length > 0).Distinct().ToArray();
            return (fullSb.ToString(), initialList, syllables);
        }

        /// <summary>
        /// Searches the index and returns matched item InternalIds sorted by descending relevance.
        /// Supports multi-word space-separated AND search, hybrid CJK+Pinyin, Chinese↔Arabic numerals, and fuzzy Pinyin.
        /// </summary>
        public long[] Search(string rawTerm, string[] includeItemTypes = null, string[] excludeItemTypes = null,
            bool excludeOriginalTitle = false, int maxResults = 500, bool? enableFuzzyPinyin = null)
        {
            if (string.IsNullOrWhiteSpace(rawTerm)) return Array.Empty<long>();

            if (!_hasBuiltOnce && _libraryManager != null)
            {
                EnsureBuiltSync();
            }

            bool useFuzzy = enableFuzzyPinyin ?? (Plugin.Instance?.GetPluginOptions()?.SearchOptions?.EnableFuzzyPinyin ?? true);

            var rawTokens = rawTerm.Trim().Split(TokenSplitChars, StringSplitOptions.RemoveEmptyEntries);
            var cleanedTokens = rawTokens.Select(CleanAndSimplify).Where(t => !string.IsNullOrEmpty(t)).ToArray();
            if (cleanedTokens.Length == 0) return Array.Empty<long>();

            var joinedQuery = CleanAndSimplify(rawTerm);
            var joinedMeta = PrepareQueryToken(joinedQuery, useFuzzy);
            var tokenMetas = cleanedTokens.Length > 1
                ? cleanedTokens.Select(t => PrepareQueryToken(t, useFuzzy)).ToArray()
                : null;

            HashSet<string> includeSet = includeItemTypes != null && includeItemTypes.Length > 0
                ? new HashSet<string>(includeItemTypes, StringComparer.OrdinalIgnoreCase)
                : null;
            HashSet<string> excludeSet = excludeItemTypes != null && excludeItemTypes.Length > 0
                ? new HashSet<string>(excludeItemTypes, StringComparer.OrdinalIgnoreCase)
                : null;

            var scored = new List<(long Id, int Score, int TitleLen)>();

            foreach (var entry in _entries.Values)
            {
                if (includeSet != null && !includeSet.Contains(entry.ItemType)) continue;
                if (excludeSet != null && excludeSet.Contains(entry.ItemType)) continue;

                int score = ScoreToken(entry, joinedMeta, excludeOriginalTitle, useFuzzy, allowYearAndExtra: tokenMetas == null);

                if (tokenMetas != null)
                {
                    int multiScore = ScoreMultiTokenAnd(entry, tokenMetas, excludeOriginalTitle, useFuzzy);
                    if (multiScore > score) score = multiScore;
                }

                if (score > 0)
                {
                    scored.Add((entry.InternalId, score, entry.SimplifiedCleaned?.Length ?? 999));
                }
            }

            if (scored.Count == 0) return Array.Empty<long>();

            return scored
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.TitleLen)
                .Take(maxResults)
                .Select(x => x.Id)
                .ToArray();
        }

        private readonly struct QueryTokenMeta
        {
            public readonly string Cleaned;
            public readonly string DigitNorm;
            public readonly string FuzzyAscii;
            public readonly bool IsPureAscii;
            public readonly bool IsSingleAscii;
            public readonly bool HasChinese;
            public readonly bool IsHybrid;

            public QueryTokenMeta(string cleaned, bool useFuzzy)
            {
                Cleaned = cleaned;
                DigitNorm = NormalizeChineseNumerals(cleaned);
                IsPureAscii = PureAsciiLettersRegex.IsMatch(cleaned);
                IsSingleAscii = IsPureAscii && cleaned.Length == 1;
                HasChinese = LanguageUtility.IsChinese(cleaned);
                IsHybrid = HasChinese && cleaned.Any(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'));
                FuzzyAscii = (useFuzzy && IsPureAscii) ? CanonicalizeFuzzyText(cleaned) : string.Empty;
            }
        }

        private static QueryTokenMeta PrepareQueryToken(string cleaned, bool useFuzzy) => new QueryTokenMeta(cleaned, useFuzzy);

        private static int ScoreMultiTokenAnd(SearchIndexEntry entry, QueryTokenMeta[] tokens, bool excludeOriginalTitle, bool useFuzzy)
        {
            int sum = 0;
            foreach (var tok in tokens)
            {
                int s = ScoreToken(entry, tok, excludeOriginalTitle, useFuzzy, allowYearAndExtra: true);
                if (s <= 0) return 0; // AND semantics: every token must match
                sum += s;
            }
            return sum / tokens.Length;
        }

        private static int ScoreToken(SearchIndexEntry entry, QueryTokenMeta qm, bool excludeOriginalTitle, bool useFuzzy, bool allowYearAndExtra)
        {
            var q = qm.Cleaned;
            int best = 0;

            // 1. Direct simplified Chinese / cleaned title match
            if (!string.IsNullOrEmpty(entry.SimplifiedCleaned))
            {
                if (entry.SimplifiedCleaned == q) return 100;
                if (entry.SimplifiedCleaned.StartsWith(q, StringComparison.Ordinal))
                    best = Math.Max(best, 94);
                else if (!qm.IsSingleAscii && entry.SimplifiedCleaned.Contains(q, StringComparison.Ordinal))
                    best = Math.Max(best, 82);
            }

            // 2. Chinese <-> Arabic numeral normalized match (e.g. 蜘蛛侠3 <-> 蜘蛛侠三)
            var entryDigit = entry.DigitNormalized ?? entry.SimplifiedCleaned;
            if (!string.IsNullOrEmpty(entryDigit) && !string.IsNullOrEmpty(qm.DigitNorm) &&
                (!string.Equals(entryDigit, entry.SimplifiedCleaned, StringComparison.Ordinal) ||
                 !string.Equals(qm.DigitNorm, q, StringComparison.Ordinal)))
            {
                if (entryDigit == qm.DigitNorm) return 99;
                if (entryDigit.StartsWith(qm.DigitNorm, StringComparison.Ordinal))
                    best = Math.Max(best, 92);
                else if (qm.DigitNorm.Length >= 2 && entryDigit.Contains(qm.DigitNorm, StringComparison.Ordinal))
                    best = Math.Max(best, 80);
            }

            // 3. Pinyin initials, full Pinyin & Mandarin fuzzy Pinyin match (ASCII queries)
            if (qm.IsPureAscii)
            {
                if (entry.PinyinInitialVariants != null)
                {
                    foreach (var init in entry.PinyinInitialVariants)
                    {
                        if (init == q)
                        {
                            best = Math.Max(best, 96);
                            break;
                        }
                        if (init.StartsWith(q, StringComparison.Ordinal))
                        {
                            best = Math.Max(best, 89);
                        }
                        else if (!qm.IsSingleAscii && q.Length >= 2 && init.Contains(q, StringComparison.Ordinal))
                        {
                            best = Math.Max(best, 72);
                        }
                    }
                }

                if (!string.IsNullOrEmpty(entry.FullPinyin))
                {
                    if (entry.FullPinyin == q)
                        best = Math.Max(best, 95);
                    else if (entry.FullPinyin.StartsWith(q, StringComparison.Ordinal))
                        best = Math.Max(best, 86);
                    else if (!qm.IsSingleAscii && q.Length >= 3 && entry.FullPinyin.Contains(q, StringComparison.Ordinal))
                        best = Math.Max(best, 68);
                }

                // Fuzzy Pinyin fallback (zh/z, ch/c, sh/s, l/n, in/ing, en/eng, an/ang)
                if (useFuzzy && best < 80 && q.Length >= 2 && !string.IsNullOrEmpty(qm.FuzzyAscii))
                {
                    var entryFuzzy = !string.IsNullOrEmpty(entry.FuzzyPinyin)
                        ? entry.FuzzyPinyin
                        : CanonicalizeFuzzyText(entry.FullPinyin);

                    if (!string.IsNullOrEmpty(entryFuzzy))
                    {
                        if (entryFuzzy == qm.FuzzyAscii)
                            best = Math.Max(best, 78);
                        else if (entryFuzzy.StartsWith(qm.FuzzyAscii, StringComparison.Ordinal))
                            best = Math.Max(best, 71);
                        else if (qm.FuzzyAscii.Length >= 3 && entryFuzzy.Contains(qm.FuzzyAscii, StringComparison.Ordinal))
                            best = Math.Max(best, 60);
                    }

                    // Fuzzy initials (l <-> n)
                    if (best < 70 && entry.PinyinInitialVariants != null && (q.IndexOf('l') >= 0 || q.IndexOf('n') >= 0))
                    {
                        var fqInit = q.Replace('l', 'n');
                        foreach (var init in entry.PinyinInitialVariants)
                        {
                            var fi = init.Replace('l', 'n');
                            if (fi == fqInit) best = Math.Max(best, 76);
                            else if (fi.StartsWith(fqInit, StringComparison.Ordinal)) best = Math.Max(best, 69);
                        }
                    }
                }
            }

            // 4. Hybrid CJK + Pinyin sequence match (e.g. 哈利bt, 蜘蛛xia, zhizhu侠, hl波特, zizhu侠)
            if (best < 88 && entry.CharSyllables != null && entry.CharSyllables.Length > 0 &&
                (qm.IsHybrid || (qm.IsPureAscii && q.Length >= 2 && best < 75)))
            {
                int hybridScore = MatchHybridSequence(entry.SimplifiedCleaned, entry.CharSyllables, q, useFuzzy);
                if (hybridScore > best) best = hybridScore;
            }

            // 5. Original title match (unless excluded)
            // For short 1-2 char ASCII queries (e.g. "ai"), avoid noisy mid-word substring hits like "captAIn" or "trAIn"
            if (!excludeOriginalTitle && !string.IsNullOrEmpty(entry.OriginalTitleCleaned))
            {
                if (entry.OriginalTitleCleaned == q)
                    best = Math.Max(best, 90);
                else if (entry.OriginalTitleCleaned.StartsWith(q, StringComparison.Ordinal))
                    best = Math.Max(best, 77);
                else if ((qm.HasChinese || q.Length >= 3) && entry.OriginalTitleCleaned.Contains(q, StringComparison.Ordinal))
                    best = Math.Max(best, 60);
            }

            // 6. Year & Genre/Tag match (exact token match only — NEVER match short ASCII substrings inside English TMDB tags like "samurAI", "rAIn", "trAItor", "stAIrcase")
            if (allowYearAndExtra && best < 75)
            {
                if (!string.IsNullOrEmpty(entry.ProductionYear) && entry.ProductionYear == q)
                    best = Math.Max(best, 85);

                if (!string.IsNullOrEmpty(entry.ExtraKeywords) && (qm.HasChinese || q.Length >= 3 || !qm.IsPureAscii))
                {
                    if (HasExactExtraKeywordToken(entry.ExtraKeywords, q, qm.HasChinese))
                        best = Math.Max(best, 74);
                }
            }

            return best;
        }

        private static bool HasExactExtraKeywordToken(string extraKeywords, string q, bool allowChinesePrefix)
        {
            if (string.IsNullOrEmpty(extraKeywords) || string.IsNullOrEmpty(q)) return false;
            var parts = extraKeywords.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var tok = parts[i];
                if (string.Equals(tok, q, StringComparison.Ordinal)) return true;
                if (allowChinesePrefix && q.Length >= 2 && tok.StartsWith(q, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// Matches mixed CJK + full-pinyin + pinyin-initials queries against a title's per-character syllables.
        /// Examples: "哈利bt" -> "哈利波特", "蜘蛛xia" -> "蜘蛛侠", "zhizhu侠" -> "蜘蛛侠", "hl波特" -> "哈利波特".
        /// </summary>
        private static int MatchHybridSequence(string titleChars, string[] syllables, string query, bool useFuzzy)
        {
            if (string.IsNullOrEmpty(titleChars) || syllables == null || syllables.Length != titleChars.Length)
                return 0;

            int len = titleChars.Length;
            for (int start = 0; start < len; start++)
            {
                int budget = 64;
                if (MatchHybridAt(titleChars, syllables, start, query, 0, useFuzzy, ref budget))
                {
                    return start == 0 ? 87 : 74;
                }
            }

            return 0;
        }

        private static bool MatchHybridAt(string titleChars, string[] syllables, int ci, string query, int qi, bool useFuzzy, ref int budget)
        {
            if (qi >= query.Length) return true;
            if (ci >= titleChars.Length || --budget <= 0) return false;

            char qch = query[qi];
            char tch = titleChars[ci];

            // A) Direct character match (Chinese or ASCII)
            if (qch == tch)
            {
                if (MatchHybridAt(titleChars, syllables, ci + 1, query, qi + 1, useFuzzy, ref budget))
                    return true;
            }

            var syl = syllables[ci];
            if (string.IsNullOrEmpty(syl)) return false;

            // B) Full syllable match (exact)
            if (query.Length - qi >= syl.Length &&
                string.Compare(query, qi, syl, 0, syl.Length, StringComparison.Ordinal) == 0)
            {
                if (MatchHybridAt(titleChars, syllables, ci + 1, query, qi + syl.Length, useFuzzy, ref budget))
                    return true;
            }

            // C) Full syllable match (fuzzy, e.g. "zi" matches "zhi", "chen" matches "cheng", "nao" matches "lao")
            if (useFuzzy && syl.Length >= 2)
            {
                var fsyl = CanonicalizeFuzzyText(syl);
                int rem = query.Length - qi;
                int maxTry = Math.Min(rem, syl.Length + 1);
                for (int take = Math.Max(1, fsyl.Length); take <= maxTry; take++)
                {
                    // Only try ASCII spans
                    if (query[qi + take - 1] > 127) break;
                    var slice = query.Substring(qi, take);
                    if (CanonicalizeFuzzyText(slice) == fsyl)
                    {
                        if (MatchHybridAt(titleChars, syllables, ci + 1, query, qi + take, useFuzzy, ref budget))
                            return true;
                    }
                }
            }

            // D) Pinyin initial match (single ASCII letter matches syllable initial, polyphone initial, or fuzzy l/n)
            if (qch >= 'a' && qch <= 'z')
            {
                bool initHit = (syl[0] == qch) ||
                               (useFuzzy && ((syl[0] == 'l' && qch == 'n') || (syl[0] == 'n' && qch == 'l')));

                if (!initHit && PolyphoneInitials.TryGetValue(tch, out var alts))
                {
                    for (int k = 0; k < alts.Length; k++)
                    {
                        if (alts[k] == qch) { initHit = true; break; }
                    }
                }

                if (initHit)
                {
                    if (MatchHybridAt(titleChars, syllables, ci + 1, query, qi + 1, useFuzzy, ref budget))
                        return true;
                }

                // E) Trailing partial syllable prefix (e.g. "蜘蛛xi" -> "蜘蛛侠")
                int remLen = query.Length - qi;
                if (remLen > 1 && remLen < syl.Length && PureAsciiSpan(query, qi, remLen))
                {
                    if (syl.StartsWith(query.Substring(qi, remLen), StringComparison.Ordinal))
                        return true;
                    if (useFuzzy)
                    {
                        var fsyl = CanonicalizeFuzzyText(syl);
                        var fsub = CanonicalizeFuzzyText(query.Substring(qi, remLen));
                        if (!string.IsNullOrEmpty(fsub) && fsyl.StartsWith(fsub, StringComparison.Ordinal))
                            return true;
                    }
                }
            }

            return false;
        }

        private static bool PureAsciiSpan(string s, int start, int len)
        {
            for (int i = start; i < start + len; i++)
            {
                char c = s[i];
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return false;
            }
            return true;
        }
    }
}
