using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.Common
{
    public class FingerprintApi
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IFileSystem _fileSystem;
        private readonly IItemRepository _itemRepository;
        private readonly ILogger _logger;

        private readonly object _audioFingerprintManager;
        private readonly MethodInfo _createTitleFingerprint;
        private readonly MethodInfo _getAllFingerprintFilesForSeason;
        private readonly MethodInfo _updateSequencesForSeason;
        private readonly FieldInfo _timeoutMs;

        public static List<string> LibraryPathsInScope = new List<string>();

        public FingerprintApi(ILibraryManager libraryManager, IFileSystem fileSystem,
            IApplicationPaths applicationPaths, IFfmpegManager ffmpegManager, IMediaEncoder mediaEncoder,
            IMediaMountManager mediaMountManager, IJsonSerializer jsonSerializer, IItemRepository itemRepository,
            IServerApplicationHost serverApplicationHost)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _fileSystem = fileSystem;
            _itemRepository = itemRepository;

            UpdateLibraryPathsInScope();

            try
            {
                var embyProviders = Assembly.Load("Emby.Providers");
                var afmType = embyProviders.GetType("Emby.Providers.Markers.AudioFingerprintManager");
                var ctor = afmType?.GetConstructor(BindingFlags.Public | BindingFlags.Instance, null,
                    new[]
                    {
                        typeof(IFileSystem), typeof(ILogger), typeof(IApplicationPaths), typeof(IFfmpegManager),
                        typeof(IMediaEncoder), typeof(IMediaMountManager), typeof(IJsonSerializer),
                        typeof(IServerApplicationHost)
                    }, null);
                _audioFingerprintManager = ctor?.Invoke(new object[]
                {
                    fileSystem, _logger, applicationPaths, ffmpegManager, mediaEncoder, mediaMountManager,
                    jsonSerializer, serverApplicationHost
                });
                _createTitleFingerprint = afmType?.GetMethod("CreateTitleFingerprint",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { typeof(Episode), typeof(LibraryOptions), typeof(IDirectoryService), typeof(CancellationToken) }, null);
                _getAllFingerprintFilesForSeason = afmType?.GetMethod("GetAllFingerprintFilesForSeason", BindingFlags.Public | BindingFlags.Instance);
                _updateSequencesForSeason = afmType?.GetMethod("UpdateSequencesForSeason", BindingFlags.Public | BindingFlags.Instance);
                _timeoutMs = afmType?.GetField("TimeoutMs", BindingFlags.NonPublic | BindingFlags.Instance);

                PatchTimeout(Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount);
            }
            catch (Exception e)
            {
                _logger.Warn("FingerprintApi init warning: {0}", e.Message);
            }
        }

        public Task<Tuple<string, bool>> CreateTitleFingerprint(Episode item, IDirectoryService directoryService, CancellationToken cancellationToken)
        {
            if (_audioFingerprintManager == null || _createTitleFingerprint == null)
                return Task.FromResult(Tuple.Create<string, bool>(null, false));

            var libraryOptions = _libraryManager.GetLibraryOptions(item);
            return (Task<Tuple<string, bool>>)_createTitleFingerprint.Invoke(_audioFingerprintManager,
                new object[] { item, libraryOptions, directoryService, cancellationToken });
        }

        public Task<Tuple<string, bool>> CreateTitleFingerprint(Episode item, CancellationToken cancellationToken) =>
            CreateTitleFingerprint(item, new DirectoryService(_logger, _fileSystem), cancellationToken);

        public void PatchTimeout(int maxConcurrentCount)
        {
            if (_audioFingerprintManager == null || _timeoutMs == null) return;
            var newTimeout = Math.Max(1, maxConcurrentCount) * (int)TimeSpan.FromMinutes(10.0).TotalMilliseconds;
            _timeoutMs.SetValue(_audioFingerprintManager, newTimeout);
        }

        public bool IsLibraryInScope(BaseItem item) =>
            !string.IsNullOrEmpty(item?.Path) &&
            LibraryPathsInScope.Any(l => item.Path.StartsWith(l, StringComparison.OrdinalIgnoreCase));

        public void UpdateLibraryPathsInScope()
        {
            var validLibraryIds = GetValidLibraryIds(Plugin.Instance.GetPluginOptions().IntroSkipOptions.MarkerEnabledLibraryScope);
            var libraries = _libraryManager.GetVirtualFolders()
                .Where(f => f.LibraryOptions.EnableMarkerDetection &&
                            (f.CollectionType == CollectionType.TvShows.ToString() || f.CollectionType is null) &&
                            (!validLibraryIds.Any() || validLibraryIds.All(id => id == "-1") || validLibraryIds.Contains(f.Id)))
                .ToList();

            LibraryPathsInScope = libraries.SelectMany(l => l.Locations)
                .Select(ls => ls.EndsWith(Path.DirectorySeparatorChar.ToString()) ? ls : ls + Path.DirectorySeparatorChar)
                .ToList();
        }

        /// <summary>
        /// Applies per-library custom fingerprint duration (or falls back to default minutes).
        /// </summary>
        public void UpdateLibraryIntroDetectionFingerprintLength()
        {
            var defaultMinutes = Plugin.Instance.GetPluginOptions().IntroSkipOptions.IntroDetectionFingerprintMinutes;
            var libraries = _libraryManager.GetVirtualFolders()
                .Where(f => f.CollectionType == CollectionType.TvShows.ToString() || f.CollectionType is null)
                .ToList();

            foreach (var library in libraries)
            {
                var targetMinutes = GetFingerprintMinutesForLibrary(library.ItemId, library.Name, defaultMinutes);
                var options = library.LibraryOptions;
                if (options.IntroDetectionFingerprintLength != targetMinutes && long.TryParse(library.ItemId, out var itemId))
                {
                    options.IntroDetectionFingerprintLength = targetMinutes;
                    CollectionFolder.SaveLibraryOptions(itemId, options);
                    _logger.Info("FingerprintApi - Set library '{0}' intro fingerprint duration to {1} min", library.Name, targetMinutes);
                }
            }
        }

        public int GetLibraryFingerprintMinutes(BaseItem item)
        {
            var defaultMinutes = Plugin.Instance.GetPluginOptions().IntroSkipOptions.IntroDetectionFingerprintMinutes;
            var libOpts = _libraryManager.GetLibraryOptions(item);
            if (libOpts != null && libOpts.IntroDetectionFingerprintLength >= 2 && libOpts.IntroDetectionFingerprintLength <= 20)
                return libOpts.IntroDetectionFingerprintLength;
            return defaultMinutes;
        }

        public bool IsExtractNeeded(BaseItem item) =>
            item != null &&
            !BlacklistHelper.IsExcluded(item, BlacklistCategory.Fingerprint) &&
            !Plugin.ChapterApi.HasIntro(item) &&
            string.IsNullOrEmpty(_itemRepository.GetIntroDetectionFailureResult(item.InternalId));

        public List<Episode> FetchFingerprintQueueItems(List<BaseItem> items)
        {
            var enableCapture = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableImageCapture;
            return items.OfType<Episode>()
                .Where(e => IsLibraryInScope(e) && !BlacklistHelper.IsExcluded(e, BlacklistCategory.Fingerprint))
                .GroupBy(e => e.InternalId).Select(g => g.First())
                .Where(e => Plugin.LibraryApi.IsExtractNeeded(e, enableCapture) || IsExtractNeeded(e))
                .ToList();
        }

        public List<Episode> FetchIntroPreExtractTaskItems()
        {
            var q = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                Recursive = true,
                GroupByPresentationUniqueKey = false,
                HasPath = true,
                HasAudioStream = false
            };
            if (LibraryPathsInScope.Any()) q.PathStartsWithAny = LibraryPathsInScope.ToArray();

            return _libraryManager.GetItemList(q).OfType<Episode>()
                .Where(e => !BlacklistHelper.IsExcluded(e, BlacklistCategory.Fingerprint))
                .ToList();
        }

        public List<Episode> FetchIntroFingerprintTaskItems()
        {
            var q = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                Recursive = true,
                GroupByPresentationUniqueKey = false,
                WithoutChapterMarkers = new[] { MarkerType.IntroStart },
                HasIntroDetectionFailure = false,
                HasAudioStream = true
            };
            if (LibraryPathsInScope.Any()) q.PathStartsWithAny = LibraryPathsInScope.ToArray();

            return _libraryManager.GetItemList(q).OfType<Episode>()
                .Where(e => !BlacklistHelper.IsExcluded(e, BlacklistCategory.Fingerprint))
                .Where(e => e.RunTimeTicks.HasValue &&
                            e.RunTimeTicks.Value >= TimeSpan.FromMinutes(GetLibraryFingerprintMinutes(e)).Ticks)
                .ToList();
        }

        /// <summary>
        /// Updates intro markers for all episodes in a season.
        /// When EnableParallelFingerprint is enabled, maximizes CPU utilization with Parallel.ForEach.
        /// </summary>
        public async Task UpdateIntroMarkerForSeason(Season season, CancellationToken cancellationToken,
            IProgress<double> progress = null)
        {
            if (_audioFingerprintManager == null || _getAllFingerprintFilesForSeason == null || _updateSequencesForSeason == null)
                return;

            var minutes = GetLibraryFingerprintMinutes(season);
            var libraryOptions = _libraryManager.GetLibraryOptions(season);
            var directoryService = new DirectoryService(_logger, _fileSystem);

            var q = new InternalItemsQuery
            {
                GroupByPresentationUniqueKey = false,
                EnableTotalRecordCount = false,
                MinRunTimeTicks = TimeSpan.FromMinutes(minutes).Ticks,
                HasIntroDetectionFailure = false,
                HasAudioStream = true
            };

            var allEpisodes = season.GetEpisodes(q).Items.OfType<Episode>()
                .Where(e => !BlacklistHelper.IsExcluded(e, BlacklistCategory.Fingerprint)).ToArray();

            q.WithoutChapterMarkers = new[] { MarkerType.IntroStart };
            var episodesWithoutMarkers = season.GetEpisodes(q).Items.OfType<Episode>()
                .Where(e => !BlacklistHelper.IsExcluded(e, BlacklistCategory.Fingerprint)).ToList();

            if (episodesWithoutMarkers.Count == 0 || allEpisodes.Length < 2)
            {
                progress?.Report(1.0);
                return;
            }

            var seasonFpInfo = await ((Task<object>)_getAllFingerprintFilesForSeason.Invoke(_audioFingerprintManager,
                new object[] { season, allEpisodes, libraryOptions, directoryService, cancellationToken })).ConfigureAwait(false);

            double total = episodesWithoutMarkers.Count;
            int done = 0;

            bool useParallel = Plugin.Instance.GetPluginOptions().IntroSkipOptions.EnableParallelFingerprint;
            if (useParallel && episodesWithoutMarkers.Count > 1)
            {
                var parallelOpts = new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount)
                };

                await Task.Run(() =>
                {
                    Parallel.ForEach(episodesWithoutMarkers, parallelOpts, episode =>
                    {
                        _updateSequencesForSeason.Invoke(_audioFingerprintManager,
                            new[] { season, seasonFpInfo, episode, libraryOptions, directoryService });
                        var c = Interlocked.Increment(ref done);
                        progress?.Report(c / total);
                    });
                }, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                foreach (var episode in episodesWithoutMarkers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _updateSequencesForSeason.Invoke(_audioFingerprintManager,
                        new[] { season, seasonFpInfo, episode, libraryOptions, directoryService });
                    done++;
                    progress?.Report(done / total);
                }
            }

            progress?.Report(1.0);
        }
    }
}
