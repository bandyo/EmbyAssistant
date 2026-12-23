using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Options.MediaInfoExtractOptions;

namespace EmbyAssistant.ScheduledTask
{
    public class ScanExternalSubtitleTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;

        public ScanExternalSubtitleTask(IFileSystem fileSystem) { }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("ExternalSubtitle/Audio - Scheduled Task Execute");
            await Task.Yield();
            progress.Report(0);

            var persist = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode != PersistMediaInfoOption.None.ToString();
            var items = Plugin.LibraryApi.FetchPostExtractTaskItems(false);
            double total = Math.Max(1, items.Count);
            int current = 0;
            var tasks = new List<Task>();

            foreach (var item in items)
            {
                try { await QueueManager.Tier2Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch { return; }

                if (cancellationToken.IsCancellationRequested) { QueueManager.Tier2Semaphore.Release(); return; }

                var taskItem = item;
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var refreshOptions = Plugin.SubtitleApi.GetExternalSubtitleRefreshOptions();
                        if (Plugin.SubtitleApi.HasExternalSubtitleOrAudioChanged(taskItem, refreshOptions.DirectoryService, true))
                        {
                            await Plugin.SubtitleApi.UpdateExternalSubtitlesAndAudio(taskItem, refreshOptions, false, persist, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        _logger.Debug("ExternalSubtitle/Audio failed for {0}: {1}", taskItem.Path, ex.Message);
                    }
                    finally
                    {
                        QueueManager.Tier2Semaphore.Release();
                        progress.Report(Interlocked.Increment(ref current) / total * 100.0);
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            progress.Report(100.0);
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantScanExternalSubtitleTask";
        public string Description => "独立多线程扫描外挂字幕与外挂音轨（Emby 4.9+）并同步持久化 JSON，不触发视频重新探测";
        public string Name => "Scan External Subtitles & Audio";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
