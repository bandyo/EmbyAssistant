using EmbyAssistant.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.Providers
{
    /// <summary>
    /// Emby metadata provider ("Unified IntroDb") that scrapes intro & credits timestamps
    /// from theintrodb.org, introdb.app, and skipdb.tv for both Episodes and Movies.
    /// </summary>
    public class UnifiedIntroDbProvider : ICustomMetadataProvider<Episode>, ICustomMetadataProvider<Movie>, IHasOrder
    {
        private readonly ILogger _logger = Plugin.Instance?.Logger;

        public string Name => "Unified IntroDb";

        // Run after TMDB/TVDB so ProviderIds (Tmdb / Imdb) are already populated
        public int Order => 100;

        public Task<ItemUpdateType> FetchAsync(MetadataResult<Episode> itemResult, MetadataRefreshOptions options,
            LibraryOptions libraryOptions, CancellationToken cancellationToken) =>
            FetchCoreAsync(itemResult?.Item, options, cancellationToken);

        public Task<ItemUpdateType> FetchAsync(MetadataResult<Movie> itemResult, MetadataRefreshOptions options,
            LibraryOptions libraryOptions, CancellationToken cancellationToken) =>
            FetchCoreAsync(itemResult?.Item, options, cancellationToken);

        private async Task<ItemUpdateType> FetchCoreAsync(BaseItem item, MetadataRefreshOptions options, CancellationToken ct)
        {
            if (item == null || Plugin.Instance == null || Plugin.IntroDbApi == null)
                return ItemUpdateType.None;

            var introOpts = Plugin.Instance.GetPluginOptions().IntroSkipOptions;
            if (!introOpts.EnableUnifiedIntroDb)
                return ItemUpdateType.None;

            // By default, only trigger on manual refresh unless UnifiedIntroDbAutoScrape is enabled
            bool isManualRefresh = options != null &&
                                   (options.MetadataRefreshMode == MetadataRefreshMode.FullRefresh ||
                                    options.ReplaceAllMetadata);
            if (!isManualRefresh && !introOpts.UnifiedIntroDbAutoScrape)
                return ItemUpdateType.None;

            if (!options.ReplaceAllMetadata && Plugin.ChapterApi.HasIntro(item))
                return ItemUpdateType.None;

            var segments = await Plugin.IntroDbApi.FetchSegmentsAsync(item, ct).ConfigureAwait(false);
            if (segments == null || !segments.HasAnyMarker)
                return ItemUpdateType.None;

            long? introStart = segments.IntroStartSeconds.HasValue
                ? (long)(segments.IntroStartSeconds.Value * TimeSpan.TicksPerSecond)
                : (long?)null;
            long? introEnd = segments.IntroEndSeconds.HasValue
                ? (long)(segments.IntroEndSeconds.Value * TimeSpan.TicksPerSecond)
                : (long?)null;
            long? creditsStart = segments.CreditsStartSeconds.HasValue
                ? (long)(segments.CreditsStartSeconds.Value * TimeSpan.TicksPerSecond)
                : (long?)null;

            Plugin.ChapterApi.SaveIntroDbMarkers(item, introStart, introEnd, creditsStart);
            _logger?.Info("UnifiedIntroDb - Saved markers ({0}) for {1}: intro={2}s-{3}s, credits={4}s",
                segments.Source, item.Name, segments.IntroStartSeconds, segments.IntroEndSeconds, segments.CreditsStartSeconds);

            return ItemUpdateType.MetadataDownload;
        }
    }
}
