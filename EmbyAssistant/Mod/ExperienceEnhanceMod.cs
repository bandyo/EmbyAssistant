using EmbyAssistant.Common;
using EmbyAssistant.Options;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.System;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using static EmbyAssistant.Options.ExperienceEnhanceOptions;

namespace EmbyAssistant.Mod
{
    /// <summary>
    /// Experience Enhancement Harmony Mod:
    /// 1) Show total episode count instead of unplayed count on Series/Season
    /// 2) Natural CJK/numeric display ordering & reverse season/episode order
    /// 3) Include child Season collections when displaying collections on Series page
    /// 4) Force season/episode display style in DisplayPreferences
    /// 5) Show library item count badges (Movies/Series/Albums) on Home Screen
    /// 6) Sort server logs newest-first
    /// 7) Auto-complete missing episode titles ("第 X 集")
    /// </summary>
    public class ExperienceEnhanceMod : PatchBase
    {
        public ExperienceEnhanceMod(Harmony harmony) : base(harmony) { }

        protected override void OnInitialize() { }

        protected override void OnApply()
        {
            // 1) DtoService hooks: Total episode count, Home screen library count badges, missing episode title formatting
            var dtoServiceType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Dto.DtoService");
            if (dtoServiceType != null)
            {
                foreach (var m in dtoServiceType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name == "GetBaseItemDtoInternal" || m.Name == "AttachUserData")
                    {
                        PatchMethod(m, postfix: typeof(ExperienceEnhanceMod).GetMethod(nameof(DtoAttachPostfix), BindingFlags.Static | BindingFlags.NonPublic));
                    }
                }
            }

