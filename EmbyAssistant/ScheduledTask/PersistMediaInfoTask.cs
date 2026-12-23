using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.ScheduledTask
{
    public class PersistMediaInfoTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly IFileSystem _fileSystem;

        public PersistMediaInfoTask(IFileSystem fileSystem) => _fileSystem = fileSystem;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("MediaInfoPersist - Scheduled Task Execute");
            await Task.Yield();
            progress.Report(0);

            var includeAudio = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableMusicJsonPersist;
            var items = Plugin.LibraryApi.FetchPostExtractTaskItems(includeAudio);
            var ds = new DirectoryService(_logger, _fileSystem);

            double total = Math.Max(1, items.Count);
            int current = 0, skip = 0;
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
                        var ok = await Plugin.MediaInfoApi.SerializeMediaInfo(taskItem.InternalId, ds, false, "Persist Task").ConfigureAwait(false);
                        if (!ok) Interlocked.Increment(ref skip);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        _logger.Error("MediaInfoPersist failed for {0}: {1}", taskItem.Path, ex.Message);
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
            _logger.Info("MediaInfoPersist - Complete (skipped={0})", skip);
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantPersistMediaInfoTask";
        public string Description => "将已提取的视频与音乐媒体信息（含章节、专辑/艺术家、内嵌封面）持久化保存为 *-mediainfo.json";
        public string Name => "Persist MediaInfo";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
