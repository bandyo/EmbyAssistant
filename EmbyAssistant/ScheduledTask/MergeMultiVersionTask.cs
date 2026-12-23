using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Common.CommonUtility;
using static EmbyAssistant.Options.ExperienceEnhanceOptions;

namespace EmbyAssistant.ScheduledTask
{
    public class TriggerMergeMovieTask : ILibraryPostScanTask
    {
        private readonly MergeMultiVersionTask _task;
        public TriggerMergeMovieTask(MergeMultiVersionTask task) => _task = task;

        public Task Run(IProgress<double> progress, CancellationToken cancellationToken) =>
            Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.MergeMultiVersion
                ? _task.Execute(cancellationToken, progress)
                : Task.CompletedTask;
    }

    public class MergeMultiVersionTask : IScheduledTask, IConfigurableScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;

        private static readonly HashSet<string> ProviderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tmdb", "imdb", "tvdb" };
        public static readonly AsyncLocal<CollectionFolder> CurrentScanLibrary = new AsyncLocal<CollectionFolder>();

        public MergeMultiVersionTask(ILibraryManager libraryManager, IProviderManager providerManager)
        {
            _libraryManager = libraryManager;
            _providerManager = providerManager;
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("MergeMultiVersion - Scheduled Task Execute");
            var currentScan = CurrentScanLibrary.Value;
            CurrentScanLibrary.Value = null;

            var opts = Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions;

            // 1) Cross-library Series grouping if enabled
            if (opts.MergeSeriesPreference == MergeSeriesScopeOption.GlobalScope)
            {
                var seriesLibs = Plugin.LibraryApi.GetSeriesLibraries()
                    .Where(l => l.GetLibraryOptions().EnableAutomaticSeriesGrouping)
                    .Select(l => l.InternalId).ToArray();
                if (seriesLibs.Length > 0)
                {
                    await MergeDuplicateSeriesAsync(seriesLibs, cancellationToken).ConfigureAwait(false);
                }
            }
            progress.Report(35.0);

            // 2) Movie multi-version merge (SameDirectory / LibraryScope / GlobalScope)
            var movieGroups = PrepareMovieLibraryGroups(opts.MergeMoviesPreference, currentScan);
            for (int i = 0; i < movieGroups.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExecuteMergeMovies(movieGroups[i], opts.MergeMoviesPreference == MergeMoviesScopeOption.SameDirectory);
                progress.Report(35.0 + 65.0 * (i + 1) / Math.Max(1, movieGroups.Length));
            }

            progress.Report(100.0);
            _logger.Info("MergeMultiVersion - Complete");
        }

        private long[][] PrepareMovieLibraryGroups(MergeMoviesScopeOption pref, CollectionFolder currentScan)
        {
            if (pref != MergeMoviesScopeOption.GlobalScope && currentScan != null)
                return new[] { new[] { currentScan.InternalId } };

            var libs = Plugin.LibraryApi.GetMovieLibraries();
            if (!libs.Any()) return Array.Empty<long[]>();

            var ids = libs.Select(l => l.InternalId).ToArray();
            return pref == MergeMoviesScopeOption.GlobalScope
                ? new[] { ids }
                : ids.Select(id => new[] { id }).ToArray();
        }

        private async Task MergeDuplicateSeriesAsync(long[] parentIds, CancellationToken ct)
        {
            var allSeries = _libraryManager.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                ParentIds = parentIds,
                IncludeItemTypes = new[] { nameof(Series) },
                HasAnyProviderId = new[] { MetadataProviders.Tmdb.ToString(), MetadataProviders.Imdb.ToString(), MetadataProviders.Tvdb.ToString() }
            }).ToList();

            var dupSeries = allSeries
                .SelectMany(item => item.ProviderIds.Where(kvp => ProviderKeys.Contains(kvp.Key))
                    .Select(kvp => new { kvp.Key, kvp.Value, item }))
                .GroupBy(x => new { x.Key, x.Value })
                .Where(g => g.Select(x => x.item.PresentationUniqueKey).Distinct().Count() > 1)
                .SelectMany(g => g.Select(x => x.item))
                .GroupBy(i => i.InternalId).Select(g => g.First()).ToList();

            var refreshOpts = Plugin.MetadataApi.GetMetadataValidationRefreshOptions();
            foreach (var series in dupSeries)
            {
                ct.ThrowIfCancellationRequested();
                await _providerManager.RefreshFullItem(series, refreshOpts, ct).ConfigureAwait(false);
            }
        }

        private void ExecuteMergeMovies(long[] parents, bool sameDirectoryOnly)
        {
            var allMovies = _libraryManager.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                ParentIds = parents,
                IncludeItemTypes = new[] { nameof(Movie) },
                HasAnyProviderId = new[] { MetadataProviders.Tmdb.ToString(), MetadataProviders.Imdb.ToString(), MetadataProviders.Tvdb.ToString() }
            }).Cast<Movie>().ToList();

            var dupGroups = allMovies
                .SelectMany(item => item.ProviderIds.Where(kvp => ProviderKeys.Contains(kvp.Key))
                    .Select(kvp => new
                    {
                        kvp.Key,
                        kvp.Value,
                        Folder = sameDirectoryOnly ? (item.ContainingFolderPath ?? string.Empty).ToLowerInvariant() : string.Empty,
                        item
                    }))
                .GroupBy(x => new { x.Key, x.Value, x.Folder })
                .Where(g =>
                {
                    var list = g.Select(x => x.item).ToList();
                    if (list.Count < 2) return false;
                    var altCount = list.Sum(m => m.GetAlternateVersionIds().Count(id => list.Any(i => i.InternalId == id)));
                    return list.Count != 1 + altCount / list.Count;
                }).ToList();

            if (!dupGroups.Any()) return;

            var parentMap = new Dictionary<long, long>();
            foreach (var g in dupGroups)
            {
                long rootId = -1;
                foreach (var entry in g)
                {
                    var id = entry.item.InternalId;
                    if (!parentMap.ContainsKey(id)) parentMap[id] = id;
                    if (rootId == -1) rootId = id;
                    else Union(rootId, id, parentMap);
                }
            }

            var movieByRoot = dupGroups.SelectMany(g => g)
                .GroupBy(e => Find(e.item.InternalId, parentMap))
                .ToDictionary(g => g.Key, g => g.Select(x => x.item).GroupBy(m => m.InternalId).Select(m => m.First()).OfType<BaseItem>().ToArray());

            foreach (var kvp in movieByRoot)
            {
                if (kvp.Value.Length > 1)
                {
                    _libraryManager.MergeItems(kvp.Value);
                    _logger.Info("MergeMultiVersion - Merged {0} movie versions ({1})", kvp.Value.Length, kvp.Value[0].Name);
                }
            }
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantMergeMultiVersionTask";
        public string Description => "按偏好（同目录/各库内/跨库全局）自动合并电影与剧集多版本";
        public string Name => "Merge Multi Versions";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
        public bool IsHidden => false;
        public bool IsEnabled => true;
        public bool IsLogged => true;
    }
}
