using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.ScheduledTask
{
    /// <summary>
    /// Pre-builds local Douban metadata cache & season tables in reverse date-added order,
    /// refreshes Douban + Rotten Tomatoes ratings within lookback window, and applies enabled fields.
    /// </summary>
    public class BuildDoubanCacheTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly ILibraryManager _libraryManager;

        public BuildDoubanCacheTask(ILibraryManager libraryManager) => _libraryManager = libraryManager;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("BuildDoubanCache - Scheduled Task Execute");
            var opts = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions;
            var doubanRoot = Plugin.DoubanApi.GetDoubanCacheRoot();
            if (string.IsNullOrWhiteSpace(doubanRoot))
            {
                _logger.Warn("BuildDoubanCache - MetadataCacheRootFolder is empty, aborted.");
                progress.Report(100.0);
                return;
            }

            Directory.CreateDirectory(doubanRoot);
            Plugin.DoubanApi.RebuildCacheDirectoryIndex();

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Movie), nameof(Series), nameof(Season) },
                Recursive = true,
                OrderBy = new (string, SortOrder)[] { (ItemSortBy.DateCreated, SortOrder.Descending) }
            }).Where(i => i.HasProviderId(MetadataProviders.Imdb) || i.ProviderIds.ContainsKey(DoubanApi.DoubanProviderKey)).ToList();

            var toBuild = new List<BaseItem>();
            var toRefreshRating = new List<BaseItem>();
            int alreadyBuilt = 0;

            foreach (var item in items)
            {
                item.ProviderIds.TryGetValue(DoubanApi.DoubanProviderKey, out var dId);
                item.ProviderIds.TryGetValue(MetadataProviders.Imdb.ToString(), out var imdbId);

                if (string.IsNullOrEmpty(dId) && Plugin.DoubanApi.IsNegativeCachedImdb(imdbId))
                {
                    alreadyBuilt++;
                    continue;
                }

                var dir = Plugin.DoubanApi.GetCachedSubjectDirectory(dId, imdbId);
                if (string.IsNullOrEmpty(dir))
                {
                    toBuild.Add(item);
                }
                else
                {
                    alreadyBuilt++;
                    var subjectJson = Path.Combine(dir, "subject.json");
                    var existing = Plugin.DoubanApi.LoadCachedMetadata(dId, imdbId);
                    if (Plugin.DoubanApi.ShouldRefreshRating(item, subjectJson, existing, opts.DoubanRatingUpdateLookbackDays))
                    {
                        toRefreshRating.Add(item);
                    }
                }
            }

            double denominator = Math.Max(1, items.Count + toRefreshRating.Count);
            int completed = alreadyBuilt;
            progress.Report(completed / denominator * 100.0);

            _logger.Info("BuildDoubanCache - Total={0}, Built={1}, ToBuild={2}, ToRefreshRating={3}",
                items.Count, alreadyBuilt, toBuild.Count, toRefreshRating.Count);

            var workQueue = toBuild.Concat(toRefreshRating).ToList();
            foreach (var item in workQueue)
            {
                if (cancellationToken.IsCancellationRequested) break;

                item.ProviderIds.TryGetValue(DoubanApi.DoubanProviderKey, out var dId);
                item.ProviderIds.TryGetValue(MetadataProviders.Imdb.ToString(), out var imdbId);

                var meta = await Plugin.DoubanApi.FetchAndCacheDoubanSubjectAsync(dId, imdbId, cancellationToken).ConfigureAwait(false);
                if (meta != null)
                {
                    if (opts.EnableDoubanAssistScraping)
                    {
                        Plugin.DoubanApi.ApplyDoubanMetadataToItem(item, meta);
                    }
                    completed++;
                    progress.Report(Math.Min(100.0, completed / denominator * 100.0));
                    _logger.Info("BuildDoubanCache - Retrieved {0}_{1} for {2}", meta.DoubanId, meta.ImdbId, item.Name);
                }

                // Single-thread built-in rate limit
                await Task.Delay(Math.Max(500, opts.DoubanRequestDelayMs), cancellationToken).ConfigureAwait(false);
            }

            progress.Report(100.0);
            _logger.Info("BuildDoubanCache - Complete");
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantBuildDoubanCacheTask";
        public string Description => "单线程限流预构建豆瓣元数据缓存、季表及更新豆瓣/烂番茄评分";
        public string Name => "Build Douban Metadata Cache";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
