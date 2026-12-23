using HarmonyLib;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.Linq;

namespace EmbyAssistant.Mod
{
    public class PatchManager
    {
        private readonly Harmony _harmony;
        private readonly ILogger _logger;

        public EnhanceChineseSearchMod ChineseSearchMod { get; }
        public NetworkProxyMod NetworkProxyMod { get; }
        public ExclusiveExtractMod ExclusiveExtractMod { get; }
        public MetadataEnhanceMod MetadataEnhanceMod { get; }
        public MultiVersionMod MultiVersionMod { get; }
        public NotificationEnhanceMod NotificationEnhanceMod { get; }
        public ExperienceEnhanceMod ExperienceEnhanceMod { get; }

        public IReadOnlyList<PatchBase> AllPatches { get; }

        public PatchManager()
        {
            _logger = Plugin.Instance.Logger;
            _harmony = new Harmony("com.embyassistant.pro");

            ChineseSearchMod = new EnhanceChineseSearchMod(_harmony);
            NetworkProxyMod = new NetworkProxyMod(_harmony);
            ExclusiveExtractMod = new ExclusiveExtractMod(_harmony);
            MetadataEnhanceMod = new MetadataEnhanceMod(_harmony);
            MultiVersionMod = new MultiVersionMod(_harmony);
            NotificationEnhanceMod = new NotificationEnhanceMod(_harmony);
            ExperienceEnhanceMod = new ExperienceEnhanceMod(_harmony);

            AllPatches = new PatchBase[]
            {
                ChineseSearchMod,
                NetworkProxyMod,
                ExclusiveExtractMod,
                MetadataEnhanceMod,
                MultiVersionMod,
                NotificationEnhanceMod,
                ExperienceEnhanceMod
            };

            foreach (var patch in AllPatches)
            {
                patch.Initialize();
            }

            SyncWithOptions();
        }

        public void SyncWithOptions()
        {
            var opts = Plugin.Instance.GetPluginOptions();

            Toggle(ChineseSearchMod,
                opts.SearchOptions.EnhanceChineseSearch ||
                opts.SearchOptions.BlockSearchRecommendations ||
                opts.SearchOptions.SearchTermConversion != Options.SearchTermConversionMode.None);

            Toggle(NetworkProxyMod,
                opts.NetworkOptions.EnableProxyServer ||
                !string.IsNullOrWhiteSpace(opts.NetworkOptions.CustomLocalDiscoveryAddress) ||
                opts.MetadataEnhanceOptions.EnableAutomaticDecompression);

            Toggle(ExclusiveExtractMod,
                opts.GeneralOptions.ExclusiveExtract ||
                opts.MediaInfoExtractOptions.EnableImageCapture ||
                opts.IntroSkipOptions.UnlockIntroSkip);

            Toggle(MetadataEnhanceMod,
                opts.MetadataEnhanceOptions.EnableFallbackLanguages ||
                opts.MetadataEnhanceOptions.DefaultTmdbOnNewLibrary ||
                opts.MetadataEnhanceOptions.DistinguishSimplifiedTraditionalImages ||
                opts.MetadataEnhanceOptions.EnableAltMovieDb ||
                opts.MetadataEnhanceOptions.EnableChineseSortName ||
                opts.MetadataEnhanceOptions.LocalTmdbMode != Options.LocalTmdbCacheMode.Off ||
                opts.MetadataEnhanceOptions.EnableDoubanAssistScraping);

            Toggle(MultiVersionMod,
                opts.ExperienceEnhanceOptions.SeparateProgressPerLibrary ||
                opts.ExperienceEnhanceOptions.BeautifyMultiVersionMode != Options.ExperienceEnhanceOptions.MultiVersionDisplayMode.None ||
                opts.ExperienceEnhanceOptions.SortMultiVersionByQuality ||
                opts.ExperienceEnhanceOptions.SameDirectoryMovieMergeLimit > 8 ||
                opts.ExperienceEnhanceOptions.OptimizeOpenSubtitlesForStrm);

            Toggle(NotificationEnhanceMod,
                opts.ExperienceEnhanceOptions.EnableCollectionChangeNotification ||
                opts.ExperienceEnhanceOptions.EnableMetadataUpdateNotification ||
                opts.ExperienceEnhanceOptions.EnableImageUpdateNotification ||
                opts.ExperienceEnhanceOptions.EnableDeepDeleteNotification);

            Toggle(ExperienceEnhanceMod,
                opts.ExperienceEnhanceOptions.ShowTotalEpisodeCount ||
                opts.ExperienceEnhanceOptions.EnableCustomDisplayOrder ||
                opts.ExperienceEnhanceOptions.ReverseSeasonEpisodeOrder ||
                opts.ExperienceEnhanceOptions.IncludeSeasonCollectionsOnSeries ||
                opts.ExperienceEnhanceOptions.ForceSeasonEpisodeDisplayStyle != Options.ExperienceEnhanceOptions.SeasonEpisodeStyleOption.None ||
                opts.ExperienceEnhanceOptions.ShowLibraryItemCountBadges ||
                opts.ExperienceEnhanceOptions.SortServerLogsNewestFirst ||
                opts.ExperienceEnhanceOptions.EnableAutoEpisodeTitle);

            _logger.Info("PatchManager status: {0}/{1} modules active.",
                AllPatches.Count(p => p.IsPatched), AllPatches.Count);
        }

        private static void Toggle(PatchBase mod, bool shouldEnable)
        {
            if (shouldEnable) mod.Apply();
            else mod.Revert();
        }

        public string GetSummaryText()
        {
            var active = AllPatches.Count(p => p.IsPatched);
            var supported = AllPatches.Count(p => p.IsSupported);
            var indexed = Plugin.ChineseSearchIndex?.IndexedCount ?? 0;
            var searchInfo = Plugin.Instance.GetPluginOptions().SearchOptions.EnhanceChineseSearch
                ? $" | 中文拼音索引：{indexed} 项"
                : string.Empty;
            return $"Emby {Plugin.Instance.ApplicationHost.ApplicationVersion} | 运行时增强模块：{active} 已激活 / {supported} 可用{searchInfo}";
        }
    }
}
