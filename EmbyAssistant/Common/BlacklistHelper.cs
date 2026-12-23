using EmbyAssistant.Options;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.MediaInfo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace EmbyAssistant.Common
{
    public enum BlacklistCategory
    {
        MediaInfo,
        Fingerprint,
        VideoThumbnail,
        ImageCapture
    }

    /// <summary>
    /// Tag-based (mediainfo-exclude, fingerprint-exclude, videothumbnail-exclude)
    /// and keyword/container-based blacklist engine.
    /// </summary>
    public static class BlacklistHelper
    {
        public const string MediaInfoExcludeTag = "mediainfo-exclude";
        public const string FingerprintExcludeTag = "fingerprint-exclude";
        public const string VideoThumbnailExcludeTag = "videothumbnail-exclude";

        public static bool IsExcluded(BaseItem item, BlacklistCategory category)
        {
            if (item == null) return false;

            var opts = Plugin.Instance?.GetPluginOptions();
            if (opts == null) return false;

            // 1. Check metadata tags on item and ancestor hierarchy (Episode -> Season -> Series)
            var targetTag = GetTagForCategory(category);
            if (!string.IsNullOrEmpty(targetTag) && HasTagInHierarchy(item, targetTag))
            {
                return true;
            }

            // 2. Check configured keyword blacklist against path and name
            var keywordsRaw = GetKeywordsForCategory(opts, category);
            if (MatchesKeywords(item.Path, item.Name, keywordsRaw))
            {
                return true;
            }

            // 3. Check excluded containers
            var containersRaw = GetContainersForCategory(opts, category);
            if (MatchesExcludedContainer(item, containersRaw))
            {
                return true;
            }

            return false;
        }

        public static string GetTagForCategory(BlacklistCategory category) => category switch
        {
            BlacklistCategory.MediaInfo => MediaInfoExcludeTag,
            BlacklistCategory.Fingerprint => FingerprintExcludeTag,
            BlacklistCategory.VideoThumbnail => VideoThumbnailExcludeTag,
            BlacklistCategory.ImageCapture => MediaInfoExcludeTag,
            _ => string.Empty
        };

        private static string GetKeywordsForCategory(PluginOptions opts, BlacklistCategory category) => category switch
        {
            BlacklistCategory.MediaInfo => opts.MediaInfoExtractOptions.MediaInfoExcludeKeywords,
            BlacklistCategory.Fingerprint => opts.IntroSkipOptions.FingerprintExcludeKeywords,
            BlacklistCategory.VideoThumbnail => opts.MediaInfoExtractOptions.VideoThumbnailExcludeKeywords,
            BlacklistCategory.ImageCapture => opts.MediaInfoExtractOptions.MediaInfoExcludeKeywords,
            _ => string.Empty
        };

        private static string GetContainersForCategory(PluginOptions opts, BlacklistCategory category) => category switch
        {
            BlacklistCategory.MediaInfo => opts.MediaInfoExtractOptions.MediaInfoExcludeMediaContainers,
            BlacklistCategory.VideoThumbnail => opts.MediaInfoExtractOptions.VideoThumbnailExcludeMediaContainers,
            BlacklistCategory.ImageCapture => opts.MediaInfoExtractOptions.ImageCaptureExcludeMediaContainers,
            _ => string.Empty
        };

        public static bool HasTagInHierarchy(BaseItem item, string tag)
        {
            if (item == null || string.IsNullOrEmpty(tag)) return false;

            if (HasTag(item, tag)) return true;

            if (item is Episode ep)
            {
                if (HasTag(ep.Season, tag)) return true;
                if (HasTag(ep.Series, tag)) return true;
            }
            else if (item is Season season)
            {
                if (HasTag(season.Series, tag)) return true;
            }

            var parent = item.Parent;
            int depth = 0;
            while (parent != null && depth++ < 4)
            {
                if (HasTag(parent, tag)) return true;
                parent = parent.Parent;
            }

            return false;
        }

        private static bool HasTag(BaseItem item, string tag)
        {
            if (item?.Tags == null || item.Tags.Length == 0) return false;
            return item.Tags.Any(t => string.Equals(t?.Trim(), tag, StringComparison.OrdinalIgnoreCase));
        }

        public static bool MatchesKeywords(string path, string name, string keywordsRaw)
        {
            if (string.IsNullOrWhiteSpace(keywordsRaw)) return false;

            var keywords = keywordsRaw.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(k => k.Trim())
                .Where(k => k.Length > 0);

            foreach (var kw in keywords)
            {
                if (!string.IsNullOrEmpty(path) && path.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                if (!string.IsNullOrEmpty(name) && name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        public static bool MatchesExcludedContainer(BaseItem item, string containersRaw)
        {
            if (item == null || string.IsNullOrWhiteSpace(containersRaw)) return false;

            var tokens = new HashSet<string>(
                containersRaw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (tokens.Count == 0) return false;

            if (item.MediaContainer.HasValue && tokens.Contains(item.MediaContainer.Value.ToString()))
                return true;

            if (!string.IsNullOrEmpty(item.Container) && tokens.Contains(item.Container))
                return true;

            if (!string.IsNullOrEmpty(item.Path))
            {
                var ext = Path.GetExtension(item.Path).TrimStart('.');
                if (!string.IsNullOrEmpty(ext) && tokens.Contains(ext))
                    return true;

                // Handle Iso / BlurayIso / DvdIso keywords on .iso or .iso.strm
                if ((tokens.Contains("Iso") || tokens.Contains("BlurayIso") || tokens.Contains("DvdIso")) &&
                    IsoMediaInfoApi.IsIsoOrBdmvPath(item.Path))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
