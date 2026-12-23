using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Options.MediaInfoExtractOptions;

namespace EmbyAssistant.ScheduledTask
{
    public class ExtractMediaInfoTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("MediaInfoExtract - Scheduled Task Execute");
            var opts = Plugin.Instance.GetPluginOptions();
            var maxConcurrent = opts.GeneralOptions.MaxConcurrentCount;
            var cooldown = maxConcurrent == 1 ? opts.GeneralOptions.CooldownDurationSeconds : (int?)null;
            var restoreOnly = opts.MediaInfoExtractOptions.PersistMediaInfoMode == PersistMediaInfoOption.Restore.ToString();
            var enableIntroSkip = opts.IntroSkipOptions.EnableIntroSkip;

            var items = Plugin.LibraryApi.FetchPreExtractTaskItems();
            if (items.Count > 0) IsRunning = true;

            double total = Math.Max(1, items.Count);
            int current = 0, skip = 0;
            var tasks = new List<Task>();

            foreach (var item in items)
            {
                try { await QueueManager.MasterSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch { return; }

                if (cancellationToken.IsCancellationRequested) { QueueManager.MasterSemaphore.Release(); return; }

                var taskItem = item;
                tasks.Add(Task.Run(async () =>
                {
                    bool? result = null;
                    try
                    {
                        result = await Plugin.LibraryApi.OrchestrateMediaInfoProcessAsync(taskItem, "MediaInfoExtract Task", cancellationToken).ConfigureAwait(false);
                        if (result is null)
                        {
                            Interlocked.Increment(ref skip);
                            return;
                        }

                        if (enableIntroSkip && taskItem is Episode ep &&
                            Plugin.PlaySessionMonitor.IsLibraryInScope(ep) &&
                            Plugin.ChapterApi.SeasonHasIntroCredits(ep))
                        {
                            QueueManager.IntroSkipItemQueue.Enqueue(ep);
                        }
                    }
                    catch (Exception e) when (!(e is OperationCanceledException))
                    {
                        _logger.Error("MediaInfoExtract failed for {0}: {1}", taskItem.Path, e.Message);
                    }
                    finally
                    {
                        if (result is true && cooldown.HasValue && cooldown.Value > 0)
                        {
                            try { await Task.Delay(cooldown.Value * 1000, cancellationToken).ConfigureAwait(false); } catch { }
                        }
                        QueueManager.MasterSemaphore.Release();
                        var done = Interlocked.Increment(ref current);
                        progress.Report(done / total * 100.0);
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            IsRunning = false;
            progress.Report(100.0);
            _logger.Info("MediaInfoExtract - Complete (skipped={0}, restoreOnly={1})", skip, restoreOnly);
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantMediaInfoExtractTask";
        public string Description => "多线程提取视频、音频与 ISO/BDMV 媒体信息（支持持久化 JSON 恢复、黑名单与自定义 ffprobe）";
        public string Name => "Extract MediaInfo";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
        public static bool IsRunning { get; private set; }
    }
}
