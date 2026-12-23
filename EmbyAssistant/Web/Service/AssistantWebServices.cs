using EmbyAssistant.Common;
using EmbyAssistant.Web.Api;
using EmbyAssistant.Web.Helper;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static EmbyAssistant.Common.CommonUtility;
using static EmbyAssistant.Common.LanguageUtility;

namespace EmbyAssistant.Web.Service
{
    [Unauthenticated]
    public class ShortcutMenuService : IService, IRequiresRequest
    {
        private readonly IHttpResultFactory _resultFactory;
        public ShortcutMenuService(IHttpResultFactory resultFactory) => _resultFactory = resultFactory;
        public IRequest Request { get; set; }

        public object Get(GetEmbyAssistantJs request) =>
            _resultFactory.GetResult(Request, (ReadOnlyMemory<byte>)ShortcutMenuHelper.EmbyAssistantJs.GetBuffer(), "text/javascript; charset=utf-8");

        public object Get(GetShortcutMenu request)
        {
            var script = ShortcutMenuHelper.GetOrBuildShortcutsScript();
            if (string.IsNullOrEmpty(script))
            {
                throw new MediaBrowser.Common.Extensions.ResourceNotFoundException("Native shortcuts.js not available");
            }
            return _resultFactory.GetResult(script.AsSpan(), "text/javascript; charset=utf-8");
        }
    }

    public class ItemManagementService : BaseApiService
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly ILibraryManager _libraryManager;

        public ItemManagementService(ILibraryManager libraryManager) => _libraryManager = libraryManager;

        public void Post(LockItem request)
        {
            var itemById = _libraryManager.GetItemById(request.ItemId);
            if (itemById == null) return;

            var items = _libraryManager.GetItemList(new InternalItemsQuery { PresentationUniqueKey = itemById.PresentationUniqueKey });
            foreach (var item in items)
            {
                SetLocked(item, request.LockData);
                if (item is Folder folder)
                {
                    foreach (var child in folder.GetItemList(new InternalItemsQuery { Recursive = true }))
                    {
                        SetLocked(child, request.LockData);
                    }
                }
            }
        }

        public void Post(ClearIntro request)
        {
            var item = _libraryManager.GetItemById(request.Id);
            if (!(item is Series || item is Season || item is Episode)) return;

            var episodes = Plugin.ChapterApi.FetchClearTaskItems(new List<BaseItem> { item });
            foreach (var ep in episodes)
            {
                Plugin.ChapterApi.RemoveIntroCreditsMarkers(ep, removeFingerprintFiles: true);
            }
            _logger.Info("ClearIntro - Cleared intro markers for {0} episode(s) under {1}", episodes.Count, item.Name);
        }

        public void Post(ClearChapterImages request)
        {
            var item = _libraryManager.GetItemById(request.Id);
            if (item == null) return;
            Plugin.MediaInfoApi.ClearChapterImagesAndBif(item);
        }

        public void Post(ClearMediaInfo request)
        {
            var item = _libraryManager.GetItemById(request.Id);
            if (item == null) return;
            Plugin.MediaInfoApi.ClearMediaInfoRecursively(item);
        }

        public void Post(DeleteSinglePerson request)
        {
            var person = _libraryManager.GetItemById(request.Id) as Person;
            if (person == null) return;

            _libraryManager.DeleteItems(new[] { person.InternalId });
            _logger.Info("DeleteSinglePerson - Deleted duplicate/split person: {0} ({1})", person.Name, person.InternalId);
        }

