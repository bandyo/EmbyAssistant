using EmbyAssistant.Common;
using EmbyAssistant.Properties;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.ScheduledTask
{
    public class RefreshEpisodeTask : IScheduledTask, IConfigurableScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private static readonly Random Random = new Random();

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("EpisodeRefresh - Scheduled Task Execute");
            var tier2Max = Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount;
            var items = Plugin.LibraryApi.FetchEpisodeRefreshTaskItems();
            IsRunning = true;

            double total = Math.Max(1, items.Count);
            int current = 0;
            var tasks = new List<Task>();

            foreach (var item in items)
            {
                try { await QueueManager.Tier2Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch { return; }

                if (cancellationToken.IsCancellationRequested) { QueueManager.Tier2Semaphore.Release(); return; }

                var ep = item;
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(Random.Next(0, Math.Max(0, tier2Max - QueueManager.Tier2Semaphore.CurrentCount) * MetadataApi.RequestIntervalMs), cancellationToken).ConfigureAwait(false);
                        await Plugin.LibraryApi.RefreshEpisodeMetadata(ep, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        _logger.Debug("EpisodeRefresh failed for {0}: {1}", ep.Path, ex.Message);
                    }
                    finally
                    {
                        QueueManager.Tier2Semaphore.Release();
                        progress.Report(Interlocked.Increment(ref current) / total * 100.0);
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            IsRunning = false;
            progress.Report(100.0);
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantRefreshEpisodeTask";
        public string Description => "自动刷新缺失简介、缺失封面、非中文简介或默认集标题的近期剧集元数据";
        public string Name => "Refresh Episode";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
        public bool IsHidden => false;
        public bool IsEnabled => true;
        public bool IsLogged => true;
        public static bool IsRunning { get; private set; }
    }
}
