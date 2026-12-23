using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Options.GeneralOptions;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.Common
{
    public static class QueueManager
    {
        private static readonly ILogger Logger;
        private static DateTime _mediaInfoLastRun = DateTime.MinValue;
        private static DateTime _introSkipLastRun = DateTime.MinValue;
        private static DateTime _fingerprintLastRun = DateTime.MinValue;
        private static DateTime _episodeRefreshLastRun = DateTime.MinValue;
        private static readonly TimeSpan ThrottleInterval = TimeSpan.FromSeconds(30);
        private static readonly Random Random = new Random();
        private static int _currentMasterMax;
        private static int _currentTier2Max;

        public static CancellationTokenSource MediaInfoTokenSource;
        public static CancellationTokenSource IntroSkipTokenSource;
        public static CancellationTokenSource FingerprintTokenSource;
        public static CancellationTokenSource EpisodeRefreshTokenSource;
        public static SemaphoreSlim MasterSemaphore;
        public static SemaphoreSlim Tier2Semaphore;

        public static ConcurrentQueue<BaseItem> MediaInfoExtractItemQueue = new ConcurrentQueue<BaseItem>();
        public static ConcurrentQueue<Episode> IntroSkipItemQueue = new ConcurrentQueue<Episode>();
        public static ConcurrentQueue<BaseItem> FingerprintItemQueue = new ConcurrentQueue<BaseItem>();
        public static ConcurrentQueue<Episode> EpisodeRefreshItemQueue = new ConcurrentQueue<Episode>();

        public static Task MediaInfoProcessTask;
        public static Task FingerprintProcessTask;
        public static Task EpisodeRefreshProcessTask;

        public static bool IsMediaInfoProcessTaskRunning { get; private set; }
        public static bool IsEpisodeRefreshProcessTaskRunning { get; private set; }

        static QueueManager()
        {
            Logger = Plugin.Instance.Logger;
            _currentMasterMax = Math.Max(1, Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount);
            _currentTier2Max = Math.Max(1, Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount);
            MasterSemaphore = new SemaphoreSlim(_currentMasterMax);
            Tier2Semaphore = new SemaphoreSlim(_currentTier2Max);
        }

        public static void Initialize()
        {
            if (MediaInfoProcessTask == null)
            {
                MediaInfoExtractItemQueue.Clear();
                MediaInfoProcessTask = MediaInfo_ProcessItemQueueAsync()
                    .ContinueWith(_ => MediaInfoProcessTask = null, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            if (FingerprintProcessTask == null)
            {
                FingerprintItemQueue.Clear();
                FingerprintProcessTask = Fingerprint_ProcessItemQueueAsync()
                    .ContinueWith(_ => FingerprintProcessTask = null, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            if (EpisodeRefreshProcessTask == null)
            {
                EpisodeRefreshItemQueue.Clear();
                EpisodeRefreshProcessTask = EpisodeRefresh_ProcessItemQueueAsync()
                    .ContinueWith(_ => EpisodeRefreshProcessTask = null, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        public static void UpdateMasterSemaphore(int maxConcurrent)
        {
            maxConcurrent = Math.Max(1, maxConcurrent);
            if (_currentMasterMax != maxConcurrent)
            {
                _currentMasterMax = maxConcurrent;
                var old = MasterSemaphore;
                MasterSemaphore = new SemaphoreSlim(maxConcurrent);
                old.Dispose();
            }
        }

        public static void UpdateTier2Semaphore(int maxConcurrent)
        {
            maxConcurrent = Math.Max(1, maxConcurrent);
            if (_currentTier2Max != maxConcurrent)
            {
                _currentTier2Max = maxConcurrent;
                var old = Tier2Semaphore;
                Tier2Semaphore = new SemaphoreSlim(maxConcurrent);
                old.Dispose();
            }
        }

        public static async Task MediaInfo_ProcessItemQueueAsync()
        {
            Logger.Info("QueueManager - MediaInfo queue started");
            MediaInfoTokenSource = new CancellationTokenSource();
            var ct = MediaInfoTokenSource.Token;
            var dequeueItems = new List<BaseItem>();
            var deferredItems = new List<BaseItem>();
            var tasks = new List<Task>();

            while (!ct.IsCancellationRequested)
            {
                var remaining = ThrottleInterval - (DateTime.UtcNow - _mediaInfoLastRun);
                if (remaining > TimeSpan.Zero)
                {
                    try { await Task.Delay(remaining, ct).ConfigureAwait(false); }
                    catch { break; }
                }

                if (!MediaInfoExtractItemQueue.IsEmpty)
                {
                    var maxConcurrent = Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount;
                    var queueCount = MediaInfoExtractItemQueue.Count;
                    dequeueItems.Clear();
                    deferredItems.Clear();

                    while (MediaInfoExtractItemQueue.TryDequeue(out var item))
                    {
                        var progress = item.GetTopParent()?.GetRefreshProgress();
                        if (queueCount < maxConcurrent && progress.HasValue)
                            deferredItems.Add(item);
                        else
                            dequeueItems.Add(item);
                    }

                    var dedup = dequeueItems.GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
                    var mediaItems = Plugin.LibraryApi.FetchExtractQueueItems(dedup);

                    if (mediaItems.Count > 0)
                    {
                        var cooldown = maxConcurrent == 1 ? Plugin.Instance.GetPluginOptions().GeneralOptions.CooldownDurationSeconds : (int?)null;
                        IsMediaInfoProcessTaskRunning = true;

                        foreach (var item in mediaItems)
                        {
                            var taskItem = item;
                            try { await MasterSemaphore.WaitAsync(ct).ConfigureAwait(false); }
                            catch { break; }

                            if (ct.IsCancellationRequested) { MasterSemaphore.Release(); break; }

                            tasks.Add(Task.Run(async () =>
                            {
                                bool? result = null;
                                try
                                {
                                    result = await Plugin.LibraryApi.OrchestrateMediaInfoProcessAsync(taskItem, "MediaInfo Catchup", ct).ConfigureAwait(false);
                                    if (result.HasValue && IsCatchupTaskSelected(CatchupTask.IntroSkip) &&
                                        taskItem is Episode ep && Plugin.PlaySessionMonitor.IsLibraryInScope(ep))
                                    {
                                        IntroSkipItemQueue.Enqueue(ep);
                                    }
                                }
                                catch (Exception ex) when (!(ex is OperationCanceledException))
                                {
                                    Logger.Error("MediaInfo Catchup failed for {0}: {1}", taskItem.Path, ex.Message);
                                }
                                finally
                                {
                                    if (result is true && cooldown.HasValue && cooldown.Value > 0)
                                    {
                                        try { await Task.Delay(cooldown.Value * 1000, ct).ConfigureAwait(false); } catch { }
                                    }
                                    MasterSemaphore.Release();
                                }
                            }, ct));
                        }

                        await Task.WhenAll(tasks).ConfigureAwait(false);
                        tasks.Clear();
                        IsMediaInfoProcessTaskRunning = false;
                    }
                }

                foreach (var d in deferredItems) MediaInfoExtractItemQueue.Enqueue(d);
                _mediaInfoLastRun = DateTime.UtcNow;
            }
        }

        public static async Task Fingerprint_ProcessItemQueueAsync()
        {
            Logger.Info("QueueManager - Fingerprint queue started");
            FingerprintTokenSource = new CancellationTokenSource();
            var ct = FingerprintTokenSource.Token;
            var dequeueItems = new List<BaseItem>();

            while (!ct.IsCancellationRequested)
            {
                var remaining = ThrottleInterval - (DateTime.UtcNow - _fingerprintLastRun);
                if (remaining > TimeSpan.Zero)
                {
                    try { await Task.Delay(remaining, ct).ConfigureAwait(false); }
                    catch { break; }
                }

                if (!FingerprintItemQueue.IsEmpty)
                {
                    dequeueItems.Clear();
                    while (FingerprintItemQueue.TryDequeue(out var item)) dequeueItems.Add(item);

                    var episodes = Plugin.FingerprintApi.FetchFingerprintQueueItems(dequeueItems);
                    if (episodes.Count > 0)
                    {
                        var enableCapture = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableImageCapture;
                        var grouped = episodes.Where(e => e.Season != null).GroupBy(e => e.Season).ToList();
                        var seasonTasks = new List<Task>();
                        IsMediaInfoProcessTaskRunning = true;

                        foreach (var group in grouped)
                        {
                            var season = group.Key;
                            var epTasks = new List<Task>();

                            foreach (var ep in group)
                            {
                                var taskEp = ep;
                                try { await MasterSemaphore.WaitAsync(ct).ConfigureAwait(false); }
                                catch { break; }

                                epTasks.Add(Task.Run(async () =>
                                {
                                    try
                                    {
                                        if (Plugin.LibraryApi.IsExtractNeeded(taskEp, enableCapture))
                                        {
                                            await Plugin.LibraryApi.OrchestrateMediaInfoProcessAsync(taskEp, "Fingerprint Catchup", ct).ConfigureAwait(false);
                                        }
                                        await Plugin.FingerprintApi.CreateTitleFingerprint(taskEp, ct).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (!(ex is OperationCanceledException))
                                    {
                                        Logger.Error("Fingerprint Catchup failed for {0}: {1}", taskEp.Path, ex.Message);
                                    }
                                    finally
                                    {
                                        MasterSemaphore.Release();
                                    }
                                }, ct));
                            }

                            seasonTasks.Add(Task.Run(async () =>
                            {
                                await Task.WhenAll(epTasks).ConfigureAwait(false);
                                try { await Tier2Semaphore.WaitAsync(ct).ConfigureAwait(false); }
                                catch { return; }
                                try
                                {
                                    await Plugin.FingerprintApi.UpdateIntroMarkerForSeason(season, ct).ConfigureAwait(false);
                                }
                                catch (Exception ex) when (!(ex is OperationCanceledException))
                                {
                                    Logger.Error("Fingerprint season update failed for {0}: {1}", season.Name, ex.Message);
                                }
                                finally
                                {
                                    Tier2Semaphore.Release();
                                }
                            }, ct));
                        }

                        await Task.WhenAll(seasonTasks).ConfigureAwait(false);
                        IsMediaInfoProcessTaskRunning = false;
                    }
                }

                _fingerprintLastRun = DateTime.UtcNow;
            }
        }

        public static async Task IntroSkip_ProcessItemQueueAsync()
        {
            IntroSkipTokenSource = new CancellationTokenSource();
            var ct = IntroSkipTokenSource.Token;
            var batch = new List<Episode>();

            while (!ct.IsCancellationRequested)
            {
                var remaining = ThrottleInterval - (DateTime.UtcNow - _introSkipLastRun);
                if (remaining > TimeSpan.Zero)
                {
                    try { await Task.Delay(remaining, ct).ConfigureAwait(false); }
                    catch { break; }
                }

                if (!IntroSkipItemQueue.IsEmpty)
                {
                    batch.Clear();
                    while (IntroSkipItemQueue.TryDequeue(out var ep)) batch.Add(ep);
                    if (batch.Count > 0) Plugin.ChapterApi.PopulateIntroCredits(batch);
                }
                _introSkipLastRun = DateTime.UtcNow;
            }
        }

        public static async Task EpisodeRefresh_ProcessItemQueueAsync()
        {
            EpisodeRefreshTokenSource = new CancellationTokenSource();
            var ct = EpisodeRefreshTokenSource.Token;
            var batch = new List<Episode>();
            var tasks = new List<Task>();

            while (!ct.IsCancellationRequested)
            {
                var remaining = ThrottleInterval - (DateTime.UtcNow - _episodeRefreshLastRun);
                if (remaining > TimeSpan.Zero)
                {
                    try { await Task.Delay(remaining, ct).ConfigureAwait(false); }
                    catch { break; }
                }

                if (!EpisodeRefreshItemQueue.IsEmpty)
                {
                    batch.Clear();
                    while (EpisodeRefreshItemQueue.TryDequeue(out var ep)) batch.Add(ep);

                    var toRefresh = Plugin.LibraryApi.FetchEpisodeRefreshQueueItems(batch);
                    if (toRefresh.Count > 0)
                    {
                        IsEpisodeRefreshProcessTaskRunning = true;
                        var tier2Max = Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount;

                        foreach (var ep in toRefresh)
                        {
                            var taskEp = ep;
                            try { await Tier2Semaphore.WaitAsync(ct).ConfigureAwait(false); }
                            catch { break; }

                            tasks.Add(Task.Run(async () =>
                            {
                                try
                                {
                                    await Task.Delay(Random.Next(0, Math.Max(0, tier2Max - Tier2Semaphore.CurrentCount) * 100), ct).ConfigureAwait(false);
                                    await Plugin.LibraryApi.RefreshEpisodeMetadata(taskEp, ct).ConfigureAwait(false);
                                }
                                catch (Exception ex) when (!(ex is OperationCanceledException))
                                {
                                    Logger.Debug("EpisodeRefresh Catchup failed for {0}: {1}", taskEp.Path, ex.Message);
                                }
                                finally
                                {
                                    Tier2Semaphore.Release();
                                }
                            }, ct));
                        }

                        await Task.WhenAll(tasks).ConfigureAwait(false);
                        tasks.Clear();
                        IsEpisodeRefreshProcessTaskRunning = false;
                    }
                }
                _episodeRefreshLastRun = DateTime.UtcNow;
            }
        }

        public static void Dispose()
        {
            MediaInfoTokenSource?.Cancel();
            FingerprintTokenSource?.Cancel();
            EpisodeRefreshTokenSource?.Cancel();
        }
    }
}
