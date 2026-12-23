using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Options.MediaInfoExtractOptions;

namespace EmbyAssistant.ScheduledTask
{
    public class ExtractIntroFingerprintTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly IFileSystem _fileSystem;

        public ExtractIntroFingerprintTask(IFileSystem fileSystem) => _fileSystem = fileSystem;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var opts = Plugin.Instance.GetPluginOptions();
            if (!opts.IntroSkipOptions.UnlockIntroSkip)
            {
                progress.Report(100.0);
                _ = Plugin.NotificationApi.SendMessageToAdmins("请先在设置中启用“解锁原生片头声纹探测”。", 8000);
                return;
            }

            var persistMode = opts.MediaInfoExtractOptions.PersistMediaInfoMode;
            var persist = persistMode != PersistMediaInfoOption.None.ToString();
            var restoreOnly = persistMode == PersistMediaInfoOption.Restore.ToString();

            var episodes = Plugin.FingerprintApi.FetchIntroPreExtractTaskItems()
                .Concat(Plugin.FingerprintApi.FetchIntroFingerprintTaskItems())
                .GroupBy(e => e.InternalId).Select(g => g.First()).ToList();

            var groupedBySeason = episodes.Where(e => e.Season != null).GroupBy(e => e.Season).ToList();
            if (episodes.Count > 0) IsRunning = true;

            var ds = new DirectoryService(_logger, _fileSystem);
            double totalEpisodes = Math.Max(1, episodes.Count);
            double totalSeasons = Math.Max(1, groupedBySeason.Count);
            int doneEpisodes = 0, doneSeasons = 0;
            var seasonTasks = new List<Task>();

            foreach (var group in groupedBySeason)
            {
                if (cancellationToken.IsCancellationRequested) break;
                var season = group.Key;
                var epTasks = new List<Task>();

                foreach (var episode in group)
                {
                    try { await QueueManager.MasterSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
                    catch { return; }

                    var ep = episode;
                    epTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            bool restored = false;
                            if (!Plugin.LibraryApi.HasMediaInfo(ep))
                            {
                                await Plugin.LibraryApi.OrchestrateMediaInfoProcessAsync(ep, "IntroFingerprint Task", cancellationToken).ConfigureAwait(false);
                            }
                            else if (persist)
                            {
                                restored = await Plugin.MediaInfoApi.DeserializeIntroMarker(ep, ds, "IntroFingerprint Task").ConfigureAwait(false);
                            }

                            if (!restored && !restoreOnly && !Plugin.ChapterApi.HasIntro(ep))
                            {
                                await Plugin.FingerprintApi.CreateTitleFingerprint(ep, ds, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            _logger.Error("IntroFingerprint failed for {0}: {1}", ep.Path, ex.Message);
                        }
                        finally
                        {
                            QueueManager.MasterSemaphore.Release();
                            var c = Interlocked.Increment(ref doneEpisodes);
                            progress.Report((0.75 * c / totalEpisodes + 0.25 * doneSeasons / totalSeasons) * 100.0);
                        }
                    }, cancellationToken));
                }

                if (!restoreOnly)
                {
                    seasonTasks.Add(Task.Run(async () =>
                    {
                        await Task.WhenAll(epTasks).ConfigureAwait(false);
                        try { await QueueManager.Tier2Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
                        catch { return; }
                        try
                        {
                            await Plugin.FingerprintApi.UpdateIntroMarkerForSeason(season, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            _logger.Error("IntroFingerprint season match failed for {0}: {1}", season.Name, ex.Message);
                        }
                        finally
                        {
                            QueueManager.Tier2Semaphore.Release();
                            var sc = Interlocked.Increment(ref doneSeasons);
                            progress.Report((0.75 * doneEpisodes / totalEpisodes + 0.25 * sc / totalSeasons) * 100.0);
                        }
                    }, cancellationToken));
                }
                else
                {
                    seasonTasks.Add(Task.WhenAll(epTasks));
                }
            }

            await Task.WhenAll(seasonTasks).ConfigureAwait(false);
            IsRunning = false;
            progress.Report(100.0);
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantIntroFingerprintTask";
        public string Description => "多线程提取片头音频声纹并并行计算片头时间点（支持分库自定义时长与黑名单）";
        public string Name => "Extract Intro Fingerprint";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
        public static bool IsRunning { get; private set; }
    }
}
