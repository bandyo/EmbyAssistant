using EmbyAssistant.Common;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace EmbyAssistant.Mod
{
    /// <summary>
    /// Notification Enhancement Harmony Mod:
    /// 1) Collection item added / removed notifications (collection.items.added / collection.items.removed)
    /// 2) Media metadata update notifications (metadata.update) tracking up to 20 configurable fields
    /// 3) Media image update notifications (image.update) across all ImageTypes
    /// 4) Deep delete notification (deep.delete) with resolved STRM mount paths
    /// </summary>
    public class NotificationEnhanceMod : PatchBase
    {
        public static readonly string[] AllSupportedMetadataFields =
        {
            "Name", "Overview", "OriginalTitle", "Tagline", "OfficialRating", "CustomRating",
            "CriticRating", "CommunityRating", "IndexNumber", "ParentIndexNumber",
            "PremiereDate", "ProductionYear", "EndDate", "RunTimeTicks",
            "Tags", "Genres", "Studios", "ProductionLocations", "ProviderIds", "SeriesOrder"
        };

        public NotificationEnhanceMod(Harmony harmony) : base(harmony) { }

        protected override void OnInitialize() { }

        protected override void OnApply()
        {
            // 1) Hook CollectionManager AddToCollection / RemoveFromCollection
            var collMgrType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Collections.CollectionManager");
            if (collMgrType != null)
            {
                foreach (var m in collMgrType.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (m.Name == "AddToCollection")
                    {
                        PatchMethod(m, postfix: typeof(NotificationEnhanceMod).GetMethod(nameof(AddToCollectionPostfix), BindingFlags.Static | BindingFlags.NonPublic));
                    }
                    else if (m.Name == "RemoveFromCollection")
                    {
                        PatchMethod(m, postfix: typeof(NotificationEnhanceMod).GetMethod(nameof(RemoveFromCollectionPostfix), BindingFlags.Static | BindingFlags.NonPublic));
                    }
                }
            }

            // 2) Hook manual/REST metadata edits (Emby.Api in 4.9/4.10+ or MediaBrowser.Api in 4.8)
            var itemUpdateService = FindEmbyApiType("ItemUpdateService");
            if (itemUpdateService != null)
            {
                PatchMethodsByName(itemUpdateService, "Post", BindingFlags.Instance | BindingFlags.Public,
                    prefix: typeof(NotificationEnhanceMod).GetMethod(nameof(ItemUpdatePreSnapshot), BindingFlags.Static | BindingFlags.NonPublic),
                    postfix: typeof(NotificationEnhanceMod).GetMethod(nameof(ItemUpdatePostDiff), BindingFlags.Static | BindingFlags.NonPublic));
            }

            // 3) Hook manual/REST image updates
            var imageService = FindEmbyApiType("ImageService");
            if (imageService != null)
            {
                PatchMethodsByName(imageService, "Post", BindingFlags.Instance | BindingFlags.Public,
                    postfix: typeof(NotificationEnhanceMod).GetMethod(nameof(ImagePostUpdatePostfix), BindingFlags.Static | BindingFlags.NonPublic));
            }
        }

        private static void AddToCollectionPostfix(object[] __args) => HandleCollectionChange(__args, isAdded: true);
        private static void RemoveFromCollectionPostfix(object[] __args) => HandleCollectionChange(__args, isAdded: false);

        private static void HandleCollectionChange(object[] args, bool isAdded)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
            if (opts == null || !opts.EnableCollectionChangeNotification || args == null || args.Length < 2) return;

            try
            {
                var lm = BaseItem.LibraryManager;
                if (lm == null) return;

                BaseItem collection = args[0] is long cid ? lm.GetItemById(cid) :
                                      args[0] is string cstr ? lm.GetItemById(cstr) : args[0] as BaseItem;
                if (collection == null) return;

                var itemIds = args[1] as IEnumerable<long>;
                if (itemIds == null && args[1] is IEnumerable<string> strIds)
                {
                    itemIds = strIds.Select(s => long.TryParse(s, out var v) ? v : 0).Where(v => v > 0);
                }
                if (itemIds == null) return;

                var items = lm.GetItemList(new InternalItemsQuery { ItemIds = itemIds.ToArray() });
                if (items.Length > 0)
                {
                    Plugin.NotificationApi.CollectionChangeSendNotification(collection, items, isAdded);
                }
            }
            catch { }
        }

        private static void ItemUpdatePreSnapshot(object[] __args, out (long ItemId, Dictionary<string, string> Before) __state)
        {
            __state = (0, null);
            var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
            if (opts == null || !opts.EnableMetadataUpdateNotification || __args == null || __args.Length == 0) return;

            try
            {
                var req = __args[0];
                var idVal = req?.GetType().GetProperty("Id")?.GetValue(req)?.ToString();
                if (string.IsNullOrEmpty(idVal)) return;

                var item = BaseItem.LibraryManager?.GetItemById(idVal);
                if (item == null) return;

                var tracked = Options.OptionUtility.SplitToSet(opts.MetadataUpdateTrackedFields);
                __state = (item.InternalId, CaptureTrackedFieldsSnapshot(item, tracked));
            }
            catch { }
        }

        private static void ItemUpdatePostDiff((long ItemId, Dictionary<string, string> Before) __state)
        {
            if (__state.ItemId <= 0 || __state.Before == null) return;
            var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
            if (opts == null || !opts.EnableMetadataUpdateNotification) return;

            try
            {
                var item = BaseItem.LibraryManager?.GetItemById(__state.ItemId);
                if (item == null) return;

                var tracked = Options.OptionUtility.SplitToSet(opts.MetadataUpdateTrackedFields);
                var after = CaptureTrackedFieldsSnapshot(item, tracked);
                var diff = DiffSnapshots(__state.Before, after);

                if (diff.Count > 0)
                {
                    Plugin.NotificationApi.MetadataUpdateSendNotification(item, diff);
                }
            }
            catch { }
        }

        private static void ImagePostUpdatePostfix(object[] __args)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
            if (opts == null || !opts.EnableImageUpdateNotification || __args == null || __args.Length == 0) return;

            try
            {
                var req = __args[0];
                var idVal = req?.GetType().GetProperty("Id")?.GetValue(req)?.ToString();
                var typeVal = req?.GetType().GetProperty("Type")?.GetValue(req);
                if (string.IsNullOrEmpty(idVal) || !(typeVal is ImageType imgType)) return;

                var item = BaseItem.LibraryManager?.GetItemById(idVal);
                if (item is Movie || item is BoxSet || item is Series || item is Season || item is Episode)
                {
                    Plugin.NotificationApi.ImageUpdateSendNotification(item, imgType);
                }
            }
            catch { }
        }

        public static Dictionary<string, string> CaptureTrackedFieldsSnapshot(BaseItem item, HashSet<string> trackedFields)
        {
            var snap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (item == null || trackedFields == null) return snap;

            foreach (var field in trackedFields)
            {
                snap[field] = ReadFieldValue(item, field);
            }
            return snap;
        }

        public static Dictionary<string, (string Before, string After)> DiffSnapshots(
            Dictionary<string, string> before, Dictionary<string, string> after)
        {
            var diff = new Dictionary<string, (string Before, string After)>(StringComparer.OrdinalIgnoreCase);
            if (before == null || after == null) return diff;

            foreach (var kvp in after)
            {
                before.TryGetValue(kvp.Key, out var oldVal);
                if (!string.Equals(oldVal ?? string.Empty, kvp.Value ?? string.Empty, StringComparison.Ordinal))
                {
                    diff[kvp.Key] = (oldVal ?? string.Empty, kvp.Value ?? string.Empty);
                }
            }
            return diff;
        }

        private static string ReadFieldValue(BaseItem item, string field) => field.ToLowerInvariant() switch
        {
            "name" => item.Name ?? string.Empty,
            "overview" => item.Overview ?? string.Empty,
            "originaltitle" => item.OriginalTitle ?? string.Empty,
            "tagline" => item.Tagline ?? string.Empty,
            "officialrating" => item.OfficialRating ?? string.Empty,
            "customrating" => item.CustomRating ?? string.Empty,
            "criticrating" => item.CriticRating?.ToString("0.##") ?? string.Empty,
            "communityrating" => item.CommunityRating?.ToString("0.##") ?? string.Empty,
            "indexnumber" => item.IndexNumber?.ToString() ?? string.Empty,
            "parentindexnumber" => item.ParentIndexNumber?.ToString() ?? string.Empty,
            "premieredate" => item.PremiereDate?.ToString("yyyy-MM-dd") ?? string.Empty,
            "productionyear" => item.ProductionYear?.ToString() ?? string.Empty,
            "enddate" => item.EndDate?.ToString("yyyy-MM-dd") ?? string.Empty,
            "runtimeticks" => item.RunTimeTicks?.ToString() ?? string.Empty,
            "tags" => string.Join(",", (item.Tags ?? Array.Empty<string>()).OrderBy(x => x)),
            "genres" => string.Join(",", (item.Genres ?? Array.Empty<string>()).OrderBy(x => x)),
            "studios" => string.Join(",", (item.Studios ?? Array.Empty<string>()).OrderBy(x => x)),
            "productionlocations" => string.Join(",", (item.ProductionLocations ?? Array.Empty<string>()).OrderBy(x => x)),
            "providerids" => string.Join(",", (item.ProviderIds ?? new ProviderIdDictionary())
                .OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")),
            "seriesorder" => item is Series ser ? ser.DisplayOrder.ToString() : string.Empty,
            _ => string.Empty
        };
    }
}
