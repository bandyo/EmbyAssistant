using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.Common
{
    public class MediaInfoApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IMediaSourceManager _mediaSourceManager;
        private readonly IItemRepository _itemRepository;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IFileSystem _fileSystem;
        private readonly IProviderManager _providerManager;

        private const string MediaInfoFileExtension = "-mediainfo.json";

        private readonly bool _fallbackApproach;
        private readonly MethodInfo _getStaticMediaSources;

        public class MusicMetadataSnapshot
        {
            public string Name { get; set; }
            public string Album { get; set; }
            public string[] Artists { get; set; }
            public string[] AlbumArtists { get; set; }
            public string[] Genres { get; set; }
            public int? ProductionYear { get; set; }
            public int? IndexNumber { get; set; }
            public int? ParentIndexNumber { get; set; }
        }

        public class MediaSourceWithChapters
        {
            public MediaSourceInfo MediaSourceInfo { get; set; }
            public List<ChapterInfo> Chapters { get; set; } = new List<ChapterInfo>();
            public bool? ZeroFingerprintConfidence { get; set; }
            public string EmbeddedImage { get; set; }
            public MusicMetadataSnapshot AudioMetadata { get; set; }
        }

        public MediaInfoApi(ILibraryManager libraryManager, IFileSystem fileSystem, IProviderManager providerManager,
            IMediaSourceManager mediaSourceManager, IItemRepository itemRepository, IJsonSerializer jsonSerializer,
            ILibraryMonitor libraryMonitor)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _fileSystem = fileSystem;
            _providerManager = providerManager;
            _mediaSourceManager = mediaSourceManager;
            _itemRepository = itemRepository;
            _jsonSerializer = jsonSerializer;

            if (Plugin.Instance.ApplicationHost.ApplicationVersion >= new Version("4.9.0.25"))
            {
                try
                {
                    _getStaticMediaSources = mediaSourceManager.GetType()
                        .GetMethod("GetStaticMediaSources",
                            new[]
                            {
                                typeof(BaseItem), typeof(bool), typeof(bool), typeof(bool), typeof(LibraryOptions),
                                typeof(DeviceProfile), typeof(User)
                            });
                    _fallbackApproach = _getStaticMediaSources != null;
                }
                catch (Exception e)
                {
                    _logger.Debug("MediaInfoApi 4.9 signature probe error: {0}", e.Message);
                }
            }

            try
            {
                var asm = Assembly.Load("Emby.Server.Implementations");
                var lmType = asm.GetType("Emby.Server.Implementations.IO.LibraryMonitor");
                var field = lmType?.GetField("_alwaysIgnoreExtensions", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field?.GetValue(libraryMonitor) is string[] currentArray && !currentArray.Contains(".json"))
                {
                    var newArray = new string[currentArray.Length + 1];
                    Array.Copy(currentArray, newArray, currentArray.Length);
                    newArray[newArray.Length - 1] = ".json";
                    field.SetValue(libraryMonitor, newArray);
                }
            }
            catch (Exception e)
            {
                _logger.Debug("MediaInfoApi ignore .json setup skipped: {0}", e.Message);
            }
        }

        public List<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enableAlternateMediaSources)
        {
            var options = _libraryManager.GetLibraryOptions(item);
            if (!_fallbackApproach)
            {
                return _mediaSourceManager.GetStaticMediaSources(item, enableAlternateMediaSources, false, options, null, null);
            }

            return (List<MediaSourceInfo>)_getStaticMediaSources.Invoke(_mediaSourceManager,
                new object[] { item, enableAlternateMediaSources, false, false, options, null, null });
        }

        public MetadataRefreshOptions GetMediaInfoRefreshOptions() =>
            new MetadataRefreshOptions(new DirectoryService(_logger, _fileSystem))
            {
                EnableRemoteContentProbe = true,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllMetadata = false,
                ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                ReplaceAllImages = false,
                EnableThumbnailImageExtraction = false,
                EnableSubtitleDownloading = false
            };

        public static string GetMediaInfoJsonPath(BaseItem item)
        {
            var jsonRootFolder = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.MediaInfoJsonRootFolder;
            var folder = item.ContainingFolderPath ?? string.Empty;
            var relativePath = folder;

            if (!string.IsNullOrEmpty(jsonRootFolder) && Path.IsPathRooted(folder))
            {
                relativePath = Path.GetRelativePath(Path.GetPathRoot(folder)!, folder);
            }

            return !string.IsNullOrEmpty(jsonRootFolder)
                ? Path.Combine(jsonRootFolder, relativePath, item.FileNameWithoutExtension + MediaInfoFileExtension)
                : Path.Combine(folder, item.FileNameWithoutExtension + MediaInfoFileExtension);
        }

        public async Task<List<MediaSourceWithChapters>> BuildMediaInfoPayloadAsync(BaseItem item, bool sanitizeForDistributed = false)
        {
            var options = _libraryManager.GetLibraryOptions(item);
            var mediaSources = item.GetMediaSources(false, false, options) ?? new List<MediaSourceInfo>();
            var chapters = _itemRepository.GetChapters(item) ?? new List<ChapterInfo>();

            if (sanitizeForDistributed)
            {
                chapters = chapters.Where(c =>
                    c.MarkerType != MarkerType.IntroStart &&
                    c.MarkerType != MarkerType.IntroEnd &&
                    c.MarkerType != MarkerType.CreditsStart).ToList();
            }

            var payload = mediaSources.Select(ms => new MediaSourceWithChapters
            {
                MediaSourceInfo = ms,
                Chapters = chapters.Select(c => new ChapterInfo
                {
                    Name = c.Name,
                    MarkerType = c.MarkerType,
                    StartPositionTicks = c.StartPositionTicks,
                    ChapterIndex = c.ChapterIndex,
                    ImageTag = null
                }).ToList()
            }).ToList();

            foreach (var entry in payload)
            {
                entry.MediaSourceInfo.Id = null;
                entry.MediaSourceInfo.ItemId = null;
                entry.MediaSourceInfo.Path = null;

                if (entry.MediaSourceInfo.MediaStreams != null)
                {
                    if (sanitizeForDistributed)
                    {
                        entry.MediaSourceInfo.MediaStreams = entry.MediaSourceInfo.MediaStreams
                            .Where(m => !(m.IsExternal && m.Type == MediaStreamType.Subtitle))
                            .ToList();
                    }
                    else
                    {
                        foreach (var sub in entry.MediaSourceInfo.MediaStreams.Where(m =>
                                     m.IsExternal && m.Type == MediaStreamType.Subtitle && m.Protocol == MediaProtocol.File &&
                                     !string.IsNullOrEmpty(m.Path)))
                        {
                            sub.Path = _fileSystem.GetFileInfo(sub.Path).Name;
                        }
                    }
                }

                if (!sanitizeForDistributed && item is Episode)
                {
                    entry.ZeroFingerprintConfidence =
                        !string.IsNullOrEmpty(_itemRepository.GetIntroDetectionFailureResult(item.InternalId));
                }

                if (item is Audio audio && Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableMusicJsonPersist)
                {
                    entry.AudioMetadata = new MusicMetadataSnapshot
                    {
                        Name = audio.Name,
                        Album = audio.Album,
                        Artists = audio.Artists,
                        AlbumArtists = audio.AlbumArtists,
                        Genres = audio.Genres,
                        ProductionYear = audio.ProductionYear,
                        IndexNumber = audio.IndexNumber,
                        ParentIndexNumber = audio.ParentIndexNumber
                    };

                    var primaryImageInfo = audio.GetImageInfo(ImageType.Primary, 0);
                    if (primaryImageInfo != null && _fileSystem.FileExists(primaryImageInfo.Path))
                    {
                        var imageBytes = await _fileSystem.ReadAllBytesAsync(primaryImageInfo.Path, CancellationToken.None).ConfigureAwait(false);
                        entry.EmbeddedImage = Convert.ToBase64String(imageBytes);
                    }
                }
            }

            return payload;
        }

        public static void SanitizeDistributedPayload(List<MediaSourceWithChapters> payload)
        {
            if (payload == null) return;
            foreach (var entry in payload)
            {
                if (entry?.MediaSourceInfo?.MediaStreams != null)
                {
                    entry.MediaSourceInfo.MediaStreams = entry.MediaSourceInfo.MediaStreams
                        .Where(m => !(m.IsExternal && m.Type == MediaStreamType.Subtitle))
                        .ToList();
                }

                if (entry?.Chapters != null)
                {
                    entry.Chapters = entry.Chapters
                        .Where(c => c.MarkerType != MarkerType.IntroStart &&
                                    c.MarkerType != MarkerType.IntroEnd &&
                                    c.MarkerType != MarkerType.CreditsStart)
                        .ToList();
                }

                if (entry != null)
                {
                    entry.ZeroFingerprintConfidence = null;
                }
            }
        }

        private async Task<bool> SerializeMediaInfo(BaseItem item, IDirectoryService directoryService, bool overwrite, string source)
        {
            var mediaInfoJsonPath = GetMediaInfoJsonPath(item);
            var file = directoryService.GetFile(mediaInfoJsonPath);

            if (overwrite || file?.Exists != true)
            {
                try
                {
                    var payload = await BuildMediaInfoPayloadAsync(item, false).ConfigureAwait(false);
                    var parentDir = Path.GetDirectoryName(mediaInfoJsonPath);
                    if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

                    _jsonSerializer.SerializeToFile(payload, mediaInfoJsonPath);
                    _logger.Info("MediaInfoPersist - Serialization Success ({0}): {1}", source, mediaInfoJsonPath);
                    return true;
                }
                catch (Exception e)
                {
                    _logger.Error("MediaInfoPersist - Serialization Failed ({0}): {1} - {2}", source, mediaInfoJsonPath, e.Message);
                }
            }

            return false;
        }

        public async Task<bool> SerializeMediaInfo(long itemId, IDirectoryService directoryService, bool overwrite, string source)
        {
            var workItem = _libraryManager.GetItemById(itemId);
            if (workItem == null || !Plugin.LibraryApi.HasMediaInfo(workItem))
                return false;

            if (!Plugin.LibraryApi.IsLibraryInScope(workItem)) return false;

            var ds = directoryService ?? new DirectoryService(_logger, _fileSystem);
            return await SerializeMediaInfo(workItem, ds, overwrite, source).ConfigureAwait(false);
        }

        public async Task<bool> ApplyMediaInfoPayloadAsync(BaseItem workItem, MediaSourceWithChapters entry,
            IDirectoryService directoryService, string source, bool ignoreFileChange, bool restoreChapters = true)
        {
            if (workItem == null || entry?.MediaSourceInfo == null) return false;
            if (!entry.MediaSourceInfo.RunTimeTicks.HasValue || entry.MediaSourceInfo.RunTimeTicks.Value <= 0) return false;
            if (!ignoreFileChange && Plugin.LibraryApi.HasFileChanged(workItem, directoryService)) return false;

            if (entry.MediaSourceInfo.MediaStreams != null)
            {
                foreach (var sub in entry.MediaSourceInfo.MediaStreams.Where(m =>
                             m.IsExternal && m.Type == MediaStreamType.Subtitle && m.Protocol == MediaProtocol.File &&
                             !string.IsNullOrEmpty(m.Path)))
                {
                    sub.Path = Path.Combine(workItem.ContainingFolderPath ?? string.Empty,
                        _fileSystem.GetFileInfo(sub.Path).Name);
                }

                _itemRepository.SaveMediaStreams(workItem.InternalId, entry.MediaSourceInfo.MediaStreams, CancellationToken.None);
            }

            // Restore Audio metadata (Album, Artists, AlbumArtists, Genres, Year, Track/Disc) + Embedded Cover
            if (workItem is Audio audio && Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableMusicJsonPersist)
            {
                if (entry.AudioMetadata != null)
                {
                    if (!string.IsNullOrEmpty(entry.AudioMetadata.Name) && string.IsNullOrEmpty(audio.Name))
                        audio.Name = entry.AudioMetadata.Name;
                    if (!string.IsNullOrEmpty(entry.AudioMetadata.Album))
                        audio.Album = entry.AudioMetadata.Album;
                    if (entry.AudioMetadata.Artists != null && entry.AudioMetadata.Artists.Length > 0)
                        audio.Artists = entry.AudioMetadata.Artists;
                    if (entry.AudioMetadata.AlbumArtists != null && entry.AudioMetadata.AlbumArtists.Length > 0)
                        audio.AlbumArtists = entry.AudioMetadata.AlbumArtists;
                    if (entry.AudioMetadata.Genres != null && entry.AudioMetadata.Genres.Length > 0)
                        audio.Genres = entry.AudioMetadata.Genres;
                    if (entry.AudioMetadata.ProductionYear.HasValue)
                        audio.ProductionYear = entry.AudioMetadata.ProductionYear;
                    if (entry.AudioMetadata.IndexNumber.HasValue)
                        audio.IndexNumber = entry.AudioMetadata.IndexNumber;
                    if (entry.AudioMetadata.ParentIndexNumber.HasValue)
                        audio.ParentIndexNumber = entry.AudioMetadata.ParentIndexNumber;
                }

                if (!string.IsNullOrEmpty(entry.EmbeddedImage))
                {
                    try
                    {
                        var imageBytes = Convert.FromBase64String(entry.EmbeddedImage);
                        var tempPath = Path.Combine(Plugin.Instance.ApplicationPaths.TempDirectory, Guid.NewGuid() + ".jpg");
                        await _fileSystem.WriteAllBytesAsync(tempPath, imageBytes, CancellationToken.None).ConfigureAwait(false);
                        var libraryOptions = _libraryManager.GetLibraryOptions(audio);
                        await _providerManager.SaveImage(audio, libraryOptions, tempPath, ImageType.Primary,
                            null, Array.Empty<long>(), directoryService, false, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("Audio embedded image restore failed ({0}): {1}", source, ex.Message);
                    }
                }
            }

            workItem.Size = entry.MediaSourceInfo.Size.GetValueOrDefault();
            workItem.RunTimeTicks = entry.MediaSourceInfo.RunTimeTicks;
            workItem.Container = entry.MediaSourceInfo.Container;
            workItem.TotalBitrate = entry.MediaSourceInfo.Bitrate.GetValueOrDefault();

            var videoStream = entry.MediaSourceInfo.MediaStreams?
                .Where(s => s.Type == MediaStreamType.Video && s.Width.HasValue && s.Height.HasValue)
                .OrderByDescending(s => (long)s.Width.Value * s.Height.Value)
                .FirstOrDefault();

            if (videoStream != null)
            {
                workItem.Width = videoStream.Width.GetValueOrDefault();
                workItem.Height = videoStream.Height.GetValueOrDefault();
            }

            _libraryManager.UpdateItems(new List<BaseItem> { workItem }, null,
                ItemUpdateType.MetadataImport, false, false, null, CancellationToken.None);

            if (restoreChapters && workItem is Video video)
            {
                await DeserializeChapterInfo(video, entry.Chapters ?? new List<ChapterInfo>(), directoryService, source).ConfigureAwait(false);

                if (video is Episode && entry.ZeroFingerprintConfidence is true)
                {
                    _itemRepository.LogIntroDetectionFailureFailure(video.InternalId, workItem.DateModified.ToUnixTimeSeconds());
                }
            }

            return true;
        }

        public async Task<bool> DeserializeMediaInfo(BaseItem item, IDirectoryService directoryService, string source, bool ignoreFileChange)
        {
            var workItem = _libraryManager.GetItemById(item.InternalId);
            if (workItem == null) return false;
            if (Plugin.LibraryApi.HasMediaInfo(workItem)) return true;

            var mediaInfoJsonPath = GetMediaInfoJsonPath(item);
            var file = directoryService.GetFile(mediaInfoJsonPath);
            if (file?.Exists != true) return false;

            try
            {
                var list = await _jsonSerializer.DeserializeFromFileAsync<List<MediaSourceWithChapters>>(mediaInfoJsonPath).ConfigureAwait(false);
                var entry = list?.FirstOrDefault();
                if (entry == null) return false;

                var applied = await ApplyMediaInfoPayloadAsync(workItem, entry, directoryService, source, ignoreFileChange).ConfigureAwait(false);
                if (applied)
                {
                    _logger.Info("MediaInfoPersist - Deserialization Success ({0}): {1}", source, mediaInfoJsonPath);
                }
                return applied;
            }
            catch (Exception e)
            {
                _logger.Error("MediaInfoPersist - Deserialization Failed ({0}): {1} - {2}", source, mediaInfoJsonPath, e.Message);
                return false;
            }
        }

        public void DeleteMediaInfoJson(BaseItem item, IDirectoryService directoryService, string source)
        {
            var mediaInfoJsonPath = GetMediaInfoJsonPath(item);
            var file = directoryService.GetFile(mediaInfoJsonPath);
            if (file?.Exists != true) return;

            try
            {
                _logger.Info("MediaInfoPersist - Deleting ({0}): {1}", source, mediaInfoJsonPath);
                _fileSystem.DeleteFile(mediaInfoJsonPath);

                var jsonRoot = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.MediaInfoJsonRootFolder;
                if (!string.IsNullOrWhiteSpace(jsonRoot))
                {
                    jsonRoot = _fileSystem.GetFullPath(jsonRoot).TrimEnd(Path.DirectorySeparatorChar);
                    var currentDir = _fileSystem.GetFullPath(_fileSystem.GetDirectoryName(mediaInfoJsonPath) ?? string.Empty);

                    while (!string.IsNullOrEmpty(currentDir) &&
                           !string.Equals(currentDir, jsonRoot, StringComparison.OrdinalIgnoreCase) &&
                           CommonUtility.IsDirectoryEmpty(currentDir))
                    {
                        _fileSystem.DeleteDirectory(currentDir, false);
                        currentDir = Path.GetDirectoryName(currentDir);
                    }
                }
            }
            catch (Exception e)
            {
                _logger.Debug("DeleteMediaInfoJson failed: {0}", e.Message);
            }
        }

        public async Task<bool> DeserializeIntroMarker(Episode item, IDirectoryService directoryService, string source)
        {
            var mediaInfoJsonPath = GetMediaInfoJsonPath(item);
            var file = directoryService.GetFile(mediaInfoJsonPath);
            if (file?.Exists != true) return false;

            try
            {
                var list = await _jsonSerializer.DeserializeFromFileAsync<List<MediaSourceWithChapters>>(mediaInfoJsonPath).ConfigureAwait(false);
                var entry = list?.FirstOrDefault();
                if (entry == null) return false;

                if (entry.ZeroFingerprintConfidence is true)
                {
                    _itemRepository.LogIntroDetectionFailureFailure(item.InternalId, item.DateModified.ToUnixTimeSeconds());
                    return true;
                }

                var introStart = entry.Chapters?.FirstOrDefault(c => c.MarkerType == MarkerType.IntroStart);
                var introEnd = entry.Chapters?.FirstOrDefault(c => c.MarkerType == MarkerType.IntroEnd);
                if (introStart != null && introEnd != null && introEnd.StartPositionTicks > introStart.StartPositionTicks)
                {
                    var chapters = _itemRepository.GetChapters(item);
                    chapters.RemoveAll(c => c.MarkerType == MarkerType.IntroStart || c.MarkerType == MarkerType.IntroEnd);
                    chapters.Add(introStart);
                    chapters.Add(introEnd);
                    chapters.Sort((c1, c2) => c1.StartPositionTicks.CompareTo(c2.StartPositionTicks));
                    _itemRepository.SaveChapters(item.InternalId, chapters);
                    return true;
                }
            }
            catch (Exception e)
            {
                _logger.Debug("DeserializeIntroMarker failed ({0}): {1}", source, e.Message);
            }

            return false;
        }

        public async Task<bool> DeserializeChapterInfo(Video item, List<ChapterInfo> chapters,
            IDirectoryService directoryService, string source)
        {
            var thumbnailResult = false;
            var localThumbnailSets = Video.GetLocalThumbnailSetInfos(item.Path, item.Id, false, directoryService);
            if (localThumbnailSets.Length > 0)
            {
                var options = _libraryManager.GetLibraryOptions(item);
                var dummyOptions = new LibraryOptions
                {
                    ThumbnailImagesIntervalSeconds = options.ThumbnailImagesIntervalSeconds > 0 ? options.ThumbnailImagesIntervalSeconds : 10,
                    CacheImages = options.CacheImages
                };
                thumbnailResult = await Plugin.VideoThumbnailApi.RefreshThumbnailImages(item, dummyOptions, directoryService,
                    chapters, false, false, CancellationToken.None).ConfigureAwait(false);
            }

            _itemRepository.SaveChapters(item.InternalId, true, chapters);
            return thumbnailResult;
        }

        public void ClearChapterImagesAndBif(BaseItem rootItem)
        {
            var videos = ExpandVideosRecursively(rootItem);
            var ds = new DirectoryService(_logger, _fileSystem);

            foreach (var video in videos)
            {
                try
                {
                    var chapters = _itemRepository.GetChapters(video) ?? new List<ChapterInfo>();
                    foreach (var ch in chapters) ch.ImageTag = null;
                    _itemRepository.SaveChapters(video.InternalId, true, chapters);

                    var metaPath = video.GetInternalMetadataPath();
                    if (!string.IsNullOrEmpty(metaPath) && Directory.Exists(metaPath))
                    {
                        var chaptersDir = Path.Combine(metaPath, "chapters");
                        if (Directory.Exists(chaptersDir))
                            _fileSystem.DeleteDirectory(chaptersDir, true);

                        foreach (var bif in Directory.EnumerateFiles(metaPath, "*.bif"))
                            _fileSystem.DeleteFile(bif);
                    }

                    // Also remove local .bif next to media file if present
                    var localBifs = Video.GetLocalThumbnailSetInfos(video.Path, video.Id, false, ds);
                    foreach (var bifInfo in localBifs)
                    {
                        if (!string.IsNullOrEmpty(bifInfo.Path) && _fileSystem.FileExists(bifInfo.Path))
                            _fileSystem.DeleteFile(bifInfo.Path);
                    }

                    _logger.Info("ClearChapterImages - Cleared chapters/BIF for: {0}", video.Path);
                }
                catch (Exception ex)
                {
                    _logger.Debug("ClearChapterImages failed for {0}: {1}", video.Name, ex.Message);
                }
            }
        }

        public void ClearMediaInfoRecursively(BaseItem rootItem)
        {
            var targets = ExpandMediaItemsRecursively(rootItem);
            var ds = new DirectoryService(_logger, _fileSystem);

            foreach (var item in targets)
            {
                try
                {
                    _itemRepository.SaveMediaStreams(item.InternalId, new List<MediaStream>(), CancellationToken.None);
                    _itemRepository.SaveChapters(item.InternalId, true, new List<ChapterInfo>());
                    Plugin.ChapterApi.DeleteFingerprintFiles(item);

                    if (item is Video video)
                    {
                        var metaPath = video.GetInternalMetadataPath();
                        if (!string.IsNullOrEmpty(metaPath) && Directory.Exists(metaPath))
                        {
                            var chaptersDir = Path.Combine(metaPath, "chapters");
                            if (Directory.Exists(chaptersDir))
                                _fileSystem.DeleteDirectory(chaptersDir, true);
                            foreach (var bif in Directory.EnumerateFiles(metaPath, "*.bif"))
                                _fileSystem.DeleteFile(bif);
                        }
                    }

                    item.Size = 0;
                    item.RunTimeTicks = null;
                    item.TotalBitrate = 0;
                    item.Width = 0;
                    item.Height = 0;
                    item.Container = null;

                    _libraryManager.UpdateItems(new List<BaseItem> { item }, null,
                        ItemUpdateType.MetadataEdit, false, false, null, CancellationToken.None);

                    DeleteMediaInfoJson(item, ds, "ClearMediaInfo");
                    _logger.Info("ClearMediaInfo - Cleared MediaInfo for: {0}", item.Path);
                }
                catch (Exception ex)
                {
                    _logger.Debug("ClearMediaInfo failed for {0}: {1}", item.Name, ex.Message);
                }
            }
        }

        private List<Video> ExpandVideosRecursively(BaseItem rootItem) =>
            ExpandMediaItemsRecursively(rootItem).OfType<Video>().ToList();

        private List<BaseItem> ExpandMediaItemsRecursively(BaseItem rootItem)
        {
            if (rootItem == null) return new List<BaseItem>();
            var list = new List<BaseItem>();

            if (rootItem is Folder folder)
            {
                list.AddRange(folder.GetItemList(new InternalItemsQuery
                {
                    Recursive = true,
                    MediaTypes = new[] { MediaType.Video, MediaType.Audio }
                }));
            }
            else
            {
                list.Add(rootItem);
                if (rootItem is Video v)
                {
                    var altIds = v.GetAlternateVersionIds();
                    if (altIds != null && altIds.Count > 0)
                    {
                        list.AddRange(_libraryManager.GetItemList(new InternalItemsQuery { ItemIds = altIds.ToArray() }));
                    }
                }
            }

            var extras = list.SelectMany(i => i.GetExtras(LibraryApi.IncludeExtraTypes)).ToList();
            return list.Concat(extras).GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
        }

        public void QueueRefreshAlternateVersions(BaseItem item, MetadataRefreshOptions options, bool force)
        {
            if (!(item is Video video)) return;
            var altIds = video.GetAlternateVersionIds();
            if (!altIds.Any()) return;

            var itemsToRefresh = force
                ? altIds
                : _libraryManager.GetItemList(new InternalItemsQuery
                {
                    ItemIds = altIds.ToArray(),
                    HasPath = true,
                    HasAudioStream = false,
                    MediaTypes = new[] { MediaType.Video }
                }).Select(i => i.InternalId);

            foreach (var altId in itemsToRefresh)
            {
                _providerManager.QueueRefresh(altId, options, RefreshPriority.Normal);
            }
        }
    }
}
