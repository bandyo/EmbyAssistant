using EmbyAssistant.Common;
using EmbyAssistant.Options;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace EmbyAssistant.Mod
{
    public class SearchIndexStatus
    {
        public string ActiveTokenizer { get; set; } = "pinyin-memory";
        public bool IsSimpleTokenizerLoaded { get; set; }
        public long EstimatedIndexBytes { get; set; }
        public long IndexedRowCount { get; set; }
        public bool IsEmby49ConnectionPool { get; set; }
    }

    /// <summary>
    /// Refactored Chinese Search Enhancement:
    /// - Built-in zero-dependency Pinyin Initials (polyphone-aware), Full Pinyin, Special Symbol &amp; Mixed CHT/CHS Index
    /// - Also supports optional native SQLite `simple` tokenizer with full Emby 4.9/4.10 PooledDatabaseConnectionManager support
    /// - Hooks LibraryManager.GetItemsResult/GetItemList + SqliteItemRepository.GetItems/GetItemList/GetInternalItemIdsList
    /// - Supports SearchTermConversion (e.g. Apple TV voice Traditional -> Simplified)
    /// - Supports External ID lookup (tt/nm/tmdb/tvdb/douban/bgm/bangumi) and blocking search recommendations
    /// </summary>
    public class EnhanceChineseSearchMod : PatchBase
    {
        private static readonly Regex ImdbTitleRegex = new Regex(@"^tt\d{5,}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ImdbPersonRegex = new Regex(@"^nm\d{5,}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex KeyValueIdRegex =
            new Regex(@"^(tmdb|tmdbid|tvdb|tvdbid|douban|doubanid|bgm|bgmid|bangumi)\s*[=:]\s*([a-zA-Z0-9_-]+)$",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private Type _sqliteItemRepoType;
        private Type _baseSqliteRepoType;
        private Type _pooledConnMgrType;
        private Type _libraryManagerType;

        public static string ActiveTokenizer { get; private set; } = "pinyin-memory";
        public static bool IsSimpleExtensionLoaded { get; private set; }
        public static bool IsEmby49PoolDetected { get; private set; }

        public EnhanceChineseSearchMod(Harmony harmony) : base(harmony) { }

        protected override void OnInitialize()
        {
            _sqliteItemRepoType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Data.SqliteItemRepository");
            _baseSqliteRepoType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Data.BaseSqliteRepository");
            _pooledConnMgrType = FindEmbyTypeBySimpleName("PooledDatabaseConnectionManager");
            _libraryManagerType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Library.LibraryManager");

            IsEmby49PoolDetected = Plugin.Instance.ApplicationHost.ApplicationVersion >= new Version("4.9.0.0") ||
                                   _pooledConnMgrType != null;
        }

        private sealed class SearchRankState
        {
            public Dictionary<long, int> RankMap;
            public InternalItemsQuery Query;
            public int? OriginalLimit;
        }

        protected override void OnApply()
        {
            var connPostfix = typeof(EnhanceChineseSearchMod).GetMethod(nameof(ConnectionCreatedPostfix), BindingFlags.Static | BindingFlags.NonPublic);
            var queryPrefix = typeof(EnhanceChineseSearchMod).GetMethod(nameof(QueryPreprocessArgsPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            var queryPostfix = typeof(EnhanceChineseSearchMod).GetMethod(nameof(QueryResultRerankPostfix), BindingFlags.Static | BindingFlags.NonPublic);

            // 1) Optional native SQLite `simple` tokenizer injection on Emby 4.8/4.9/4.10 connection pools
            if (_baseSqliteRepoType != null)
            {
                PatchMethodsByName(_baseSqliteRepoType, "CreateConnection", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, postfix: connPostfix);
                PatchMethodsByName(_baseSqliteRepoType, "GetConnection", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, postfix: connPostfix);
            }
            if (_pooledConnMgrType != null)
            {
                PatchMethodsByName(_pooledConnMgrType, "CreateConnection", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, postfix: connPostfix);
                PatchMethodsByName(_pooledConnMgrType, "OpenConnection", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, postfix: connPostfix);
            }

            bool HasInternalItemsQueryParam(MethodInfo m) =>
                m.GetParameters().Any(p => p.ParameterType == typeof(InternalItemsQuery));

            // 2) Hook ALL real Emby item query methods (GetItems is the primary search entry point in Emby 4.8/4.9/4.10!)
            //    Prefix rewrites Chinese/Pinyin queries; Postfix re-ranks returned results strictly by relevance score!
            int hookedCount = 0;
            if (_sqliteItemRepoType != null)
            {
                hookedCount += PatchMethodsByName(_sqliteItemRepoType, "GetItems", BindingFlags.Instance | BindingFlags.Public, prefix: queryPrefix, postfix: queryPostfix, filter: HasInternalItemsQueryParam);
                hookedCount += PatchMethodsByName(_sqliteItemRepoType, "GetItemList", BindingFlags.Instance | BindingFlags.Public, prefix: queryPrefix, postfix: queryPostfix, filter: HasInternalItemsQueryParam);
                hookedCount += PatchMethodsByName(_sqliteItemRepoType, "GetInternalItemIdsList", BindingFlags.Instance | BindingFlags.Public, prefix: queryPrefix, postfix: queryPostfix, filter: HasInternalItemsQueryParam);
            }

            if (_libraryManagerType != null)
            {
                hookedCount += PatchMethodsByName(_libraryManagerType, "GetItemsResult", BindingFlags.Instance | BindingFlags.Public, prefix: queryPrefix, postfix: queryPostfix, filter: HasInternalItemsQueryParam);
                hookedCount += PatchMethodsByName(_libraryManagerType, "GetItemList", BindingFlags.Instance | BindingFlags.Public, prefix: queryPrefix, postfix: queryPostfix, filter: HasInternalItemsQueryParam);
            }

            // 3) Block search recommendations in Emby.Api (4.9/4.10+) or MediaBrowser.Api (4.8)
            var itemsServiceType = FindEmbyApiType("ItemsService");
            if (itemsServiceType != null)
            {
                PatchMethodsByName(itemsServiceType, "Get", BindingFlags.Instance | BindingFlags.Public,
                    prefix: typeof(EnhanceChineseSearchMod).GetMethod(nameof(BlockSearchSuggestionsPrefix), BindingFlags.Static | BindingFlags.NonPublic),
                    filter: m => m.GetParameters().Length == 1 &&
                                 m.GetParameters()[0].ParameterType.Name.IndexOf("Search", StringComparison.OrdinalIgnoreCase) >= 0);
            }

            // 4) Fast-load cached Pinyin/Chinese search index (<1s) and refresh in background
            if (Plugin.Instance?.GetPluginOptions()?.SearchOptions?.EnhanceChineseSearch == true)
            {
                Plugin.ChineseSearchIndex?.InitializeFastAndRefreshInBackground();
            }

            Logger?.Info("[Mod:EnhanceChineseSearchMod] Hooked {0} search query method(s), Pool={1}, Mode={2}",
                hookedCount, IsEmby49PoolDetected, ActiveTokenizer);
        }

        public static string ResolveSimpleTokenizerPath()
        {
            var custom = Plugin.Instance?.GetPluginOptions()?.SearchOptions?.CustomSimpleTokenizerPath;
            if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom)) return custom;

            var pluginDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
            var candidates = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? new[] { "simple.dll", "libsimple.dll" }
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                    ? new[] { "libsimple.dylib", "libsimple" }
                    : new[] { "libsimple.so", "libsimple" };

            foreach (var c in candidates)
            {
                var p = Path.Combine(pluginDir, c);
                if (File.Exists(p)) return p;
            }

            return null;
        }

        private static void ConnectionCreatedPostfix(object __result)
        {
            if (__result == null) return;
            var opts = Plugin.Instance?.GetPluginOptions()?.SearchOptions;
            if (opts == null || !opts.EnhanceChineseSearch) return;

            try
            {
                var tokenizerPath = ResolveSimpleTokenizerPath();
                if (string.IsNullOrEmpty(tokenizerPath)) return;

                var connType = __result.GetType();
                var enableLoadExt = connType.GetMethod("EnableLoadExtension", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var loadExt = connType.GetMethod("LoadExtension", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (loadExt != null)
                {
                    enableLoadExt?.Invoke(__result, new object[] { true });
                    var pCount = loadExt.GetParameters().Length;
                    if (pCount == 1) loadExt.Invoke(__result, new object[] { tokenizerPath });
                    else if (pCount == 2) loadExt.Invoke(__result, new object[] { tokenizerPath, null });

                    IsSimpleExtensionLoaded = true;
                    ActiveTokenizer = "simple+pinyin-memory";
                }
            }
            catch (Exception ex)
            {
                Plugin.Instance?.Logger?.Debug("ChineseSearch pooled connection hook skipped: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Intercepts any InternalItemsQuery containing SearchTerm across GetItems / GetItemsResult / GetItemList.
        /// Rewrites Pinyin initials, full Pinyin, hybrid CJK+Pinyin, fuzzy Pinyin, multi-word AND queries,
        /// numeral variants, mixed CHT/CHS, and external IDs into native ItemIds / ProviderId filters,
        /// while passing relevance rank metadata to the Postfix for exact relevance re-ranking.
        /// </summary>
        private static void QueryPreprocessArgsPrefix(object[] __args, out SearchRankState __state)
        {
            __state = null;
            if (ChineseSearchIndex.IsInternalIndexScan.Value || __args == null) return;

            try
            {
                InternalItemsQuery query = null;
                for (int i = 0; i < __args.Length; i++)
                {
                    if (__args[i] is InternalItemsQuery q)
                    {
                        query = q;
                        break;
                    }
                }

                if (query == null || string.IsNullOrWhiteSpace(query.SearchTerm)) return;
                var opts = Plugin.Instance?.GetPluginOptions()?.SearchOptions;
                if (opts == null) return;

                var term = query.SearchTerm.Trim();

                // 1) External ID direct search (tt/nm/tmdb/tvdb/douban/bgm/bangumi)
                if (TryParseExternalIdQuery(term, out var providerKey, out var providerValue))
                {
                    query.SearchTerm = null;
                    query.AnyProviderIdEquals = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>(providerKey, providerValue)
                    };
                    return;
                }

                // 2) Search term conversion (e.g. Apple TV voice Traditional -> Simplified)
                if (opts.SearchTermConversion != SearchTermConversionMode.None)
                {
                    term = LanguageUtility.NormalizeSearchTerm(term, opts.SearchTermConversion);
                    query.SearchTerm = term;
                }

                // 3) Apply default SearchScope if client did not specify IncludeItemTypes
                if (opts.EnhanceChineseSearch &&
                    (query.IncludeItemTypes == null || query.IncludeItemTypes.Length == 0) &&
                    !string.IsNullOrWhiteSpace(opts.SearchScope))
                {
                    query.IncludeItemTypes = opts.SearchScope
                        .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(t => t.Trim())
                        .ToArray();
                }

                // 4) In-memory Pinyin / Hybrid / Fuzzy / Multi-Word / Numeral / Mixed CHT-CHS search
                if (opts.EnhanceChineseSearch && Plugin.ChineseSearchIndex != null)
                {
                    var matchedIds = Plugin.ChineseSearchIndex.Search(
                        term,
                        includeItemTypes: query.IncludeItemTypes,
                        excludeItemTypes: query.ExcludeItemTypes,
                        excludeOriginalTitle: opts.ExcludeOriginalTitleFromSearch,
                        maxResults: 300,
                        enableFuzzyPinyin: opts.EnableFuzzyPinyin);

                    if (matchedIds.Length > 0)
                    {
                        if (query.ItemIds != null && query.ItemIds.Length > 0)
                        {
                            var existingSet = new HashSet<long>(query.ItemIds);
                            var intersected = matchedIds.Where(id => existingSet.Contains(id)).ToArray();
                            query.ItemIds = intersected.Length > 0 ? intersected : new[] { -1L };
                        }
                        else
                        {
                            query.ItemIds = matchedIds;
                        }

                        // Build relevance rank map for Postfix re-ranking
                        var rankMap = new Dictionary<long, int>(matchedIds.Length);
                        for (int i = 0; i < matchedIds.Length; i++)
                        {
                            if (!rankMap.ContainsKey(matchedIds[i])) rankMap[matchedIds[i]] = i;
                        }

                        // Expand page-1 Limit temporarily so SQLite's default SortName order doesn't truncate top-ranked hits
                        int? origLimit = null;
                        if (query.Limit.HasValue && query.Limit.Value > 0 &&
                            (query.StartIndex ?? 0) == 0 &&
                            matchedIds.Length > query.Limit.Value)
                        {
                            origLimit = query.Limit.Value;
                            query.Limit = Math.Min(Math.Max(origLimit.Value * 5, 100), 300);
                        }

                        __state = new SearchRankState
                        {
                            RankMap = rankMap,
                            Query = query,
                            OriginalLimit = origLimit
                        };

                        // Clear SearchTerm so SQLite returns matched items with full Emby permissions
                        query.SearchTerm = null;
                        return;
                    }
                }

                // 5) Fallback mixed CHT/CHS query rewrite if native simple tokenizer is active
                if (opts.EnableMixedSimplifiedTraditional && LanguageUtility.IsChinese(term))
                {
                    query.SearchTerm = BuildMixedVariantQueryTerm(term, IsSimpleExtensionLoaded);
                }
            }
            catch
            {
                __state = null;
            }
        }

        private static void QueryResultRerankPostfix(SearchRankState __state, ref object __result)
        {
            if (__state?.RankMap == null || __result == null) return;

            try
            {
                if (__state.OriginalLimit.HasValue && __state.Query != null)
                {
                    __state.Query.Limit = __state.OriginalLimit.Value;
                }

                var rankMap = __state.RankMap;
                int GetRank(long id) => rankMap.TryGetValue(id, out var r) ? r : int.MaxValue;

                if (__result is QueryResult<BaseItem> qr && qr.Items != null && qr.Items.Length > 1)
                {
                    var sorted = qr.Items.OrderBy(i => GetRank(i.InternalId)).ToArray();
                    if (__state.OriginalLimit.HasValue && sorted.Length > __state.OriginalLimit.Value)
                    {
                        qr.Items = sorted.Take(__state.OriginalLimit.Value).ToArray();
                    }
                    else
                    {
                        qr.Items = sorted;
                    }
                }
                else if (__result is BaseItem[] items && items.Length > 1)
                {
                    var sorted = items.OrderBy(i => GetRank(i.InternalId)).ToArray();
                    __result = (__state.OriginalLimit.HasValue && sorted.Length > __state.OriginalLimit.Value)
                        ? sorted.Take(__state.OriginalLimit.Value).ToArray()
                        : sorted;
                }
                else if (__result is long[] ids && ids.Length > 1)
                {
                    var sorted = ids.OrderBy(GetRank).ToArray();
                    __result = (__state.OriginalLimit.HasValue && sorted.Length > __state.OriginalLimit.Value)
                        ? sorted.Take(__state.OriginalLimit.Value).ToArray()
                        : sorted;
                }
            }
            catch { }
        }

        private static bool BlockSearchSuggestionsPrefix(object request, ref object __result)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.SearchOptions;
            if (opts == null || !opts.BlockSearchRecommendations) return true;

            try
            {
                var term = request?.GetType().GetProperty("SearchTerm")?.GetValue(request) as string;
                if (string.IsNullOrWhiteSpace(term))
                {
                    __result = new { Items = Array.Empty<object>(), TotalRecordCount = 0 };
                    return false;
                }
            }
            catch { }

            return true;
        }

        public static bool TryParseExternalIdQuery(string input, out string providerKey, out string providerValue)
        {
            providerKey = null;
            providerValue = null;
            if (string.IsNullOrWhiteSpace(input)) return false;

            input = input.Trim();
            if (ImdbTitleRegex.IsMatch(input) || ImdbPersonRegex.IsMatch(input))
            {
                providerKey = MetadataProviders.Imdb.ToString();
                providerValue = input.ToLowerInvariant();
                return true;
            }

            var match = KeyValueIdRegex.Match(input);
            if (!match.Success) return false;

            var prefix = match.Groups[1].Value.ToLowerInvariant();
            providerValue = match.Groups[2].Value.Trim();

            providerKey = prefix switch
            {
                "tmdb" or "tmdbid" => MetadataProviders.Tmdb.ToString(),
                "tvdb" or "tvdbid" => MetadataProviders.Tvdb.ToString(),
                "douban" or "doubanid" => DoubanApi.DoubanProviderKey,
                "bgm" or "bgmid" or "bangumi" => "Bangumi",
                _ => null
            };

            return !string.IsNullOrEmpty(providerKey) && !string.IsNullOrEmpty(providerValue);
        }

        public static string BuildMixedVariantQueryTerm(string term, bool simpleTokenizerActive)
        {
            var simp = LanguageUtility.ConvertTraditionalToSimplified(term);
            var trad = LanguageUtility.ConvertSimplifiedToTraditional(term);
            if (string.Equals(simp, trad, StringComparison.Ordinal)) return simp;
            return simpleTokenizerActive ? $"({simp} OR {trad})" : simp;
        }

        public SearchIndexStatus GetSearchIndexStatus()
        {
            var count = Plugin.ChineseSearchIndex?.IndexedCount ?? 0;
            return new SearchIndexStatus
            {
                ActiveTokenizer = ActiveTokenizer,
                IsSimpleTokenizerLoaded = IsSimpleExtensionLoaded,
                IndexedRowCount = count,
                EstimatedIndexBytes = count * 256L,
                IsEmby49ConnectionPool = IsEmby49PoolDetected
            };
        }
    }
}