        private static void SetLocked(BaseItem item, bool lockData)
        {
            if (item.IsLocked != lockData)
            {
                item.IsLocked = lockData;
                item.UpdateToRepository(ItemUpdateType.MetadataEdit);
            }
        }
    }

    public class LibraryVersionService : BaseApiService
    {
        private readonly ILogger _logger = Plugin.Instance.Logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly IFileSystem _fileSystem;

        public LibraryVersionService(ILibraryManager libraryManager, IItemRepository itemRepository, IFileSystem fileSystem)
        {
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _fileSystem = fileSystem;
        }

        public void Any(DeleteVersion request)
        {
            var item = _libraryManager.GetItemById(request.Id);
            if (!(item is Video video) || !(video is Movie || video is Episode) || !video.IsFileProtocol ||
                video.GetAlternateVersionIds().Count == 0) return;

            var user = GetUserForRequest(null);
            var collectionFolders = _libraryManager.GetCollectionFolders(item);
            if (user == null ? !item.CanDelete() : !item.CanDelete(user, collectionFolders)) return;

            var deleteItems = item is Episode episode && request.DeleteParent
                ? GetSeasonEpisodesSameVersion(episode)
                : new List<BaseItem> { item };

            var deepDeleteMounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var deleteItem in deleteItems)
            {
                if (deleteItem.IsShortcut)
                {
                    var mount = Plugin.LibraryApi.GetStrmMountPath(deleteItem.Path).GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(mount)) deepDeleteMounts.Add(mount);
                }

                bool ok = true;
                foreach (var path in Plugin.LibraryApi.GetDeletePaths(deleteItem))
                {
                    try
                    {
                        if (!path.IsDirectory) _fileSystem.DeleteFile(path.FullName, true);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        ok = false;
                        _logger.Error("DeleteVersion failed for {0}: {1}", path.FullName, e.Message);
                    }
                }

                if (ok)
                {
                    _itemRepository.DeleteItems(new[] { deleteItem });
                    try { _fileSystem.DeleteDirectory(deleteItem.GetInternalMetadataPath(), true, true); } catch { }
                }
            }

            if (deepDeleteMounts.Count > 0 && Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.EnableDeepDeleteNotification)
            {
                Plugin.NotificationApi.DeepDeleteSendNotification(item, user, deepDeleteMounts);
            }
        }

        private List<BaseItem> GetSeasonEpisodesSameVersion(Episode episode)
        {
            var folderChildren = episode.Parent.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                Recursive = false,
                GroupByPresentationUniqueKey = false
            }).ToList();

            var seasonCount = episode.Season.GetEpisodeIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                GroupByPresentationUniqueKey = true
            }).Length;

            if (folderChildren.Count == seasonCount) return folderChildren;

            var targetCleaned = CleanEpisodeName(episode.FileNameWithoutExtension);
            var allEps = episode.Season.GetEpisodes(new InternalItemsQuery
            {
                GroupByPresentationUniqueKey = false,
                EnableTotalRecordCount = false
            }).Items;

            return allEps.Where(ep => LevenshteinSimilarity(targetCleaned, CleanEpisodeName(ep.FileNameWithoutExtension)) > 0.92).ToList();
        }
    }

    public class LibraryStructureService : IService, IRequiresRequest
    {
        private readonly ILibraryManager _libraryManager;
        public LibraryStructureService(ILibraryManager libraryManager) => _libraryManager = libraryManager;
        public IRequest Request { get; set; }

        public void Post(CopyVirtualFolder request)
        {
            var source = _libraryManager.GetItemById(request.Id);
            if (source == null) return;
            var targetOptions = LibraryApi.CopyLibraryOptions(_libraryManager.GetLibraryOptions(source));
            targetOptions.PathInfos = Array.Empty<MediaPathInfo>();
            var suffix = new Random().Next(100, 999);
            _libraryManager.AddVirtualFolder($"{source.Name} #{suffix}", targetOptions, false);
        }
    }

    public class AssistantControlService : BaseApiService
    {
        public object Post(ApplyAllDoubanMetadata request)
        {
            var count = Plugin.DoubanApi.ApplyCachedDoubanMetadataToLibrary();
            return new { UpdatedCount = count };
        }

        public object Get(GetSearchIndexStatus request) =>
            Plugin.PatchManager.ChineseSearchMod.GetSearchIndexStatus();
    }
}
