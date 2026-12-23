using Emby.Media.Common.Extensions;
using EmbyAssistant.Options;
using EmbyAssistant.Properties;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Common.LanguageUtility;
using static EmbyAssistant.Options.GeneralOptions;
using static EmbyAssistant.Options.MediaInfoExtractOptions;
using static EmbyAssistant.Options.MetadataEnhanceOptions;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.Common
{
    public class LibraryApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;
        private readonly IMediaMountManager _mediaMountManager;
        private readonly IUserManager _userManager;

        public static readonly ExtraType[] IncludeExtraTypes =
        {
            ExtraType.AdditionalPart, ExtraType.BehindTheScenes, ExtraType.Clip, ExtraType.DeletedScene,
            ExtraType.Interview, ExtraType.Sample, ExtraType.Scene, ExtraType.ThemeSong, ExtraType.ThemeVideo,
            ExtraType.Trailer
        };

        public static readonly HashSet<string> ExcludedCollectionTypes = new HashSet<string>
        {
            CollectionType.Books.ToString(),
            CollectionType.Photos.ToString(),
            CollectionType.Games.ToString(),
            CollectionType.LiveTv.ToString(),
            CollectionType.Playlists.ToString(),
            CollectionType.BoxSets.ToString()
        };

        public static List<string> LibraryPathsInScope = new List<string>();
        public static Dictionary<User, bool> AllUsers = new Dictionary<User, bool>();
        public static string[] AdminOrderedViews = Array.Empty<string>();

        public LibraryApi(ILibraryManager libraryManager, IProviderManager providerManager, IFileSystem fileSystem,
            IMediaMountManager mediaMountManager, IUserManager userManager)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _fileSystem = fileSystem;
            _mediaMountManager = mediaMountManager;
            _userManager = userManager;

            UpdateLibraryPathsInScope();
            FetchUsers();
        }

        public void UpdateLibraryPathsInScope()
        {
            var validLibraryIds = GetValidLibraryIds(Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.LibraryScope);
            var libraries = _libraryManager.GetVirtualFolders()
                .Where(f => !ExcludedCollectionTypes.Contains(f.CollectionType) &&
                            (!validLibraryIds.Any() || validLibraryIds.Contains(f.Id)))
                .ToList();

            LibraryPathsInScope = libraries.SelectMany(l => l.Locations)
                .Select(ls => ls.EndsWith(Path.DirectorySeparatorChar.ToString()) ? ls : ls + Path.DirectorySeparatorChar)
                .ToList();
        }

        public bool IsLibraryInScope(BaseItem item) =>
            !string.IsNullOrEmpty(item?.Path) &&
            LibraryPathsInScope.Any(l => item.Path.StartsWith(l, StringComparison.OrdinalIgnoreCase));

        public void FetchUsers()
        {
            var allUsers = _userManager.GetUserList(new UserQuery { IsDisabled = false });
            AllUsers.Clear();
            foreach (var user in allUsers)
            {
                AllUsers[user] = _userManager.GetUserById(user.InternalId)?.Policy?.IsAdministrator ?? false;
            }
            FetchAdminOrderedViews();
        }

        public void FetchAdminOrderedViews()
        {
            var firstAdmin = AllUsers.Where(kvp => kvp.Value).Select(u => u.Key).OrderBy(u => u.DateCreated).FirstOrDefault();
            AdminOrderedViews = firstAdmin?.Configuration?.OrderedViews ?? AdminOrderedViews;
        }

        public bool HasMediaInfo(BaseItem item)
        {
            if (item == null || !item.RunTimeTicks.HasValue || item.RunTimeTicks.Value <= 0) return false;
            if (item.Size == 0 && !IsoMediaInfoApi.IsIsoOrBdmvPath(item.Path)) return false;
            return item.GetMediaStreams().Any(i => i.Type == MediaStreamType.Video || i.Type == MediaStreamType.Audio);
        }

        public bool ImageCaptureEnabled(BaseItem item, LibraryOptions libraryOptions)
        {
            var typeName = item.ExtraType == null ? item.GetType().Name : item.DisplayParent?.GetType().Name ?? item.GetType().Name;
            var typeOptions = libraryOptions.GetTypeOptions(typeName);
            return typeOptions?.ImageFetchers?.Any(f => f == "Image Capture" || f == "Embedded Images") is true;
        }

        public bool IsExtractNeeded(BaseItem item, bool enableImageCapture)
        {
            if (item == null) return false;
            if (BlacklistHelper.IsExcluded(item, BlacklistCategory.MediaInfo)) return false;

            if (!HasMediaInfo(item)) return true;
            if (!enableImageCapture) return false;
            if (BlacklistHelper.IsExcluded(item, BlacklistCategory.ImageCapture)) return false;
            if (Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode == PersistMediaInfoOption.Restore.ToString())
                return false;

            var libraryOptions = _libraryManager.GetLibraryOptions(item);
            return item switch
            {
                Video _ => !item.HasImage(ImageType.Primary) && ImageCaptureEnabled(item, libraryOptions),
                Audio _ => !item.HasImage(ImageType.Primary) && ImageCaptureEnabled(item, libraryOptions) &&
                           item.GetMediaStreams().Any(i => i.Type == MediaStreamType.EmbeddedImage),
                _ => false
            };
        }

        public List<BaseItem> FetchExtractQueueItems(List<BaseItem> items)
        {
            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var libraryIds = opts.LibraryScope?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToArray();
            var includeFavorites = libraryIds == null || !libraryIds.Any() || libraryIds.Contains("-1");

            var resultItems = new List<BaseItem>();
            if (IsCatchupTaskSelected(CatchupTask.MediaInfo))
            {
                if (includeFavorites) resultItems = ExpandFavorites(items, true, true, opts.EnableImageCapture);
                var incoming = items.Where(i => i is Video || i is Audio).ToList();

                if (libraryIds == null || !libraryIds.Any())
                    resultItems = resultItems.Concat(incoming).ToList();
                else if (libraryIds.Any(id => id != "-1") && LibraryPathsInScope.Any())
                    resultItems = resultItems.Concat(incoming.Where(i =>
                        LibraryPathsInScope.Any(p => (i.ContainingFolderPath ?? string.Empty).StartsWith(p, StringComparison.OrdinalIgnoreCase)))).ToList();
            }

            if (IsCatchupTaskSelected(CatchupTask.IntroSkip))
            {
                resultItems = resultItems.Concat(Plugin.ChapterApi.SeasonHasIntroCredits(items.OfType<Episode>().ToList())).ToList();
            }

            resultItems = resultItems.Where(i => i.ExtraType is null).GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
            var expanded = resultItems.Concat(opts.IncludeExtra ? resultItems.SelectMany(f => f.GetExtras(IncludeExtraTypes)) : Enumerable.Empty<BaseItem>()).ToList();
            return OrderByDescending(expanded.Where(i => IsExtractNeeded(i, opts.EnableImageCapture)).ToList());
        }

        public List<BaseItem> FetchPreExtractTaskItems()
        {
            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var libraryIds = (opts.LibraryScope ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToArray();
            var libraries = _libraryManager.GetVirtualFolders().Where(f => !libraryIds.Any() || libraryIds.Contains(f.Id)).ToList();

            var favoritesWithExtra = Array.Empty<BaseItem>();
            if (libraryIds.Contains("-1"))
            {
                var favorites = AllUsers.Select(e => e.Key)
                    .SelectMany(user => _libraryManager.GetItemList(new InternalItemsQuery { User = user, IsFavorite = true }))
                    .GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
                var expanded = ExpandFavorites(favorites, false, true, opts.EnableImageCapture);
                favoritesWithExtra = expanded.Concat(opts.IncludeExtra ? expanded.SelectMany(f => f.GetExtras(IncludeExtraTypes)) : Enumerable.Empty<BaseItem>()).ToArray();
            }

            var items = Array.Empty<BaseItem>();
            var extras = Array.Empty<BaseItem>();

            if (!libraryIds.Any() || libraryIds.Any(id => id != "-1"))
            {
                var q = new InternalItemsQuery
                {
                    HasPath = true,
                    HasAudioStream = false,
                    MediaTypes = new[] { MediaType.Video, MediaType.Audio }
                };

                if (libraryIds.Any(id => id != "-1") && libraries.Any())
                {
                    q.PathStartsWithAny = libraries.SelectMany(l => l.Locations)
                        .Select(ls => ls.EndsWith(Path.DirectorySeparatorChar.ToString()) ? ls : ls + Path.DirectorySeparatorChar).ToArray();
                }

                items = _libraryManager.GetItemList(q);

                if (opts.EnableImageCapture)
                {
                    var imgQ = new InternalItemsQuery
                    {
                        HasPath = true,
                        MediaTypes = new[] { MediaType.Video, MediaType.Audio },
                        PathStartsWithAny = q.PathStartsWithAny
                    };
                    var missingImages = _libraryManager.GetItemList(imgQ).Where(i => !i.HasImage(ImageType.Primary));
                    items = items.Concat(missingImages).GroupBy(i => i.InternalId).Select(g => g.First()).ToArray();
                }

                if (opts.IncludeExtra)
                {
                    q.ExtraTypes = IncludeExtraTypes;
                    extras = _libraryManager.GetItemList(q);
                }
            }

            var combined = favoritesWithExtra.Concat(items).Concat(extras).GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
            var filtered = combined.Where(i => IsExtractNeeded(i, opts.EnableImageCapture)).ToList();
            _logger.Info("MediaInfoExtract - Number of items: {0}", filtered.Count);
            return OrderByDescending(filtered);
        }

        public List<BaseItem> FetchPostExtractTaskItems(bool includeAudio)
        {
            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var libraryIds = (opts.LibraryScope ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToArray();
            var libraries = _libraryManager.GetVirtualFolders().Where(f => !libraryIds.Any() || libraryIds.Contains(f.Id)).ToList();

            var q = new InternalItemsQuery
            {
                HasPath = true,
                HasAudioStream = true,
                MediaTypes = includeAudio ? new[] { MediaType.Video, MediaType.Audio } : new[] { MediaType.Video }
            };

            if (libraryIds.Any(id => id != "-1") && libraries.Any())
            {
                q.PathStartsWithAny = libraries.SelectMany(l => l.Locations)
                    .Select(ls => ls.EndsWith(Path.DirectorySeparatorChar.ToString()) ? ls : ls + Path.DirectorySeparatorChar).ToArray();
            }

            var items = _libraryManager.GetItemList(q).ToList();
            if (opts.IncludeExtra)
            {
                q.ExtraTypes = IncludeExtraTypes;
                items = _libraryManager.GetItemList(q).Concat(items).GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
            }

            return OrderByDescending(items);
        }

        public async Task<bool?> OrchestrateMediaInfoProcessAsync(BaseItem taskItem, string source,
            CancellationToken cancellationToken, bool skipImageCapture = false)
        {
            if (BlacklistHelper.IsExcluded(taskItem, BlacklistCategory.MediaInfo))
                return null;

            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var persistMode = opts.PersistMediaInfoMode;
            var persist = (taskItem is Video || (taskItem is Audio && opts.EnableMusicJsonPersist)) &&
                          persistMode != PersistMediaInfoOption.None.ToString();
            var restoreOnly = persistMode == PersistMediaInfoOption.Restore.ToString();

            var filePath = taskItem.Path;
            if (taskItem.IsShortcut)
            {
                filePath = await GetStrmMountPath(filePath).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(filePath)) return null;

            var refreshOptions = Plugin.MediaInfoApi.GetMediaInfoRefreshOptions();
            var directoryService = refreshOptions.DirectoryService;

            // 1) Try restoring from persisted JSON first
            if (persist)
            {
                var restored = await Plugin.MediaInfoApi.DeserializeMediaInfo(taskItem, directoryService, source, restoreOnly).ConfigureAwait(false);
                if (restored)
                {
                    if (Plugin.SubtitleApi.HasExternalSubtitleOrAudioChanged(taskItem, directoryService, true))
                    {
                        await Plugin.SubtitleApi.UpdateExternalSubtitlesAndAudio(taskItem, refreshOptions, false, true, cancellationToken).ConfigureAwait(false);
                    }
                    return false;
                }
            }

            if (restoreOnly) return null;

            // 2) ISO / BDMV extraction path via static ffprobe + MPLS parser
            if (opts.EnableIsoExtract && (IsoMediaInfoApi.IsIsoOrBdmvPath(taskItem.Path) || IsoMediaInfoApi.IsIsoOrBdmvPath(filePath)))
            {
                var isoOk = await Plugin.IsoMediaInfoApi.ExtractIsoMediaInfoAsync(taskItem, filePath, directoryService, cancellationToken).ConfigureAwait(false);
                if (isoOk)
                {
                    if (persist)
                        await Plugin.MediaInfoApi.SerializeMediaInfo(taskItem.InternalId, directoryService, true, source).ConfigureAwait(false);
                    return true;
                }
            }

            // 3) Validate local file existence before probing
            if (Uri.TryCreate(filePath, UriKind.Absolute, out var uri) && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeFile)
            {
                var file = directoryService.GetFile(filePath);
                if (file?.Exists != true && !Directory.Exists(filePath)) return null;
            }

            // 4) Standard Emby RefreshSingleItem with dummy library options (no remote metadata)
            var collectionFolders = (BaseItem[])_libraryManager.GetCollectionFolders(taskItem);
            var libraryOptions = _libraryManager.GetLibraryOptions(taskItem);
            var dummyLibraryOptions = CopyLibraryOptions(libraryOptions);
            dummyLibraryOptions.DisabledLocalMetadataReaders = new[] { "Nfo" };
            dummyLibraryOptions.MetadataSavers = Array.Empty<string>();

            bool allowImgCapture = !skipImageCapture && opts.EnableImageCapture && !BlacklistHelper.IsExcluded(taskItem, BlacklistCategory.ImageCapture);
            foreach (var typeOption in dummyLibraryOptions.TypeOptions)
            {
                typeOption.MetadataFetchers = Array.Empty<string>();
                typeOption.ImageFetchers = allowImgCapture
                    ? (typeOption.ImageFetchers?.Where(f => f == "Image Capture" || f == "Embedded Images").ToArray() ?? Array.Empty<string>())
                    : Array.Empty<string>();
            }

            if (allowImgCapture && !taskItem.HasImage(ImageType.Primary))
            {
                refreshOptions.ImageRefreshMode = MetadataRefreshMode.Default;
            }

            taskItem.DateLastRefreshed = new DateTimeOffset();
            await _providerManager.RefreshSingleItem(taskItem, refreshOptions, collectionFolders, dummyLibraryOptions, cancellationToken).ConfigureAwait(false);

            // 5) Optional post-processing of captured image (aspect ratio / Fanart / DV P5 custom ffmpeg capture)
            if (allowImgCapture && taskItem is Video vid && !skipImageCapture)
            {
                await Plugin.ImagePostProcessor.PostProcessVideoImagesAsync(vid, filePath, directoryService, cancellationToken).ConfigureAwait(false);
            }

            if (persist)
            {
                await Plugin.MediaInfoApi.SerializeMediaInfo(taskItem.InternalId, directoryService, true, source).ConfigureAwait(false);
            }

            return true;
        }

        public List<BaseItem> ExpandFavorites(List<BaseItem> items, bool filterNeeded, bool? preExtract, bool enableImageCapture)
        {
            var itemsMultiVersions = items.SelectMany(v =>
                _libraryManager.GetItemList(new InternalItemsQuery { PresentationUniqueKey = v.PresentationUniqueKey })).ToList();
            var videos = itemsMultiVersions.OfType<Video>().Cast<BaseItem>().ToList();
            var seriesIds = itemsMultiVersions.OfType<Series>().Select(s => s.InternalId)
                .Union(itemsMultiVersions.OfType<Episode>().Select(e => e.SeriesId)).ToArray();

            var episodes = Array.Empty<BaseItem>();
            if (seriesIds.Length > 0)
            {
                episodes = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    HasPath = true,
                    HasAudioStream = !preExtract,
                    MediaTypes = new[] { MediaType.Video },
                    Recursive = true,
                    AncestorIds = seriesIds
                });
            }

            var combined = videos.Concat(episodes).GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
            return filterNeeded ? FilterByFavorites(combined) : combined;
        }

        private List<BaseItem> FilterByFavorites(List<BaseItem> items)
        {
            var videos = AllUsers.Select(e => e.Key).SelectMany(u => items.OfType<Video>().Where(i => i.IsFavoriteOrLiked(u)));
            var episodes = AllUsers.Select(e => e.Key).SelectMany(u => items.OfType<Episode>().GroupBy(e => e.SeriesId)
                .Where(g => g.Any(i => i.IsFavoriteOrLiked(u)) || (g.First().Series != null && g.First().Series.IsFavoriteOrLiked(u)))
                .SelectMany(g => g));
            return videos.Cast<BaseItem>().Concat(episodes).GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
        }

        public List<User> GetUsersByFavorites(BaseItem item)
        {
            var versions = _libraryManager.GetItemList(new InternalItemsQuery { PresentationUniqueKey = item.PresentationUniqueKey });
            return AllUsers.Select(e => e.Key).Where(u => versions.Any(i =>
                ((i is Movie || i is Series) && i.IsFavoriteOrLiked(u)) ||
                (i is Episode e && (e.IsFavoriteOrLiked(u) || (e.Series != null && e.Series.IsFavoriteOrLiked(u)))))).ToList();
        }

        public bool HasFileChanged(BaseItem item, IDirectoryService directoryService)
        {
            if (item.IsFileProtocol)
            {
                var file = directoryService.GetFile(item.Path);
                if (file != null && item.HasDateModifiedChanged(file.LastWriteTimeUtc)) return true;
            }
            return false;
        }

        public async Task<string> GetStrmMountPath(string strmPath)
        {
            if (string.IsNullOrEmpty(strmPath)) return null;
            try
            {
                using var mediaMount = await _mediaMountManager.Mount(strmPath.AsMemory(), null, CancellationToken.None).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(mediaMount?.MountedPath)) return mediaMount.MountedPath;
            }
            catch
            {
                // fallback to reading .strm directly
            }

            try
            {
                if (File.Exists(strmPath))
                {
                    var line = File.ReadLines(strmPath).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
                    return line?.Trim();
                }
            }
            catch
            {
                // ignored
            }

            return null;
        }

        public List<CollectionFolder> GetMovieLibraries() =>
            _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { nameof(CollectionFolder) } })
                .OfType<CollectionFolder>()
                .Where(l => l.CollectionType == CollectionType.Movies.ToString() || l.CollectionType is null)
                .ToList();

        public List<CollectionFolder> GetSeriesLibraries() =>
            _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { nameof(CollectionFolder) } })
                .OfType<CollectionFolder>()
                .Where(l => l.CollectionType == CollectionType.TvShows.ToString() || l.CollectionType is null)
                .ToList();

        public void EnsureLibraryEnabledAutomaticSeriesGrouping()
        {
            foreach (var library in _libraryManager.GetVirtualFolders()
                         .Where(f => f.CollectionType == CollectionType.TvShows.ToString() || f.CollectionType is null))
            {
                var options = library.LibraryOptions;
                if (!options.EnableAutomaticSeriesGrouping && long.TryParse(library.ItemId, out var itemId))
                {
                    options.EnableAutomaticSeriesGrouping = true;
                    CollectionFolder.SaveLibraryOptions(itemId, options);
                }
            }
        }

        public FileSystemMetadata[] GetDeletePaths(BaseItem item)
        {
            var basename = item.FileNameWithoutExtension;
            var folder = _fileSystem.GetDirectoryName(item.Path);
            var extensions = new List<string>
            {
                ".nfo", ".xml", ".srt", ".vtt", ".sub", ".idx", ".txt", ".edl", ".bif", ".smi", ".ttml", ".ass", ".json"
            };
            extensions.AddRange(BaseItem.SupportedImageExtensions);
            var related = _fileSystem.GetFiles(folder, extensions.ToArray(), false, false)
                .Where(i => !string.IsNullOrEmpty(i.FullName) &&
                            Path.GetFileNameWithoutExtension(i.FullName).StartsWith(basename, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            return new[] { new FileSystemMetadata { FullName = item.Path, IsDirectory = item.IsFolder } }.Concat(related).ToArray();
        }

        public async Task RefreshEpisodeMetadata(Episode taskItem, CancellationToken cancellationToken)
        {
            var collectionFolders = (BaseItem[])_libraryManager.GetCollectionFolders(taskItem);
            var dummyLibraryOptions = CopyLibraryOptions(_libraryManager.GetLibraryOptions(taskItem));
            var typeOption = dummyLibraryOptions.TypeOptions.FirstOrDefault(o => o.Type == nameof(Episode));
            if (typeOption != null)
            {
                if (typeOption.MetadataFetchers.Length == 0) typeOption.MetadataFetchers = new[] { "TheMovieDb" };
                if (typeOption.ImageFetchers.Length == 0) typeOption.ImageFetchers = new[] { "TheMovieDb" };
            }

            var refreshOptions = Plugin.MetadataApi.GetMetadataFullRefreshOptions();
            await _providerManager.RefreshSingleItem(taskItem, refreshOptions, collectionFolders, dummyLibraryOptions, cancellationToken).ConfigureAwait(false);
        }

        public static bool IsPremiereDateInScope(Episode item, DateTimeOffset lookBackTime, bool includeNoPrem)
        {
            if (item.PremiereDate.HasValue && item.PremiereDate.Value != DateTimeOffset.MinValue)
                return item.PremiereDate.Value > lookBackTime;
            if (item.Series != null)
            {
                if (item.Series.PremiereDate.HasValue && item.Series.PremiereDate.Value != DateTimeOffset.MinValue)
                    return item.Series.PremiereDate.Value > lookBackTime;
                if (item.Series.ProductionYear is int y && y > 1 && y <= 9999)
                    return y >= lookBackTime.Year;
            }
            return includeNoPrem;
        }

        private bool EpisodeNeedsRefresh(Episode item, DateTimeOffset lookBackTime,
            HashSet<EpisodeRefreshOption> options, bool includeNoPrem)
        {
            var primary = item.GetImageInfo(ImageType.Primary, 0);
            bool dimensionsMatch = item.Width > 0 && item.Height > 0 && item.Width == primary?.Width && item.Height == primary?.Height;
            bool hasProviderIds = item.Series != null &&
                                  (item.Series.HasProviderId(MetadataProviders.Tmdb) ||
                                   item.Series.HasProviderId(MetadataProviders.Imdb) ||
                                   item.Series.HasProviderId(MetadataProviders.Tvdb));

            bool needs = (options.Contains(EpisodeRefreshOption.NoOverview) && string.IsNullOrWhiteSpace(item.Overview)) ||
                         (options.Contains(EpisodeRefreshOption.NoImage) && primary is null) ||
                         (options.Contains(EpisodeRefreshOption.NonChineseOverview) && !IsChinese(item.Overview)) ||
                         (options.Contains(EpisodeRefreshOption.DefaultEpisodeName) && IsDefaultChineseEpisodeName(item.Name)) ||
                         (options.Contains(EpisodeRefreshOption.ReplaceCapturedImage) && dimensionsMatch);

            return needs && hasProviderIds && IsPremiereDateInScope(item, lookBackTime, includeNoPrem);
        }

        public List<Episode> FetchEpisodeRefreshTaskItems()
        {
            var opts = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions;
            var lookBackTime = DateTimeOffset.UtcNow.AddDays(-opts.EpisodeRefreshLookbackDays);
            var scope = Enum.GetValues(typeof(EpisodeRefreshOption)).Cast<EpisodeRefreshOption>()
                .Where(o => (opts.EpisodeRefreshScope ?? string.Empty).IndexOf(o.ToString(), StringComparison.OrdinalIgnoreCase) >= 0)
                .ToHashSet();

            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                HasIndexNumber = true,
                IsLocked = false
            }).OfType<Episode>()
              .Where(e => EpisodeNeedsRefresh(e, lookBackTime, scope, true))
              .OrderByDescending(GetPremiereDateOrDefault)
              .ToList();
        }

        public List<Episode> FetchEpisodeRefreshQueueItems(List<Episode> items)
        {
            var opts = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions;
            var lookBackTime = DateTimeOffset.UtcNow.AddDays(-90);
            var scope = Enum.GetValues(typeof(EpisodeRefreshOption)).Cast<EpisodeRefreshOption>()
                .Where(o => (opts.EpisodeRefreshScope ?? string.Empty).IndexOf(o.ToString(), StringComparison.OrdinalIgnoreCase) >= 0)
                .ToHashSet();

            var result = new List<Episode>();
            foreach (var group in items.Where(i => i.Season != null).GroupBy(i => i.Season))
            {
                var episodes = group.Key.GetEpisodes(new InternalItemsQuery
                {
                    ExcludeItemIds = group.Select(e => e.InternalId).ToArray(),
                    IncludeItemTypes = new[] { nameof(Episode) },
                    HasIndexNumber = true,
                    IsLocked = false
                }).Items.OfType<Episode>().Where(e => EpisodeNeedsRefresh(e, lookBackTime, scope, false));
                result.AddRange(episodes);
            }
            return result;
        }

        private static List<BaseItem> OrderByDescending(List<BaseItem> items) =>
            items.OrderBy(i => i.ExtraType is null ? 0 : 1)
                 .ThenByDescending(i => i is Episode e ? GetPremiereDateOrDefault(e) : (i.ExtraType != null ? i.DateCreated : i.PremiereDate ?? i.DateCreated))
                 .ThenByDescending(i => i.IndexNumber ?? int.MinValue)
                 .ToList();

        private static DateTimeOffset GetPremiereDateOrDefault(Episode item)
        {
            if (item.PremiereDate.HasValue && item.PremiereDate.Value != DateTimeOffset.MinValue) return item.PremiereDate.Value;
            if (item.Series != null)
            {
                if (item.Series.PremiereDate.HasValue && item.Series.PremiereDate.Value != DateTimeOffset.MinValue)
                    return item.Series.PremiereDate.Value;
                if (item.Series.ProductionYear is int y && y > 1 && y <= 9999)
                    return new DateTimeOffset(new DateTime(y, 1, 1), TimeSpan.Zero);
            }
            return item.DateCreated;
        }

        public static LibraryOptions CopyLibraryOptions(LibraryOptions src) =>
            new LibraryOptions
            {
                EnableArchiveMediaFiles = src.EnableArchiveMediaFiles,
                EnablePhotos = src.EnablePhotos,
                EnableRealtimeMonitor = src.EnableRealtimeMonitor,
                EnableMarkerDetection = src.EnableMarkerDetection,
                EnableMarkerDetectionDuringLibraryScan = src.EnableMarkerDetectionDuringLibraryScan,
                IntroDetectionFingerprintLength = src.IntroDetectionFingerprintLength,
                EnableChapterImageExtraction = src.EnableChapterImageExtraction,
                ExtractChapterImagesDuringLibraryScan = src.ExtractChapterImagesDuringLibraryScan,
                DownloadImagesInAdvance = src.DownloadImagesInAdvance,
                CacheImages = src.CacheImages,
                PathInfos = src.PathInfos?.Select(p => new MediaPathInfo
                {
                    Path = p.Path, NetworkPath = p.NetworkPath, Username = p.Username, Password = p.Password
                }).ToArray() ?? Array.Empty<MediaPathInfo>(),
                IgnoreHiddenFiles = src.IgnoreHiddenFiles,
                IgnoreFileExtensions = src.IgnoreFileExtensions?.Clone() as string[] ?? Array.Empty<string>(),
                SaveLocalMetadata = src.SaveLocalMetadata,
                SaveMetadataHidden = src.SaveMetadataHidden,
                SaveLocalThumbnailSets = src.SaveLocalThumbnailSets,
                ImportPlaylists = src.ImportPlaylists,
                EnableAutomaticSeriesGrouping = src.EnableAutomaticSeriesGrouping,
                ShareEmbeddedMusicAlbumImages = src.ShareEmbeddedMusicAlbumImages,
                EnableEmbeddedTitles = src.EnableEmbeddedTitles,
                EnableAudioResume = src.EnableAudioResume,
                AutoGenerateChapters = src.AutoGenerateChapters,
                AutomaticRefreshIntervalDays = src.AutomaticRefreshIntervalDays,
                PlaceholderMetadataRefreshIntervalDays = src.PlaceholderMetadataRefreshIntervalDays,
                PreferredMetadataLanguage = src.PreferredMetadataLanguage,
                PreferredImageLanguage = src.PreferredImageLanguage,
                ContentType = src.ContentType,
                MetadataCountryCode = src.MetadataCountryCode,
                MetadataSavers = src.MetadataSavers?.Clone() as string[] ?? Array.Empty<string>(),
                DisabledLocalMetadataReaders = src.DisabledLocalMetadataReaders?.Clone() as string[] ?? Array.Empty<string>(),
                LocalMetadataReaderOrder = src.LocalMetadataReaderOrder?.Clone() as string[],
                DisabledLyricsFetchers = src.DisabledLyricsFetchers?.Clone() as string[] ?? Array.Empty<string>(),
                SaveLyricsWithMedia = src.SaveLyricsWithMedia,
                LyricsDownloadMaxAgeDays = src.LyricsDownloadMaxAgeDays,
                LyricsFetcherOrder = src.LyricsFetcherOrder?.Clone() as string[] ?? Array.Empty<string>(),
                LyricsDownloadLanguages = src.LyricsDownloadLanguages?.Clone() as string[] ?? Array.Empty<string>(),
                DisabledSubtitleFetchers = src.DisabledSubtitleFetchers?.Clone() as string[] ?? Array.Empty<string>(),
                SubtitleFetcherOrder = src.SubtitleFetcherOrder?.Clone() as string[] ?? Array.Empty<string>(),
                SkipSubtitlesIfEmbeddedSubtitlesPresent = src.SkipSubtitlesIfEmbeddedSubtitlesPresent,
                SkipSubtitlesIfAudioTrackMatches = src.SkipSubtitlesIfAudioTrackMatches,
                SubtitleDownloadLanguages = src.SubtitleDownloadLanguages?.Clone() as string[] ?? Array.Empty<string>(),
                SubtitleDownloadMaxAgeDays = src.SubtitleDownloadMaxAgeDays,
                RequirePerfectSubtitleMatch = src.RequirePerfectSubtitleMatch,
                SaveSubtitlesWithMedia = src.SaveSubtitlesWithMedia,
                ForcedSubtitlesOnly = src.ForcedSubtitlesOnly,
                HearingImpairedSubtitlesOnly = src.HearingImpairedSubtitlesOnly,
                CollapseSingleItemFolders = src.CollapseSingleItemFolders,
                EnableAdultMetadata = src.EnableAdultMetadata,
                ImportCollections = src.ImportCollections,
                MinCollectionItems = src.MinCollectionItems,
                MusicFolderStructure = src.MusicFolderStructure,
                MinResumePct = src.MinResumePct,
                MaxResumePct = src.MaxResumePct,
                MinResumeDurationSeconds = src.MinResumeDurationSeconds,
                ThumbnailImagesIntervalSeconds = src.ThumbnailImagesIntervalSeconds,
                SampleIgnoreSize = src.SampleIgnoreSize,
                TypeOptions = src.TypeOptions?.Select(t => new TypeOptions
                {
                    Type = t.Type,
                    MetadataFetchers = t.MetadataFetchers?.Clone() as string[] ?? Array.Empty<string>(),
                    MetadataFetcherOrder = t.MetadataFetcherOrder?.Clone() as string[] ?? Array.Empty<string>(),
                    ImageFetchers = t.ImageFetchers?.Clone() as string[] ?? Array.Empty<string>(),
                    ImageFetcherOrder = t.ImageFetcherOrder?.Clone() as string[] ?? Array.Empty<string>(),
                    ImageOptions = t.ImageOptions?.Select(i => new ImageOption { Type = i.Type, Limit = i.Limit, MinWidth = i.MinWidth }).ToArray() ?? Array.Empty<ImageOption>()
                }).ToArray() ?? Array.Empty<TypeOptions>()
            };
    }
}
