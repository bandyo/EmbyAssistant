using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
        public string FullPinyin { get; set; }
        public string[] PinyinInitialVariants { get; set; }
        public string OriginalTitleCleaned { get; set; }
    }

    /// <summary>
    /// High-speed, zero-native-dependency in-memory Chinese &amp; Pinyin search index.
    /// Supports Pinyin initials (with common polyphones), full Pinyin, special symbol stripping (hlbt -> 哈利·波特),
    /// and mixed Simplified/Traditional Chinese matching across all platforms and Emby 4.8/4.9/4.10+.
    /// </summary>
    public class ChineseSearchIndex
    {
        private static readonly Regex CleanSymbolRegex =
            new Regex(@"[\s·•・∙⋅‧\.\-_:/\\\|""'‘’“”《》〈〉「」『』【】\[\]\(\)（）,，。！!？?~～@#\$%\^&\*\+=;；:：]+",
                RegexOptions.Compiled);

        private static readonly Regex PureAsciiLettersRegex =
            new Regex(@"^[a-zA-Z0-9]+$", RegexOptions.Compiled);

        private static readonly string[] IndexedItemTypes =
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
            ['数'] = new[] { 's', 's' },
            ['露'] = new[] { 'l', 'l' },
            ['恶'] = new[] { 'e', 'w' },
            ['奇'] = new[] { 'q', 'j' },
            ['车'] = new[] { 'c', 'j' },
            ['将'] = new[] { 'j', 'q' },
            ['率'] = new[] { 'l', 's' },
            ['角'] = new[] { 'j', 'g' },
            ['说'] = new[] { 's', 'y' },
            ['着'] = new[] { 'z', 'c' },
            ['没'] = new[] { 'm', 'm' },
            ['差'] = new[] { 'c', 'c' },
            ['参'] = new[] { 'c', 's' },
            ['佛'] = new[] { 'f', 'b' },
            ['宿'] = new[] { 's', 'x' },
            ['盛'] = new[] { 's', 'c' },
            ['薄'] = new[] { 'b', 'b' },
            ['艾'] = new[] { 'a', 'y' }
        };

        public static readonly AsyncLocal<bool> IsInternalIndexScan = new AsyncLocal<bool>();

        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<long, SearchIndexEntry> _entries = new ConcurrentDictionary<long, SearchIndexEntry>();
        private int _isBuilding;
        private volatile bool _hasBuiltOnce;

        public int IndexedCount => _entries.Count;
        public bool IsReady => _hasBuiltOnce;

        public ChineseSearchIndex(ILibraryManager libraryManager, ILogger logger = null)
        {
            _libraryManager = libraryManager;
            _logger = logger;
        }

        public void TriggerBackgroundRebuild()
        {
            if (_libraryManager == null) return;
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

            var sw = System.Diagnostics.Stopwatch.StartNew();
            IsInternalIndexScan.Value = true;
            try
            {
                var items = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = IndexedItemTypes,
                    Recursive = true
                });

                _entries.Clear();
                foreach (var item in items)
                {
                    IndexItem(item);
                }

                _hasBuiltOnce = true;
                sw.Stop();
                _logger?.Info("ChineseSearchIndex - Indexed {0} items in {1} ms", _entries.Count, sw.ElapsedMilliseconds);
            }
            finally
            {
                IsInternalIndexScan.Value = false;
            }
        }

        public void IndexItem(BaseItem item)
        {
            if (item == null || item.InternalId <= 0) return;
            if (string.IsNullOrWhiteSpace(item.Name) && string.IsNullOrWhiteSpace(item.OriginalTitle)) return;

            var entry = BuildEntry(item.InternalId, item.GetType().Name, item.Name, item.OriginalTitle);
            if (entry != null)
            {
                _entries[item.InternalId] = entry;
            }
        }

        public void IndexRaw(long id, string itemType, string name, string originalTitle = null)
        {
            var entry = BuildEntry(id, itemType, name, originalTitle);
            if (entry != null) _entries[id] = entry;
        }

        public void RemoveItem(long internalId)
        {
            _entries.TryRemove(internalId, out _);
        }

        public static SearchIndexEntry BuildEntry(long id, string itemType, string name, string originalTitle)
        {
            var cleanedName = CleanAndSimplify(name);
            var cleanedOrig = CleanAndSimplify(originalTitle);

            if (string.IsNullOrEmpty(cleanedName) && string.IsNullOrEmpty(cleanedOrig))
                return null;

            var (fullPinyin, initialVariants) = BuildPinyinTokens(cleanedName);

            return new SearchIndexEntry
            {
                InternalId = id,
                ItemType = itemType ?? string.Empty,
                SimplifiedCleaned = cleanedName,
                FullPinyin = fullPinyin,
                PinyinInitialVariants = initialVariants,
                OriginalTitleCleaned = cleanedOrig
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

        private static (string FullPinyin, string[] InitialVariants) BuildPinyinTokens(string simplifiedLower)
        {
            if (string.IsNullOrEmpty(simplifiedLower))
                return (string.Empty, Array.Empty<string>());

            var fullSb = new StringBuilder(simplifiedLower.Length * 3);
            var variants = new List<StringBuilder> { new StringBuilder(simplifiedLower.Length) };
            const int maxVariants = 16;

            foreach (var ch in simplifiedLower)
            {
                if (PinyinHelper.IsChinese(ch))
                {
                    var py = PinyinHelper.GetPinyin(ch)?.ToLowerInvariant();
                    if (!string.IsNullOrEmpty(py))
                    {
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
                }
                else if (char.IsLetterOrDigit(ch))
                {
                    fullSb.Append(ch);
                    foreach (var sb in variants) sb.Append(ch);
                }
            }

            var initialList = variants.Select(v => v.ToString()).Where(s => s.Length > 0).Distinct().ToArray();
            return (fullSb.ToString(), initialList);
        }

        /// <summary>
        /// Searches the index and returns matched item InternalIds sorted by relevance.
        /// </summary>
        public long[] Search(string rawTerm, string[] includeItemTypes = null, string[] excludeItemTypes = null,
            bool excludeOriginalTitle = false, int maxResults = 500)
        {
            if (string.IsNullOrWhiteSpace(rawTerm)) return Array.Empty<long>();

            if (!_hasBuiltOnce && _libraryManager != null)
            {
                EnsureBuiltSync();
            }

            var cleanedQuery = CleanAndSimplify(rawTerm);
            if (string.IsNullOrEmpty(cleanedQuery)) return Array.Empty<long>();

            bool isAsciiQuery = PureAsciiLettersRegex.IsMatch(cleanedQuery);
            bool isSingleCharAscii = isAsciiQuery && cleanedQuery.Length == 1;

            HashSet<string> includeSet = includeItemTypes != null && includeItemTypes.Length > 0
                ? new HashSet<string>(includeItemTypes, StringComparer.OrdinalIgnoreCase)
                : null;
            HashSet<string> excludeSet = excludeItemTypes != null && excludeItemTypes.Length > 0
                ? new HashSet<string>(excludeItemTypes, StringComparer.OrdinalIgnoreCase)
                : null;

            var scored = new List<(long Id, int Score)>();

            foreach (var entry in _entries.Values)
            {
                if (includeSet != null && !includeSet.Contains(entry.ItemType)) continue;
                if (excludeSet != null && excludeSet.Contains(entry.ItemType)) continue;

                int score = ScoreEntry(entry, cleanedQuery, isAsciiQuery, isSingleCharAscii, excludeOriginalTitle);
                if (score > 0)
                {
                    scored.Add((entry.InternalId, score));
                }
            }

            if (scored.Count == 0) return Array.Empty<long>();

            return scored
                .OrderByDescending(x => x.Score)
                .Take(maxResults)
                .Select(x => x.Id)
                .ToArray();
        }

        private static int ScoreEntry(SearchIndexEntry entry, string q, bool isAsciiQuery, bool isSingleCharAscii, bool excludeOriginalTitle)
        {
            int best = 0;

            // 1. Direct simplified Chinese / cleaned title match (handles mixed CHT/CHS and special symbols)
            if (!string.IsNullOrEmpty(entry.SimplifiedCleaned))
            {
                if (entry.SimplifiedCleaned == q) return 100;
                if (entry.SimplifiedCleaned.StartsWith(q, StringComparison.Ordinal))
                    best = Math.Max(best, 92);
                else if (!isSingleCharAscii && entry.SimplifiedCleaned.Contains(q, StringComparison.Ordinal))
                    best = Math.Max(best, 80);
            }

            // 2. Pinyin initials & full Pinyin match (only meaningful for ASCII letter/digit queries)
            if (isAsciiQuery)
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
                            best = Math.Max(best, 88);
                        }
                        else if (!isSingleCharAscii && q.Length >= 2 && init.Contains(q, StringComparison.Ordinal))
                        {
                            best = Math.Max(best, 68);
                        }
                    }
                }

                if (!string.IsNullOrEmpty(entry.FullPinyin))
                {
                    if (entry.FullPinyin == q)
                        best = Math.Max(best, 94);
                    else if (entry.FullPinyin.StartsWith(q, StringComparison.Ordinal))
                        best = Math.Max(best, 84);
                    else if (!isSingleCharAscii && q.Length >= 3 && entry.FullPinyin.Contains(q, StringComparison.Ordinal))
                        best = Math.Max(best, 64);
                }
            }

            // 3. Original title match (unless excluded)
            if (!excludeOriginalTitle && !string.IsNullOrEmpty(entry.OriginalTitleCleaned))
            {
                if (entry.OriginalTitleCleaned == q)
                    best = Math.Max(best, 90);
                else if (entry.OriginalTitleCleaned.StartsWith(q, StringComparison.Ordinal))
                    best = Math.Max(best, 76);
                else if (!isSingleCharAscii && entry.OriginalTitleCleaned.Contains(q, StringComparison.Ordinal))
                    best = Math.Max(best, 58);
            }

            return best;
        }
    }
}
