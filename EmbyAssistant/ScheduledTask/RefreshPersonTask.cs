using EmbyAssistant.Common;
using EmbyAssistant.Options;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Common.LanguageUtility;

namespace EmbyAssistant.ScheduledTask
{
    public class RefreshPersonTask : IScheduledTask
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly ILibraryManager _libraryManager;
        private static readonly HashSet<string> ProviderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tmdb", "imdb", "tvdb" };

        public RefreshPersonTask(ILibraryManager libraryManager) => _libraryManager = libraryManager;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.Info("RefreshPerson - Scheduled Task Execute");
            var serverLang = Plugin.MetadataApi.GetServerPreferredMetadataLanguage();
            if (string.IsNullOrEmpty(serverLang) || !serverLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                _ = Plugin.NotificationApi.SendMessageToAdmins("服务器首选元数据语言非中文，已跳过刷新中文演员任务。", 8000);
                progress.Report(100.0);
                return;
            }

            var personQuery = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Person) },
                IsLocked = false,
                HasAnyProviderId = new[] { MetadataProviders.Tmdb.ToString(), MetadataProviders.Imdb.ToString(), MetadataProviders.Tvdb.ToString() }
            };

            var persons = _libraryManager.GetItemList(personQuery).Cast<Person>().ToList();

            // Deduplicate split persons sharing identical provider IDs
            var duplicates = persons.Where(p => p.ProviderIds != null)
                .SelectMany(p => p.ProviderIds.Where(k => ProviderKeys.Contains(k.Key)).Select(k => new { k.Key, k.Value, p }))
                .GroupBy(x => new { x.Key, x.Value })
                .Where(g => g.Count() > 1)
                .SelectMany(g => g.Skip(1).Select(x => x.p))
                .GroupBy(p => p.InternalId).Select(g => g.First()).ToList();

            if (duplicates.Count > 0)
            {
                _libraryManager.DeleteItems(duplicates.Select(d => d.InternalId).ToArray());
                _logger.Info("RefreshPerson - Removed {0} duplicate person entries", duplicates.Count);
            }

            var tmdbPersons = persons.Except(duplicates).Where(p => p.HasProviderId(MetadataProviders.Tmdb)).ToList();
            double total = Math.Max(1, tmdbPersons.Count);
            int current = 0;
            var tasks = new List<Task>();

            foreach (var person in tmdbPersons)
            {
                var p = person;
                bool skipMeta = (p.IsFieldLocked(MetadataFields.Name) && p.IsFieldLocked(MetadataFields.Overview)) ||
                                (IsChinese(p.Name) && IsChinese(p.Overview) && p.DateLastSaved >= DateTimeOffset.UtcNow.AddDays(-30));
                bool skipImg = p.HasImage(ImageType.Primary) || p.DateLastRefreshed >= DateTimeOffset.UtcNow.AddDays(-30);
                if (skipMeta && skipImg)
                {
                    progress.Report(Interlocked.Increment(ref current) / total * 100.0);
                    continue;
                }

                try { await QueueManager.Tier2Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch { return; }

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var refreshOpts = Plugin.MetadataApi.GetMetadataFullRefreshOptions();
                        if (!skipMeta)
                        {
                            var res = await Plugin.MetadataApi.GetPersonMetadataFromMovieDb(p, serverLang, refreshOpts.DirectoryService, cancellationToken).ConfigureAwait(false);
                            if (res?.Item != null)
                            {
                                if (!p.IsFieldLocked(MetadataFields.Name) && !string.IsNullOrEmpty(res.Item.Name))
                                    p.Name = Plugin.MetadataApi.ProcessPersonInfo(res.Item.Name, true);
                                if (!p.IsFieldLocked(MetadataFields.Overview) && !string.IsNullOrEmpty(res.Item.Overview))
                                    p.Overview = Plugin.MetadataApi.ProcessPersonInfo(res.Item.Overview, false);
                                _libraryManager.UpdateItems(new List<BaseItem> { p }, null, ItemUpdateType.MetadataDownload, true, false, null, CancellationToken.None);
                            }
                        }

                        if (!skipImg)
                        {
                            await p.RefreshMetadata(refreshOpts, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        _logger.Debug("RefreshPerson failed for {0}: {1}", p.Name, ex.Message);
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
        public string Key => "EmbyAssistantRefreshPersonTask";
        public string Description => "清理重复演员并从 TMDB 刷新/修复中文演员姓名与简介（支持简繁偏好转换）";
        public string Name => "Refresh Chinese Actor";
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
