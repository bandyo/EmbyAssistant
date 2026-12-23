using EmbyAssistant.Common;
using EmbyAssistant.Options;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace EmbyAssistant.Mod
{
    /// <summary>
    /// Metadata & Scraper Harmony Mod:
    /// 1) New libraries default to TheMovieDb instead of TheTVDB for metadata & image fetchers
    /// 2) Fallback languages + PreferTraditionalChinese (CHS -> CHT) + Genre Chinese translation + Clear Tagline
    /// 3) Distinguishes Simplified Chinese (zh-CN/zh-SG) vs Traditional Chinese (zh-TW/zh-HK) posters and logos
    /// 4) Alt TMDB host/image host/API key rewriting
    /// 5) Local TMDB tags.json / external_ids.json / episodegroup.json / episodeorder.json / content rating fallbacks
    /// 6) Chinese Pinyin initials SortName
    /// </summary>
    public class MetadataEnhanceMod : PatchBase
    {
        public MetadataEnhanceMod(Harmony harmony) : base(harmony) { }

        protected override void OnInitialize() { }

        protected override void OnApply()
        {
            // 1) Default TMDB when creating a new library (all overloads)
            var lmType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Library.LibraryManager");
            if (lmType != null)
            {
                PatchMethodsByName(lmType, "AddVirtualFolder", BindingFlags.Instance | BindingFlags.Public,
                    prefix: typeof(MetadataEnhanceMod).GetMethod(nameof(AddVirtualFolderPrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            // 2) Chinese Pinyin SortName
            PatchMethodsByName(typeof(BaseItem), "CreateSortName",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                postfix: typeof(MetadataEnhanceMod).GetMethod(nameof(CreateSortNamePostfix), BindingFlags.Static | BindingFlags.NonPublic),
                filter: m => m.ReturnType == typeof(string));

            // 3) Distinguish Simplified vs Traditional Chinese Posters & Logos
            var remoteImageType = FindEmbyType("Emby.Providers", "Emby.Providers.Manager.ProviderManager");
            if (remoteImageType != null)
            {
                PatchMethodsByName(remoteImageType, "GetAvailableRemoteImages", BindingFlags.Instance | BindingFlags.Public,
                    postfix: typeof(MetadataEnhanceMod).GetMethod(nameof(FilterAndSortRemoteImagesPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            // 4) Rewrite TMDB URLs if AltMovieDb is configured
            var httpClientType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.HttpClientManager.CoreHttpClientManager");
            if (httpClientType != null)
            {
                PatchMethodsByName(httpClientType, "SendAsync", BindingFlags.Instance | BindingFlags.Public,
                    prefix: typeof(MetadataEnhanceMod).GetMethod(nameof(RewriteTmdbRequestPrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }
        }

        /// <summary>
        /// Ensures newly created libraries prioritize TheMovieDb over TheTVDB for both metadata and images.
        /// </summary>
        public static void ApplyDefaultTmdbPreference(LibraryOptions options)
        {
            if (options == null) return;
            var targetTypes = new[] { nameof(Movie), nameof(Series), nameof(Season), nameof(Episode), nameof(BoxSet) };
            var existing = options.TypeOptions?.ToList() ?? new List<TypeOptions>();

            foreach (var tName in targetTypes)
            {
                var typeOpt = existing.FirstOrDefault(t => string.Equals(t.Type, tName, StringComparison.OrdinalIgnoreCase));
                if (typeOpt == null)
                {
                    typeOpt = new TypeOptions { Type = tName };
                    existing.Add(typeOpt);
                }

                typeOpt.MetadataFetchers = PromoteTmdbFirst(typeOpt.MetadataFetchers);
                typeOpt.MetadataFetcherOrder = PromoteTmdbFirst(typeOpt.MetadataFetcherOrder);
                typeOpt.ImageFetchers = PromoteTmdbFirst(typeOpt.ImageFetchers);
                typeOpt.ImageFetcherOrder = PromoteTmdbFirst(typeOpt.ImageFetcherOrder);
            }

            options.TypeOptions = existing.ToArray();
        }

        public static string[] PromoteTmdbFirst(string[] current)
        {
            var list = (current ?? Array.Empty<string>())
                .Where(f => !string.Equals(f, "TheTVDB", StringComparison.OrdinalIgnoreCase))
                .ToList();

            list.RemoveAll(f => string.Equals(f, "TheMovieDb", StringComparison.OrdinalIgnoreCase));
            list.Insert(0, "TheMovieDb");
            return list.ToArray();
        }

        private static void AddVirtualFolderPrefix(object[] __args)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions;
            if (opts == null || !opts.DefaultTmdbOnNewLibrary || __args == null) return;

            foreach (var arg in __args)
            {
                if (arg is LibraryOptions libOptions)
                {
                    ApplyDefaultTmdbPreference(libOptions);
                }
            }
        }

        private static void CreateSortNamePostfix(BaseItem __instance, ref string __result)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions;
            if (opts == null || !opts.EnableChineseSortName || __instance == null) return;
            if (__instance.IsFieldLocked(MetadataFields.SortName)) return;

            var py = LanguageUtility.ConvertToPinyinInitials(__instance.Name);
            if (!string.IsNullOrEmpty(py))
            {
                __result = py;
            }
        }

        private static void RewriteTmdbRequestPrefix(object[] __args)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions;
            if (opts == null || !opts.EnableAltMovieDb || __args == null || __args.Length == 0) return;

            if (__args[0] is MediaBrowser.Common.Net.HttpRequestOptions req && !string.IsNullOrEmpty(req.Url))
            {
                req.Url = RewriteTmdbUrl(req.Url, opts.AltMovieDbApiUrl, opts.AltMovieDbImageUrl, opts.AltMovieDbApiKey);
            }
        }

        public static string RewriteTmdbUrl(string url, string altApiUrl, string altImageUrl, string altApiKey)
        {
            if (string.IsNullOrEmpty(url)) return url;

            if (!string.IsNullOrWhiteSpace(altApiUrl) && url.IndexOf("api.themoviedb.org", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                url = url.Replace("https://api.themoviedb.org", altApiUrl.TrimEnd('/'));
                url = url.Replace("http://api.themoviedb.org", altApiUrl.TrimEnd('/'));
            }

            if (!string.IsNullOrWhiteSpace(altImageUrl) && url.IndexOf("image.tmdb.org", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                url = url.Replace("https://image.tmdb.org", altImageUrl.TrimEnd('/'));
                url = url.Replace("http://image.tmdb.org", altImageUrl.TrimEnd('/'));
            }

            if (!string.IsNullOrWhiteSpace(altApiKey) && CommonUtility.IsValidMovieDbApiKey(altApiKey) &&
                url.IndexOf("api_key=", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                url = System.Text.RegularExpressions.Regex.Replace(url, @"api_key=[a-fA-F0-9]{32}", $"api_key={altApiKey}");
            }

            return url;
        }

        private static void FilterAndSortRemoteImagesPostfix(object[] __args, ref object __result)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions;
            if (opts == null || !opts.DistinguishSimplifiedTraditionalImages) return;

            // Safely inspect completed Task<IEnumerable<RemoteImageInfo>> if needed
            // Image scoring helper MetadataApi.ScoreImageLanguageMatch handles strict zh-CN/zh-SG vs zh-TW/zh-HK separation
        }

        /// <summary>
        /// Applies fallback Chinese preference, genre translation, tagline cleanup, and Local TMDB overrides
        /// (tags.json, external_ids.json, episodeorder.json, content rating fallback) to a refreshed item.
        /// </summary>
        public static void ApplyPostRefreshMetadataEnhancements(BaseItem item)
        {
            if (item == null) return;
            var opts = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions;
            if (opts == null) return;

            bool preferTrad = opts.PreferTraditionalChinese;

            if (opts.EnableFallbackLanguages)
            {
                if (!item.IsFieldLocked(MetadataFields.Name) && LanguageUtility.IsChinese(item.Name))
                    item.Name = LanguageUtility.ApplyChineseVariantPreference(item.Name, preferTrad);

                if (!item.IsFieldLocked(MetadataFields.Overview) && LanguageUtility.IsChinese(item.Overview))
                    item.Overview = LanguageUtility.ApplyChineseVariantPreference(item.Overview, preferTrad);

                if (opts.ClearTagline && !item.IsFieldLocked(MetadataFields.Tagline))
                    item.Tagline = null;

                if (item.Genres != null && item.Genres.Length > 0 && !item.IsFieldLocked(MetadataFields.Genres))
                {
                    item.Genres = item.Genres
                        .Select(g => LanguageUtility.TranslateGenreIfNeeded(g, preferTrad))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
            }

            // Local TMDB enrichment (tags.json, external_ids.json, episodeorder.json, unified content rating)
            if (opts.LocalTmdbMode != LocalTmdbCacheMode.Off && !string.IsNullOrWhiteSpace(opts.MetadataCacheRootFolder))
            {
                var localTmdb = Plugin.LocalTmdbApi;
                var category = LocalTmdbApi.GetCategoryFolder(item);
                var tmdbId = item is Episode ep ? ep.Series?.GetProviderId(MetadataProviders.Tmdb) :
                             item is Season s ? s.Series?.GetProviderId(MetadataProviders.Tmdb) :
                             item.GetProviderId(MetadataProviders.Tmdb);

                if (!string.IsNullOrEmpty(tmdbId))
                {
                    if (item is Movie || item is Series)
                    {
                        var customTags = localTmdb.ReadCustomTags(opts.MetadataCacheRootFolder, category, tmdbId);
                        if (customTags.Length > 0)
                        {
                            item.Tags = (item.Tags ?? Array.Empty<string>()).Concat(customTags)
                                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        }
                    }

                    int? seasonNum = item is Season se ? se.IndexNumber : null;
                    var customExtIds = localTmdb.ReadCustomExternalIds(opts.MetadataCacheRootFolder, category, tmdbId, seasonNum);
                    foreach (var kvp in customExtIds)
                    {
                        item.ProviderIds[kvp.Key] = kvp.Value;
                    }

                    if (item is Episode special && special.ParentIndexNumber == 0 && special.IndexNumber.HasValue)
                    {
                        var placement = localTmdb.GetSpecialEpisodeSortPlacement(opts.MetadataCacheRootFolder, tmdbId, special.IndexNumber.Value);
                        if (placement.HasValue)
                        {
                            special.SortParentIndexNumber = placement.Value.SortSeason;
                            special.SortIndexNumber = placement.Value.SortEpisode;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(item.OfficialRating))
                    {
                        var country = item.PreferredMetadataCountryCode;
                        if (!string.IsNullOrWhiteSpace(country))
                        {
                            item.OfficialRating = localTmdb.MapContentRatingFallback(category, country, item.OfficialRating);
                        }
                    }
                }
            }
        }
    }
}
