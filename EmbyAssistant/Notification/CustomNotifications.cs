using Emby.Notifications;
using MediaBrowser.Controller;
using EmbyAssistant.Properties;
using System.Collections.Generic;

namespace EmbyAssistant.Notification
{
    public class CustomNotifications : INotificationTypeFactory
    {
        private readonly IServerApplicationHost _appHost;

        public CustomNotifications(IServerApplicationHost appHost) => _appHost = appHost;

        public List<NotificationTypeInfo> GetNotificationTypes(string language)
        {
            const string categoryId = "emby.assistant";
            var categoryName = Resources.PluginTitle;

            return new List<NotificationTypeInfo>
            {
                new NotificationTypeInfo
                {
                    Id = "favorites.update",
                    Name = Resources.Notification_FavoritesUpdate,
                    CategoryId = categoryId,
                    CategoryName = categoryName
                },
                new NotificationTypeInfo
                {
                    Id = "introskip.update",
                    Name = Resources.Notification_IntroSkipUpdate,
                    CategoryId = categoryId,
                    CategoryName = categoryName
                },
                new NotificationTypeInfo
                {
                    Id = "deep.delete",
                    Name = Resources.Notification_DeepDelete,
                    CategoryId = categoryId,
                    CategoryName = categoryName
                },
                new NotificationTypeInfo
                {
                    Id = "collection.items.added",
                    Name = Resources.Notification_CollectionAdded,
                    CategoryId = categoryId,
                    CategoryName = categoryName
                },
                new NotificationTypeInfo
                {
                    Id = "collection.items.removed",
                    Name = Resources.Notification_CollectionRemoved,
                    CategoryId = categoryId,
                    CategoryName = categoryName
                },
                new NotificationTypeInfo
                {
                    Id = "metadata.update",
                    Name = Resources.Notification_MetadataUpdate,
                    CategoryId = categoryId,
                    CategoryName = categoryName
                },
                new NotificationTypeInfo
                {
                    Id = "image.update",
                    Name = Resources.Notification_ImageUpdate,
                    CategoryId = categoryId,
                    CategoryName = categoryName
                }
            };
        }
    }
}