            // 2) Reverse season/episode order & natural title sort in TvShowsService (Emby.Api)
            var tvShowsService = FindEmbyApiType("TvShowsService");
            if (tvShowsService != null)
            {
                PatchMethodsByName(tvShowsService, "Get", BindingFlags.Instance | BindingFlags.Public,
                    postfix: typeof(ExperienceEnhanceMod).GetMethod(nameof(TvShowsOrderPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            // 3) Include Season collections on Series page
            var lmType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Library.LibraryManager");
            if (lmType != null)
            {
                PatchMethodsByName(lmType, "GetItemList", BindingFlags.Instance | BindingFlags.Public,
                    postfix: typeof(ExperienceEnhanceMod).GetMethod(nameof(IncludeSeasonCollectionsPostfix), BindingFlags.Static | BindingFlags.NonPublic),
                    filter: m => m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(InternalItemsQuery));
            }

            // 4) Force season/episode display style in DisplayPreferencesService (Emby.Api)
            var displayPrefService = FindEmbyApiType("DisplayPreferencesService");
            if (displayPrefService != null)
            {
                PatchMethodsByName(displayPrefService, "Get", BindingFlags.Instance | BindingFlags.Public,
                    postfix: typeof(ExperienceEnhanceMod).GetMethod(nameof(DisplayPreferencesPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            // 5) Sort server logs newest-first in SystemService (Emby.Api)
            var systemService = FindEmbyApiType("SystemService");
            if (systemService != null)
            {
                PatchMethodsByName(systemService, "Get", BindingFlags.Instance | BindingFlags.Public,
                    postfix: typeof(ExperienceEnhanceMod).GetMethod(nameof(SortLogsNewestFirstPostfix), BindingFlags.Static | BindingFlags.NonPublic),
                    filter: m => m.GetParameters().Length == 1 &&
                                 m.GetParameters()[0].ParameterType.Name.IndexOf("Log", StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }

        private static void DtoAttachPostfix(object[] __args, object __result)
        {
            try
            {
                var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
                if (opts == null) return;

                var dto = __result as BaseItemDto ?? __args?.OfType<BaseItemDto>().FirstOrDefault();
                var item = __args?.OfType<BaseItem>().FirstOrDefault();
                if (dto == null || item == null) return;

                // 1) Show total episode count instead of unplayed count on Series & Season
                if (opts.ShowTotalEpisodeCount && (item is Series || item is Season))
                {
                    int totalEpisodes = GetTotalEpisodeCount(item);
                    if (totalEpisodes > 0)
                    {
                        dto.UserData ??= new UserItemDataDto();
                        dto.UserData.UnplayedItemCount = totalEpisodes;
                    }
                }

                // 2) Show library item count badges on Home Screen (CollectionFolder)
                if (opts.ShowLibraryItemCountBadges && item is CollectionFolder folder)
                {
                    var count = GetLibraryDisplayItemCount(folder);
                    if (count > 0)
                    {
                        dto.ChildCount = count;
                        dto.RecursiveItemCount = count;
                        dto.UserData ??= new UserItemDataDto();
                        dto.UserData.UnplayedItemCount = count;
                    }
                }

                // 3) Auto-complete missing episode titles
                if (opts.EnableAutoEpisodeTitle && item is Episode ep && ep.IndexNumber.HasValue)
                {
                    if (string.IsNullOrWhiteSpace(dto.Name) ||
                        string.Equals(dto.Name, ep.FileNameWithoutExtension, StringComparison.OrdinalIgnoreCase))
                    {
                        dto.Name = $"第 {ep.IndexNumber.Value} 集";
                    }
                }
            }
            catch { }
        }

        private static int GetTotalEpisodeCount(BaseItem item)
        {
            var lm = BaseItem.LibraryManager;
            if (lm == null) return 0;

            if (item is Series series)
            {
                return lm.GetInternalItemIds(new InternalItemsQuery
                {
                    AncestorIds = new[] { series.InternalId },
                    IncludeItemTypes = new[] { nameof(Episode) },
                    Recursive = true,
                    IsVirtualItem = false
                }).Length;
            }

            if (item is Season season)
            {
                return lm.GetInternalItemIds(new InternalItemsQuery
                {
                    ParentIds = new[] { season.InternalId },
                    IncludeItemTypes = new[] { nameof(Episode) },
                    IsVirtualItem = false
                }).Length;
            }

            return 0;
        }

        private static int GetLibraryDisplayItemCount(CollectionFolder folder)
        {
            var lm = BaseItem.LibraryManager;
            if (lm == null) return 0;

            string[] types = folder.CollectionType switch
            {
                "movies" => new[] { nameof(Movie) },
                "tvshows" => new[] { nameof(Series) },
                "music" => new[] { nameof(MusicAlbum) },
                "boxsets" => new[] { nameof(BoxSet) },
                _ => new[] { nameof(Movie), nameof(Series), nameof(MusicAlbum) }
            };

            return lm.GetInternalItemIds(new InternalItemsQuery
            {
                AncestorIds = new[] { folder.InternalId },
                IncludeItemTypes = types,
                Recursive = true
            }).Length;
        }

        private static void TvShowsOrderPostfix(object __result)
        {
            try
            {
                var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
                if (opts == null || !opts.ReverseSeasonEpisodeOrder || __result == null) return;

                if (__result is QueryResult<BaseItemDto> qr && qr.Items != null && qr.Items.Length > 1)
                {
                    // Reverse Seasons and Episodes while keeping Specials (Season 0) at the end
                    bool allSeasonsOrEpisodes = qr.Items.All(i => i.Type == "Season" || i.Type == "Episode");
                    if (allSeasonsOrEpisodes)
                    {
                        qr.Items = qr.Items
                            .OrderBy(i => (i.Type == "Season" && i.IndexNumber == 0) ? 1 : 0)
                            .ThenByDescending(i => i.ParentIndexNumber ?? 0)
                            .ThenByDescending(i => i.IndexNumber ?? 0)
                            .ToArray();
                    }
                }
            }
            catch { }
        }

        private static void IncludeSeasonCollectionsPostfix(InternalItemsQuery query, ref BaseItem[] __result)
        {
            try
            {
                var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
                if (opts == null || !opts.IncludeSeasonCollectionsOnSeries || query == null) return;

                // Detect Series detail page asking for BoxSets containing this Series
                if (query.IncludeItemTypes != null && query.IncludeItemTypes.Contains(nameof(BoxSet)) &&
                    query.ListItemIds != null && query.ListItemIds.Length == 1)
                {
                    var lm = BaseItem.LibraryManager;
                    var target = lm?.GetItemById(query.ListItemIds[0]);
                    if (target is Series series)
                    {
                        var seasonIds = lm.GetInternalItemIds(new InternalItemsQuery
                        {
                            ParentIds = new[] { series.InternalId },
                            IncludeItemTypes = new[] { nameof(Season) }
                        });

                        if (seasonIds.Length > 0)
                        {
                            var seasonCollections = lm.GetItemList(new InternalItemsQuery
                            {
                                IncludeItemTypes = new[] { nameof(BoxSet) },
                                ListItemIds = seasonIds
                            });

                            if (seasonCollections.Length > 0)
                            {
                                __result = (__result ?? Array.Empty<BaseItem>())
                                    .Concat(seasonCollections)
                                    .GroupBy(b => b.InternalId)
                                    .Select(g => g.First())
                                    .ToArray();
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static void DisplayPreferencesPostfix(object __result)
        {
            try
            {
                var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
                if (opts == null || opts.ForceSeasonEpisodeDisplayStyle == SeasonEpisodeStyleOption.None || __result == null) return;

                var styleValue = opts.ForceSeasonEpisodeDisplayStyle.ToString().ToLowerInvariant();

                // Emby 4.10+ GetUserSettings returns IDictionary<string, string> directly
                if (__result is IDictionary<string, string> directPrefs)
                {
                    directPrefs["episodes-view"] = styleValue;
                    directPrefs["seasons-view"] = styleValue;
                    return;
                }

                // Emby 4.8 / 4.9 DisplayPreferences exposes a CustomPrefs dictionary property
                // Use reflection (no compile-time MediaBrowser.Model.Entities.DisplayPreferences reference)
                // so Emby 4.10+ never throws System.TypeLoadException when JITing this postfix.
                var customPrefsProp = __result.GetType().GetProperty("CustomPrefs", BindingFlags.Instance | BindingFlags.Public);
                if (customPrefsProp != null)
                {
                    var customPrefs = customPrefsProp.GetValue(__result) as IDictionary<string, string>;
                    if (customPrefs == null && customPrefsProp.CanWrite)
                    {
                        customPrefs = new Dictionary<string, string>();
                        customPrefsProp.SetValue(__result, customPrefs);
                    }

                    if (customPrefs != null)
                    {
                        customPrefs["episodes-view"] = styleValue;
                        customPrefs["seasons-view"] = styleValue;
                    }
                }
            }
            catch
            {
                // Never break /usersettings or /DisplayPreferences HTTP responses
            }
        }

        private static void SortLogsNewestFirstPostfix(ref object __result)
        {
            try
            {
                var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
                if (opts == null || !opts.SortServerLogsNewestFirst || __result == null) return;

                if (__result is Array arr && arr.Length > 1)
                {
                    var elemType = arr.GetType().GetElementType();
                    var modProp = elemType?.GetProperty("DateModified");
                    var creProp = elemType?.GetProperty("DateCreated");
                    if (modProp == null && creProp == null) return;

                    var sorted = arr.Cast<object>()
                        .OrderByDescending(x => ReadDateScore(x, modProp))
                        .ThenByDescending(x => ReadDateScore(x, creProp))
                        .ToArray();

                    var typedArray = Array.CreateInstance(elemType, sorted.Length);
                    for (int i = 0; i < sorted.Length; i++) typedArray.SetValue(sorted[i], i);
                    __result = typedArray;
                }
                else if (__result is System.Collections.IList list && list.Count > 1)
                {
                    var elemType = list[0]?.GetType();
                    var modProp = elemType?.GetProperty("DateModified");
                    var creProp = elemType?.GetProperty("DateCreated");
                    if (modProp == null && creProp == null) return;

                    var sorted = list.Cast<object>()
                        .OrderByDescending(x => ReadDateScore(x, modProp))
                        .ThenByDescending(x => ReadDateScore(x, creProp))
                        .ToList();

                    list.Clear();
                    foreach (var item in sorted) list.Add(item);
                }
            }
            catch
            {
                // Never break /System/Logs HTTP responses
            }
        }

        private static long ReadDateScore(object obj, PropertyInfo prop)
        {
            if (obj == null || prop == null) return 0;
            var val = prop.GetValue(obj);
            if (val is DateTimeOffset dto) return dto.UtcTicks;
            if (val is DateTime dt) return dt.ToUniversalTime().Ticks;
            if (val is long l) return l;
            return 0;
        }

        public static LogFile[] SortLogFilesNewestFirst(IEnumerable<LogFile> logs) =>
            (logs ?? Enumerable.Empty<LogFile>())
                .OrderByDescending(l => l.DateModified)
                .ThenByDescending(l => l.DateCreated)
                .ToArray();
    }
}
