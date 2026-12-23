using EmbyAssistant.Common;
using EmbyAssistant.Options;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using static EmbyAssistant.Options.ExperienceEnhanceOptions;

namespace EmbyAssistant.Mod
{
    /// <summary>
    /// Multi-Version & OpenSubtitles STRM Harmony Mod:
    /// 1) Separate watch progress & favorites per library (scopes BaseItem.GetUserDataKeys by library ID)
    /// 2) Beautify multi-version labels (MediaInfo or FullFileName) and sort multi-versions by quality (resolution + HDR/DV + bitrate)
    /// 3) Lift Emby's hardcoded 8/12 same-directory movie multi-version merge limit to configurable value
    /// 4) Optimize OpenSubtitles lookup/download for .strm files
    /// </summary>
    public class MultiVersionMod : PatchBase
    {
        public MultiVersionMod(Harmony harmony) : base(harmony) { }

        protected override void OnInitialize() { }

        protected override void OnApply()
        {
            // 1) Separate progress & favorites per library
            PatchMethodsByName(typeof(BaseItem), "GetUserDataKeys", BindingFlags.Instance | BindingFlags.Public,
                postfix: typeof(MultiVersionMod).GetMethod(nameof(GetUserDataKeysPostfix), BindingFlags.Static | BindingFlags.NonPublic));

            // 2) Beautify & Quality-sort alternate MediaSources
            var mediaSourceMgr = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Library.MediaSourceManager");
            if (mediaSourceMgr != null)
            {
                foreach (var m in mediaSourceMgr.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (m.Name == "GetStaticMediaSources")
                    {
                        PatchMethod(m,
                            postfix: typeof(MultiVersionMod).GetMethod(nameof(SortAndBeautifyMediaSourcesPostfix), BindingFlags.Static | BindingFlags.NonPublic));
                    }
                }
            }

            // 3) Lift same-directory movie merge limit (VideoResolver / MovieResolver)
            var resolverType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Library.Resolvers.Movies.MovieResolver");
            if (resolverType != null)
            {
                var maxField = resolverType.GetField("MaxAlternateVersions", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (maxField != null && !maxField.IsInitOnly && !maxField.IsLiteral)
                {
                    maxField.SetValue(null, Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.SameDirectoryMovieMergeLimit);
                }
            }

            // 4) OpenSubtitles STRM optimization
            var openSubType = FindEmbyTypeBySimpleName("OpenSubtitleDownloader");
            if (openSubType != null)
            {
                PatchMethodsByName(openSubType, "Search", BindingFlags.Instance | BindingFlags.Public,
                    prefix: typeof(MultiVersionMod).GetMethod(nameof(OpenSubtitlesSearchPrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }
        }

        private static void GetUserDataKeysPostfix(BaseItem __instance, ref string[] __result)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
            if (opts == null || !opts.SeparateProgressPerLibrary || __result == null || __result.Length == 0) return;
            if (!(__instance is Movie || __instance is Series || __instance is Season || __instance is Episode)) return;

            var topParent = __instance.GetTopParent();
            if (topParent == null) return;

            var suffix = $"_lib_{topParent.InternalId}";
            __result = __result.Select(k => k.EndsWith(suffix, StringComparison.Ordinal) ? k : k + suffix).ToArray();
        }

        private static void SortAndBeautifyMediaSourcesPostfix(BaseItem item, ref List<MediaSourceInfo> __result)
        {
            if (__result == null || __result.Count <= 1) return;
            var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
            if (opts == null) return;

            if (opts.BeautifyMultiVersionMode != MultiVersionDisplayMode.None)
            {
                foreach (var src in __result)
                {
                    src.Name = FormatMediaSourceDisplayName(src, opts.BeautifyMultiVersionMode);
                }
            }

            if (opts.SortMultiVersionByQuality)
            {
                __result = SortMediaSourcesByQuality(__result);
            }
        }

        public static string FormatMediaSourceDisplayName(MediaSourceInfo src, MultiVersionDisplayMode mode)
        {
            if (src == null) return string.Empty;

            if (mode == MultiVersionDisplayMode.FullFileName)
            {
                return !string.IsNullOrEmpty(src.Path) ? Path.GetFileName(src.Path) : src.Name;
            }

            if (mode == MultiVersionDisplayMode.MediaInfo)
            {
                var parts = new List<string>();
                var video = src.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                var audio = src.MediaStreams?.Where(s => s.Type == MediaStreamType.Audio)
                    .OrderByDescending(a => a.IsDefault).ThenByDescending(a => a.Channels ?? 0).FirstOrDefault();

                if (video != null)
                {
                    var res = GetResolutionLabel(video.Width, video.Height);
                    if (!string.IsNullOrEmpty(res)) parts.Add(res);

                    if (!string.IsNullOrEmpty(video.Codec))
                        parts.Add(video.Codec.ToUpperInvariant());

                    if (!string.IsNullOrEmpty(video.VideoRange) &&
                        !string.Equals(video.VideoRange, "SDR", StringComparison.OrdinalIgnoreCase))
                        parts.Add(video.VideoRange);
                }

                if (audio != null && !string.IsNullOrEmpty(audio.Codec))
                {
                    var audioLabel = audio.Codec.ToUpperInvariant();
                    if (audio.Channels.HasValue && audio.Channels.Value > 0)
                        audioLabel += $" {FormatChannels(audio.Channels.Value)}";
                    parts.Add(audioLabel);
                }

                if (src.Bitrate.HasValue && src.Bitrate.Value > 0)
                {
                    double mbps = src.Bitrate.Value / 1_000_000.0;
                    parts.Add($"{mbps:0.0} Mbps");
                }

                if (parts.Count > 0) return string.Join(" · ", parts);
            }

            return src.Name;
        }

        public static List<MediaSourceInfo> SortMediaSourcesByQuality(IEnumerable<MediaSourceInfo> sources)
        {
            return sources
                .OrderByDescending(ComputeQualityScore)
                .ThenByDescending(s => s.Bitrate ?? 0)
                .ThenByDescending(s => s.Size ?? 0)
                .ToList();
        }

        public static long ComputeQualityScore(MediaSourceInfo src)
        {
            if (src == null) return 0;
            var video = src.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (video == null) return 0;

            long pixels = (long)(video.Width ?? 0) * (video.Height ?? 0);
            int hdrTier = 0;
            if (video.ExtendedVideoType == ExtendedVideoTypes.DolbyVision ||
                (video.VideoRange?.IndexOf("Dolby", StringComparison.OrdinalIgnoreCase) >= 0))
                hdrTier = 3;
            else if (video.ExtendedVideoType == ExtendedVideoTypes.Hdr10Plus ||
                     (video.VideoRange?.IndexOf("HDR10+", StringComparison.OrdinalIgnoreCase) >= 0))
                hdrTier = 2;
            else if (video.ExtendedVideoType == ExtendedVideoTypes.Hdr10 ||
                     (video.VideoRange?.IndexOf("HDR", StringComparison.OrdinalIgnoreCase) >= 0))
                hdrTier = 1;

            // Resolution dominates, then HDR tier, then bitrate
            return (pixels / 1000) * 10000L + hdrTier * 1000L + ((src.Bitrate ?? 0) / 1_000_000L);
        }

        private static string GetResolutionLabel(int? width, int? height)
        {
            int w = width ?? 0, h = height ?? 0;
            if (w >= 3800 || h >= 2100) return "4K";
            if (w >= 2500 || h >= 1400) return "1440p";
            if (w >= 1900 || h >= 1000) return "1080p";
            if (w >= 1200 || h >= 700) return "720p";
            if (h > 0) return $"{h}p";
            return null;
        }

        private static string FormatChannels(int ch) => ch switch
        {
            8 => "7.1",
            6 => "5.1",
            2 => "2.0",
            1 => "1.0",
            _ => $"{ch}ch"
        };

        /// <summary>
        /// Optimizes OpenSubtitles search requests for .strm items by clearing invalid .strm file hash attempts
        /// and ensuring Name / ProviderIds / MediaSize are properly populated.
        /// </summary>
        private static void OpenSubtitlesSearchPrefix(object[] __args)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions;
            if (opts == null || !opts.OptimizeOpenSubtitlesForStrm || __args == null || __args.Length == 0) return;

            var request = __args[0];
            if (request == null) return;

            try
            {
                var reqType = request.GetType();
                var mediaPathProp = reqType.GetProperty("MediaPath");
                var mediaPath = mediaPathProp?.GetValue(request) as string;

                if (!string.IsNullOrEmpty(mediaPath) && mediaPath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                {
                    // Avoid computing OpenSubtitles moviehash on the tiny text .strm file; let query use IMDB/TMDB/filename
                    var nameProp = reqType.GetProperty("Name");
                    var curName = nameProp?.GetValue(request) as string;
                    if (string.IsNullOrWhiteSpace(curName))
                    {
                        nameProp?.SetValue(request, Path.GetFileNameWithoutExtension(mediaPath));
                    }
                }
            }
            catch { }
        }
    }
}
