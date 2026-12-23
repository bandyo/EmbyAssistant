using Emby.Notifications;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Session;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.Common
{
    public class NotificationApi
    {
        private readonly ILogger _logger;
        private readonly INotificationManager _notificationManager;
        private readonly IUserManager _userManager;
        private readonly ISessionManager _sessionManager;

        public NotificationApi(INotificationManager notificationManager, IUserManager userManager, ISessionManager sessionManager)
        {
            _logger = Plugin.Instance.Logger;
            _notificationManager = notificationManager;
            _userManager = userManager;
            _sessionManager = sessionManager;
        }

        public void FavoritesUpdateSendNotification(BaseItem item)
        {
            var users = Plugin.LibraryApi.GetUsersByFavorites(item);
            foreach (var user in users)
            {
                var request = new NotificationRequest
                {
                    Title = Resources.PluginTitle,
                    EventId = "favorites.update",
                    User = user,
                    Item = item,
                    Description = $"最爱项目有更新：{item.Name}\n路径：{item.Path}\n用户：{user.Name}"
                };
                _notificationManager.SendNotification(request);
            }
        }

        public void DeepDeleteSendNotification(BaseItem item, User user, HashSet<string> mountPaths)
        {
            if (mountPaths == null || mountPaths.Count == 0) return;
            var mountPathList = string.Join(Environment.NewLine, mountPaths);

            var request = new NotificationRequest
            {
                Title = $"{Resources.PluginTitle} - {Resources.Notification_DeepDelete}",
                EventId = "deep.delete",
                User = user,
                Item = item,
                Description = $"Item: {item.Name}\nPath: {item.Path}\nMount Paths:\n{mountPathList}"
            };

            _notificationManager.SendNotification(request);
        }

        public void CollectionChangeSendNotification(BaseItem collection, IReadOnlyList<BaseItem> items, bool isAdded, User user = null)
        {
            if (collection == null || items == null || items.Count == 0) return;

            var eventId = isAdded ? "collection.items.added" : "collection.items.removed";
            var actionText = isAdded ? "新增至合集" : "移出合集";
            var itemLines = string.Join(Environment.NewLine, items.Select(i => $"- {i.Name} ({i.GetType().Name})"));

            var request = new NotificationRequest
            {
                Title = $"{Resources.PluginTitle} - {(isAdded ? Resources.Notification_CollectionAdded : Resources.Notification_CollectionRemoved)}",
                EventId = eventId,
                User = user,
                Item = collection,
                Description = $"合集：{collection.Name}\n操作：{actionText} ({items.Count} 项)\n{itemLines}"
            };

            _notificationManager.SendNotification(request);
        }

        public void MetadataUpdateSendNotification(BaseItem item, Dictionary<string, (string Before, string After)> changedFields, User user = null)
        {
            if (item == null || changedFields == null || changedFields.Count == 0) return;

            var lines = changedFields.Select(kvp =>
                $"- {kvp.Key}: \"{Truncate(kvp.Value.Before, 120)}\" -> \"{Truncate(kvp.Value.After, 120)}\"");

            var request = new NotificationRequest
            {
                Title = $"{Resources.PluginTitle} - {Resources.Notification_MetadataUpdate}",
                EventId = "metadata.update",
                User = user,
                Item = item,
                Description = $"项目：{item.Name} ({item.GetType().Name})\n路径：{item.Path}\n变更字段 ({changedFields.Count}):\n{string.Join(Environment.NewLine, lines)}"
            };

            _notificationManager.SendNotification(request);
        }

        public void ImageUpdateSendNotification(BaseItem item, ImageType imageType, User user = null)
        {
            if (item == null) return;

            var request = new NotificationRequest
            {
                Title = $"{Resources.PluginTitle} - {Resources.Notification_ImageUpdate}",
                EventId = "image.update",
                User = user,
                Item = item,
                Description = $"项目：{item.Name} ({item.GetType().Name})\nImage Type: {imageType}\n路径：{item.Path}"
            };

            _notificationManager.SendNotification(request);
        }

        public async Task IntroUpdateSendNotification(Episode episode, SessionInfo session, string introStartTime, string introEndTime)
        {
            if (CanDisplayMessage(session))
            {
                var message = new MessageCommand
                {
                    Header = Resources.PluginTitle,
                    Text = $"已更新《{episode.FindSeriesName()}》{episode.FindSeasonName()} 片头标记 ({introStartTime} - {introEndTime})",
                    TimeoutMs = 1500
                };
                await _sessionManager.SendMessageCommand(session.Id, session.Id, message, CancellationToken.None).ConfigureAwait(false);
            }

            var request = new NotificationRequest
            {
                Title = Resources.PluginTitle,
                EventId = "introskip.update",
                User = _userManager.GetUserById(session.UserInternalId),
                Item = episode,
                Session = session,
                Description = $"片头已更新：{episode.FindSeriesName()} - {episode.FindSeasonName()}\n开始：{introStartTime}\n结束：{introEndTime}\n触发用户：{session.UserName}"
            };
            _notificationManager.SendNotification(request);
        }

        public async Task CreditsUpdateSendNotification(Episode episode, SessionInfo session, string creditsDuration)
        {
            if (CanDisplayMessage(session))
            {
                var message = new MessageCommand
                {
                    Header = Resources.PluginTitle,
                    Text = $"已更新《{episode.FindSeriesName()}》{episode.FindSeasonName()} 片尾标记 (时长 {creditsDuration})",
                    TimeoutMs = 1500
                };
                await _sessionManager.SendMessageCommand(session.Id, session.Id, message, CancellationToken.None).ConfigureAwait(false);
            }

            var request = new NotificationRequest
            {
                Title = Resources.PluginTitle,
                EventId = "introskip.update",
                User = _userManager.GetUserById(session.UserInternalId),
                Item = episode,
                Session = session,
                Description = $"片尾已更新：{episode.FindSeriesName()} - {episode.FindSeasonName()}\n片尾时长：{creditsDuration}\n触发用户：{session.UserName}"
            };
            _notificationManager.SendNotification(request);
        }

        public async Task SendMessageToAdmins(string text, long? timeout = 5000)
        {
            var message = new MessageCommand
            {
                Header = Resources.PluginTitle,
                Text = text,
                TimeoutMs = timeout
            };

            var admins = LibraryApi.AllUsers.Where(kvp => kvp.Value).Select(kvp => kvp.Key).ToList();
            var sessions = _sessionManager.Sessions
                .Where(CanDisplayMessage)
                .Where(s => admins.Any(u => s.ContainsUser(u.InternalId)));

            foreach (var session in sessions)
            {
                try
                {
                    await _sessionManager.SendMessageCommand(session.Id, session.Id, message, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Debug("SendMessageToAdmins error: {0}", ex.Message);
                }
            }
        }

        public static string BuildSeasonEpisodeSummary(IEnumerable<Episode> episodes)
        {
            if (episodes == null) return string.Empty;

            var parts = new List<string>();
            var grouped = episodes
                .Where(e => e.ParentIndexNumber.HasValue && e.IndexNumber.HasValue)
                .GroupBy(e => e.ParentIndexNumber.Value)
                .OrderBy(g => g.Key);

            foreach (var group in grouped)
            {
                var epNums = group.Select(e => e.IndexNumber.Value).Distinct().OrderBy(n => n).ToList();
                if (epNums.Count == 0) continue;

                var ranges = new List<string>();
                int start = epNums[0], prev = epNums[0];
                for (int i = 1; i < epNums.Count; i++)
                {
                    if (epNums[i] == prev + 1)
                    {
                        prev = epNums[i];
                    }
                    else
                    {
                        ranges.Add(start == prev ? $"E{start:D2}" : $"E{start:D2}-E{prev:D2}");
                        start = prev = epNums[i];
                    }
                }
                ranges.Add(start == prev ? $"E{start:D2}" : $"E{start:D2}-E{prev:D2}");

                parts.Add($"S{group.Key:D2}{string.Join(",", ranges)}");
            }

            return string.Join(" / ", parts);
        }

        private static bool CanDisplayMessage(SessionInfo session) =>
            session?.SupportedCommands != null && session.SupportedCommands.Contains("DisplayMessage");

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s.Substring(0, max) + "...");
    }
}
