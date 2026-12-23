using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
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
    public class ExtractVideoThumbnailTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly IFileSystem _fileSystem;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;

        public ExtractVideoThumbnailTask(IFileSystem fileSystem, ILibraryManager libraryManager, IItemRepository itemRepository)
        {
            _fileSystem = fileSystem;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("VideoThumbnailExtract - Scheduled Task Execute");
            var opts = Plugin.Instance.GetPluginOptions();
            var persistMode = opts.MediaInfoExtractOptions.PersistMediaInfoMode;
            var persist = persistMode != PersistMediaInfoOption.None.ToString();
            var restoreOnly = persistMode == PersistMediaInfoOption.Restore.ToString();

            var items = Plugin.VideoThumbnailApi.FetchExtractTaskItems();
            if (items.Count > 0) IsRunning = true;

            var ds = new DirectoryService(_logger, _fileSystem);
            double total = Math.Max(1, items.Count);
            int current = 0;
            var tasks = new List<Task>();

            foreach (var item in items)
            {
                try { await QueueManager.MasterSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch { return; }

                if (cancellationToken.IsCancellationRequested) { QueueManager.MasterSemaphore.Release(); return; }

                var taskItem = item;
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var chapters = _itemRepository.GetChapters(taskItem);
                        bool restored = persist && await Plugin.MediaInfoApi.DeserializeChapterInfo(taskItem, chapters, ds, "VideoThumbnail Task").ConfigureAwait(false);

                        if (!restored && !restoreOnly)
                        {
                            var libOpts = _libraryManager.GetLibraryOptions(taskItem);
                            await Plugin.VideoThumbnailApi.RefreshThumbnailImages(taskItem, libOpts, ds, chapters, true, true, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        _logger.Error("VideoThumbnailExtract failed for {0}: {1}", taskItem.Path, ex.Message);
                    }
                    finally
                    {
                        QueueManager.MasterSemaphore.Release();
                        progress.Report(Interlocked.Increment(ref current) / total * 100.0);
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            IsRunning = false;
            progress.Report(100.0);
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantVideoThumbnailExtractTask";
        public string Description => "多线程生成章节图与视频预览缩略图 BIF（支持 STRM、ISO 章节图、DV P5 自定义 ffmpeg 与黑名单）";
        public string Name => "Extract Video Thumbnail";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
        public static bool IsRunning { get; private set; }
    }
}
