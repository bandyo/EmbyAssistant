using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.ScheduledTask
{
    public class ClearChapterMarkersTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("IntroSkip - Clear Task Execute");
            await Task.Yield();
            progress.Report(0);

            var items = await Task.Run(() => Plugin.ChapterApi.FetchClearTaskItems(new List<BaseItem>()), cancellationToken).ConfigureAwait(false);
            progress.Report(40.0);

            double total = Math.Max(1, items.Count);
            int current = 0;
            foreach (var item in items)
            {
                if (cancellationToken.IsCancellationRequested) break;
                Plugin.ChapterApi.RemoveIntroCreditsMarkers(item, removeFingerprintFiles: true);
                progress.Report(40.0 + (++current / total) * 60.0);
            }

            progress.Report(100.0);
        }

        public string Category => Resources.PluginTitle;
        public string Key => "EmbyAssistantClearChapterMarkersTask";
        public string Description => "清除行为探测/声纹片头片尾标记及对应的声纹 .fp 文件";
        public string Name => "Clear Episode Intros";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
