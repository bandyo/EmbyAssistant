using EmbyAssistant.Common;
using EmbyAssistant.Options;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.MediaInfo;
using System;
using System.Reflection;
using System.Threading;
using static EmbyAssistant.Options.GeneralOptions;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.Mod
{
    /// <summary>
    /// Handles:
    /// 1) Exclusive MediaInfo extraction interception (blocks ffprobe/ffmpeg during Emby scans unless allowed/playing)
    /// 2) Unlocks STRM support for Image Capture, Video Thumbnails (BIF), and Built-in Audio Fingerprint
    /// 3) Applies custom capture position & timeout multipliers
    /// </summary>
    public class ExclusiveExtractMod : PatchBase
    {
        public static readonly AsyncLocal<bool> AllowNativeProbeInCurrentFlow = new AsyncLocal<bool>();

        public ExclusiveExtractMod(Harmony harmony) : base(harmony) { }

        protected override void OnInitialize() { }

        protected override void OnApply()
        {
            var ffprobeProviderType = FindEmbyType("Emby.Providers", "Emby.Providers.MediaInfo.FFProbeProvider");
            if (ffprobeProviderType != null)
            {
                PatchMethodsByName(ffprobeProviderType, "FetchAsync", BindingFlags.Instance | BindingFlags.Public,
                    prefix: typeof(ExclusiveExtractMod).GetMethod(nameof(FFProbeFetchPrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            var videoImgType = FindEmbyType("Emby.Providers", "Emby.Providers.MediaInfo.VideoImageProvider");
            if (videoImgType != null)
            {
                PatchMethodsByName(videoImgType, "Supports", BindingFlags.Instance | BindingFlags.Public,
                    postfix: typeof(ExclusiveExtractMod).GetMethod(nameof(UnlockStrmSupportsPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            var afmType = FindEmbyType("Emby.Providers", "Emby.Providers.Markers.AudioFingerprintManager");
            if (afmType != null)
            {
                PatchMethodsByName(afmType, "CanFingerprint", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    postfix: typeof(ExclusiveExtractMod).GetMethod(nameof(UnlockStrmFingerprintPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            var tgType = FindEmbyType("Emby.Providers", "Emby.Providers.MediaInfo.ThumbnailGenerator");
            if (tgType != null)
            {
                var patched = PatchMethodsByName(tgType, "CanExtractThumbnails", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    postfix: typeof(ExclusiveExtractMod).GetMethod(nameof(UnlockStrmSupportsPostfix), BindingFlags.Static | BindingFlags.NonPublic));
                if (patched == 0)
                {
                    PatchMethodsByName(tgType, "Supports", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        postfix: typeof(ExclusiveExtractMod).GetMethod(nameof(UnlockStrmSupportsPostfix), BindingFlags.Static | BindingFlags.NonPublic));
                }
            }
        }

        private static bool FFProbeFetchPrefix(object[] __args)
        {
            var opts = Plugin.Instance?.GetPluginOptions();
            if (opts == null || !opts.GeneralOptions.ExclusiveExtract) return true;
            if (AllowNativeProbeInCurrentFlow.Value) return true;
            if (IsExclusiveControlSelected(ExclusiveControl.CatchAllAllow)) return true;

            // Block probe during library scan if UnconditionalBlock or CatchAllBlock or item already has MediaInfo
            if (IsExclusiveControlSelected(ExclusiveControl.UnconditionalBlock, ExclusiveControl.CatchAllBlock))
                return false;

            foreach (var arg in __args)
            {
                if (arg is BaseItem item)
                {
                    if (BlacklistHelper.IsExcluded(item, BlacklistCategory.MediaInfo)) return false;

                    if (Plugin.LibraryApi.HasMediaInfo(item) &&
                        IsExclusiveControlSelected(ExclusiveControl.IgnoreFileChange))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static void UnlockStrmSupportsPostfix(object[] __args, ref bool __result)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.MediaInfoExtractOptions;
            if (opts == null || !opts.EnableImageCapture) return;

            var item = __args?.Length > 0 ? __args[0] as BaseItem : null;
            if (item != null && item.IsShortcut && !BlacklistHelper.IsExcluded(item, BlacklistCategory.ImageCapture))
            {
                __result = true;
            }
        }

        private static void UnlockStrmFingerprintPostfix(object[] __args, ref bool __result)
        {
            var opts = Plugin.Instance?.GetPluginOptions()?.IntroSkipOptions;
            if (opts == null || !opts.UnlockIntroSkip) return;

            var item = __args?.Length > 0 ? __args[0] as BaseItem : null;
            if (item != null && item.IsShortcut && !BlacklistHelper.IsExcluded(item, BlacklistCategory.Fingerprint))
            {
                __result = true;
            }
        }
    }
}
