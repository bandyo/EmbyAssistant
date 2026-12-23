using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.Common
{
    public class VideoThumbnailApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;

        private readonly object _thumbnailGenerator;
        private readonly MethodInfo _refreshThumbnailImages;

        private static readonly Version AppVer = Plugin.Instance.ApplicationHost.ApplicationVersion;
        private static readonly Version Ver4936 = new Version("4.9.0.36");

        public VideoThumbnailApi(ILibraryManager libraryManager, IFileSystem fileSystem,
            IImageExtractionManager imageExtractionManager, IItemRepository itemRepository,
            IMediaMountManager mediaMountManager, IServerApplicationPaths applicationPaths,
            ILibraryMonitor libraryMonitor, IFfmpegManager ffmpegManager)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;

            try
            {
                var embyProviders = Assembly.Load("Emby.Providers");
                var tgType = embyProviders.GetType("Emby.Providers.MediaInfo.ThumbnailGenerator");
                var ctor = tgType?.GetConstructor(BindingFlags.Public | BindingFlags.Instance, null,
                    new[]
                    {
                        typeof(IFileSystem), typeof(ILogger), typeof(IImageExtractionManager),
                        typeof(IItemRepository), typeof(IMediaMountManager), typeof(IServerApplicationPaths),
                        typeof(ILibraryMonitor), typeof(IFfmpegManager)
                    }, null);
                _thumbnailGenerator = ctor?.Invoke(new object[]
                {
                    fileSystem, _logger, imageExtractionManager, itemRepository, mediaMountManager,
                    applicationPaths, libraryMonitor, ffmpegManager
                });
                _refreshThumbnailImages = tgType?.GetMethod("RefreshThumbnailImages", BindingFlags.Public | BindingFlags.Instance);
            }
            catch (Exception e)
            {
                _logger.Warn("VideoThumbnailApi init warning: {0}", e.Message);
            }
        }

        public async Task<bool> RefreshThumbnailImages(Video item, LibraryOptions libraryOptions,
            IDirectoryService directoryService, List<ChapterInfo> chapters, bool extractImages, bool saveChapters,
            CancellationToken cancellationToken)
        {
            // Custom ffmpeg chapter image extraction for ISO or Dolby Vision Profile 5
            if (extractImages && chapters != null && chapters.Count > 0 &&
                (IsoMediaInfoApi.IsIsoOrBdmvPath(item.Path) || ImagePostProcessor.IsDolbyVisionProfile5(item)))
            {
                var customOk = await ExtractCustomChapterImagesAsync(item, chapters, saveChapters, cancellationToken).ConfigureAwait(false);
                if (customOk) return true;
            }

            if (_thumbnailGenerator == null || _refreshThumbnailImages == null) return false;

            var mediaSource = AppVer >= Ver4936
                ? item.GetMediaSources(false, false, libraryOptions).FirstOrDefault()
                : null;

            var paramCount = _refreshThumbnailImages.GetParameters().Length;
            var parameters = paramCount == 9
                ? new object[] { item, mediaSource, null, libraryOptions, directoryService, chapters, extractImages, saveChapters, cancellationToken }
                : new object[] { item, null, libraryOptions, directoryService, chapters, extractImages, saveChapters, cancellationToken };

            return await ((Task<bool>)_refreshThumbnailImages.Invoke(_thumbnailGenerator, parameters)).ConfigureAwait(false);
        }

        private async Task<bool> ExtractCustomChapterImagesAsync(Video item, List<ChapterInfo> chapters,
            bool saveChapters, CancellationToken cancellationToken)
        {
            var caps = Plugin.IsoMediaInfoApi.FfmpegCaps;
            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var ffmpegPath = caps.IsAvailable ? caps.BinaryPath : Plugin.IsoMediaInfoApi.ResolveCustomBinaryPath(opts.CustomFfmpegPath, "ffmpeg");
            if (string.IsNullOrEmpty(ffmpegPath)) return false;

            var resolvedPath = item.IsShortcut
                ? await Plugin.LibraryApi.GetStrmMountPath(item.Path).ConfigureAwait(false)
                : item.Path;
            if (string.IsNullOrEmpty(resolvedPath)) return false;

            var isIso = IsoMediaInfoApi.IsIsoOrBdmvPath(resolvedPath);
            var isDvP5 = ImagePostProcessor.IsDolbyVisionProfile5(item);
            if (isIso && !caps.SupportsBluray) return false;
            if (isDvP5 && !caps.SupportsVulkanLibplacebo) return false;

            var chaptersDir = Path.Combine(item.GetInternalMetadataPath(), "chapters");
            Directory.CreateDirectory(chaptersDir);

            int extracted = 0;
            double? targetRatio = opts.ImagePostProcessMode != Options.MediaInfoExtractOptions.ImagePostProcessOption.None
                ? 16.0 / 9.0
                : (double?)null;

            foreach (var ch in chapters.Where(c => c.MarkerType == MarkerType.Chapter))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var outFile = Path.Combine(chaptersDir, $"chapter_{ch.ChapterIndex}_{ch.StartPositionTicks}.jpg");
                var args = ImagePostProcessor.BuildCustomCaptureFfmpegArgs(resolvedPath,
                    TimeSpan.FromTicks(ch.StartPositionTicks), outFile,
                    useVulkanLibplacebo: isDvP5 && caps.SupportsVulkanLibplacebo,
                    isBlurayIso: isIso && !IsoMediaInfoApi.IsDvdPath(resolvedPath),
                    targetAspectRatio: targetRatio);

                var (code, _, _) = await IsoMediaInfoApi.RunProcessAsync(ffmpegPath, args, 60000, cancellationToken).ConfigureAwait(false);
                if (code == 0 && File.Exists(outFile))
                {
                    ch.ImageTag = Path.GetFileNameWithoutExtension(outFile);
                    extracted++;
                }
            }

            if (extracted > 0 && saveChapters)
            {
                _itemRepository.SaveChapters(item.InternalId, true, chapters);
            }

            return extracted > 0;
        }

        public List<Video> FetchExtractTaskItems()
        {
            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var libraryIds = (opts.LibraryScope ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToArray();
            var libsWithThumb = _libraryManager.GetVirtualFolders().Where(f => f.LibraryOptions.EnableChapterImageExtraction).ToList();
            var libsSelected = libsWithThumb.Where(f => libraryIds.Contains(f.Id)).ToList();

            var allThumbPaths = libsWithThumb.SelectMany(l => l.Locations)
                .Select(ls => ls.EndsWith(Path.DirectorySeparatorChar.ToString()) ? ls : ls + Path.DirectorySeparatorChar).ToArray();
            var selectedPaths = libsSelected.SelectMany(l => l.Locations)
                .Select(ls => ls.EndsWith(Path.DirectorySeparatorChar.ToString()) ? ls : ls + Path.DirectorySeparatorChar).ToArray();

            var favoritesWithExtra = Array.Empty<BaseItem>();
            if (libraryIds.Contains("-1") && allThumbPaths.Any())
            {
                var favorites = LibraryApi.AllUsers.Select(e => e.Key)
                    .SelectMany(u => _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        User = u, IsFavorite = true, PathStartsWithAny = allThumbPaths
                    })).GroupBy(i => i.InternalId).Select(g => g.First()).ToList();

                var expanded = Plugin.LibraryApi.ExpandFavorites(favorites, false, false, false);
                favoritesWithExtra = expanded
                    .Concat(opts.IncludeExtra ? expanded.SelectMany(f => f.GetExtras(LibraryApi.IncludeExtraTypes)) : Enumerable.Empty<BaseItem>())
                    .Where(i => Plugin.LibraryApi.HasMediaInfo(i) && !i.HasImage(ImageType.Chapter))
                    .ToArray();
            }

            var items = Array.Empty<BaseItem>();
            var extras = Array.Empty<BaseItem>();
            if ((!libraryIds.Any() && allThumbPaths.Any()) || (libraryIds.Any(id => id != "-1") && selectedPaths.Any()))
            {
                var q = new InternalItemsQuery
                {
                    MediaTypes = new[] { MediaType.Video },
                    HasAudioStream = true,
                    HasChapterImages = false,
                    PathStartsWithAny = !libraryIds.Any() ? allThumbPaths : selectedPaths
                };
                items = _libraryManager.GetItemList(q);
                if (opts.IncludeExtra)
                {
                    q.ExtraTypes = LibraryApi.IncludeExtraTypes;
                    extras = _libraryManager.GetItemList(q);
                }
            }

            return favoritesWithExtra.Concat(items).Concat(extras)
                .GroupBy(i => i.InternalId).Select(g => g.First())
                .OfType<Video>()
                .Where(v => !BlacklistHelper.IsExcluded(v, BlacklistCategory.VideoThumbnail))
                .ToList();
        }
    }
}
