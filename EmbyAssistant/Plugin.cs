using Emby.Media.Common.Extensions;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using EmbyAssistant.Common;
using EmbyAssistant.IntroSkip;
using EmbyAssistant.Mod;
using EmbyAssistant.Options;
using EmbyAssistant.Properties;
using EmbyAssistant.ScheduledTask;
using EmbyAssistant.Web.Helper;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using static EmbyAssistant.Options.GeneralOptions;
using static EmbyAssistant.Options.IntroSkipOptions;
using static EmbyAssistant.Options.MediaInfoExtractOptions;
using static EmbyAssistant.Options.MetadataEnhanceOptions;
using static EmbyAssistant.Options.OptionUtility;
using static EmbyAssistant.Options.SearchOptions;

namespace EmbyAssistant
{
    public class Plugin : BasePluginSimpleUI<PluginOptions>, IHasThumbImage
    {
        public static Plugin Instance { get; private set; }
        public static LibraryApi LibraryApi { get; private set; }
        public static MediaInfoApi MediaInfoApi { get; private set; }
        public static IsoMediaInfoApi IsoMediaInfoApi { get; private set; }
        public static ImagePostProcessor ImagePostProcessor { get; private set; }
        public static ChapterApi ChapterApi { get; private set; }
        public static FingerprintApi FingerprintApi { get; private set; }
        public static IntroDbApi IntroDbApi { get; private set; }
        public static NotificationApi NotificationApi { get; private set; }
        public static SubtitleApi SubtitleApi { get; private set; }
        public static PlaySessionMonitor PlaySessionMonitor { get; private set; }
        public static PlaybackEnhanceMonitor PlaybackEnhanceMonitor { get; private set; }
        public static MetadataApi MetadataApi { get; private set; }
        public static LocalTmdbApi LocalTmdbApi { get; private set; }
        public static DoubanApi DoubanApi { get; private set; }
        public static VideoThumbnailApi VideoThumbnailApi { get; private set; }
        public static ChineseSearchIndex ChineseSearchIndex { get; private set; }
        public static PatchManager PatchManager { get; private set; }

        private readonly Guid _id = new Guid("c7f19a42-5b83-4d2e-9a61-8f302e4b7d19");

        public readonly ILogger Logger;
        public readonly IApplicationHost ApplicationHost;
        public readonly IApplicationPaths ApplicationPaths;

        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;
        private readonly ITaskManager _taskManager;

        private bool _suppressOnOptionsSaved;
        private int _currentMaxConcurrentCount;
        private int _currentTier2ConcurrentCount;
        private bool _currentPersistMediaInfo;
        private bool _currentMediaInfoRestoreMode;
        private bool _currentCatchupMode;
        private bool _currentEnableIntroSkip;
        private bool _currentUnlockIntroSkip;
        private bool _currentMergeMultiVersion;

        public Plugin(IApplicationHost applicationHost, IApplicationPaths applicationPaths, ILogManager logManager,
            IFileSystem fileSystem, ILibraryManager libraryManager, ISessionManager sessionManager,
            IItemRepository itemRepository, INotificationManager notificationManager, ILibraryMonitor libraryMonitor,
            IMediaSourceManager mediaSourceManager, IMediaMountManager mediaMountManager,
            IProviderManager providerManager, IMediaProbeManager mediaProbeManager,
            ILocalizationManager localizationManager, IUserManager userManager, IUserDataManager userDataManager,
            IFfmpegManager ffmpegManager, IMediaEncoder mediaEncoder, IJsonSerializer jsonSerializer,
            IHttpClient httpClient, IServerApplicationHost serverApplicationHost,
            IServerConfigurationManager configurationManager, ITaskManager taskManager,
            IImageExtractionManager imageExtractionManager, IServerApplicationPaths serverApplicationPaths) : base(applicationHost)
        {
            Instance = this;
            Logger = logManager.GetLogger(Name);
            Logger.Info("EmbyAssistant Pro v{0} loading on Emby {1}...", CurrentVersion, applicationHost.ApplicationVersion);
            ApplicationHost = applicationHost;
            ApplicationPaths = applicationPaths;

            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _providerManager = providerManager;
            _fileSystem = fileSystem;
            _taskManager = taskManager;

            var opts = GetOptions();
            _currentMaxConcurrentCount = opts.GeneralOptions.MaxConcurrentCount;
            _currentTier2ConcurrentCount = opts.GeneralOptions.Tier2MaxConcurrentCount;
            _currentPersistMediaInfo = opts.MediaInfoExtractOptions.PersistMediaInfoMode != PersistMediaInfoOption.None.ToString();
            _currentMediaInfoRestoreMode = opts.MediaInfoExtractOptions.PersistMediaInfoMode == PersistMediaInfoOption.Restore.ToString();
            _currentCatchupMode = opts.GeneralOptions.CatchupMode;
            _currentEnableIntroSkip = opts.IntroSkipOptions.EnableIntroSkip;
            _currentUnlockIntroSkip = opts.IntroSkipOptions.UnlockIntroSkip;
            _currentMergeMultiVersion = opts.ExperienceEnhanceOptions.MergeMultiVersion;

            InitializeOptionCache();

            if (opts.AboutOptions.DebugMode || Debugger.IsAttached)
            {
                DebugMode = true;
            }

            LibraryApi = new LibraryApi(libraryManager, providerManager, fileSystem, mediaMountManager, userManager);
            MediaInfoApi = new MediaInfoApi(libraryManager, fileSystem, providerManager, mediaSourceManager, itemRepository, jsonSerializer, libraryMonitor);
            IsoMediaInfoApi = new IsoMediaInfoApi(libraryManager, itemRepository, applicationPaths);
            ImagePostProcessor = new ImagePostProcessor(libraryManager, providerManager, fileSystem);
            ChapterApi = new ChapterApi(libraryManager, itemRepository, fileSystem);
            FingerprintApi = new FingerprintApi(libraryManager, fileSystem, applicationPaths, ffmpegManager, mediaEncoder, mediaMountManager, jsonSerializer, itemRepository, serverApplicationHost);
            IntroDbApi = new IntroDbApi(httpClient, applicationPaths);
            PlaySessionMonitor = new PlaySessionMonitor(libraryManager, userManager, sessionManager);
            PlaybackEnhanceMonitor = new PlaybackEnhanceMonitor(sessionManager, libraryManager, userManager, userDataManager);
            NotificationApi = new NotificationApi(notificationManager, userManager, sessionManager);
            SubtitleApi = new SubtitleApi(libraryManager, fileSystem, mediaProbeManager, localizationManager, itemRepository);
            MetadataApi = new MetadataApi(libraryManager, fileSystem, configurationManager, localizationManager, jsonSerializer, httpClient);
            LocalTmdbApi = new LocalTmdbApi();
            DoubanApi = new DoubanApi(libraryManager, httpClient, providerManager, fileSystem);
            VideoThumbnailApi = new VideoThumbnailApi(libraryManager, fileSystem, imageExtractionManager, itemRepository, mediaMountManager, serverApplicationPaths, libraryMonitor, ffmpegManager);
            ChineseSearchIndex = new ChineseSearchIndex(libraryManager, Logger, applicationPaths?.CachePath);
            ShortcutMenuHelper.Initialize(configurationManager, serverApplicationPaths);

            // Initialize Harmony runtime patch suite
            PatchManager = new PatchManager();

            if (opts.SearchOptions.EnhanceChineseSearch)
            {
                ChineseSearchIndex.InitializeFastAndRefreshInBackground();
            }

            // Background self-test of custom static ffprobe/ffmpeg binaries
            _ = Task.Run(() => IsoMediaInfoApi.RefreshBinaryCapabilitiesAsync());

            if (_currentCatchupMode) QueueManager.Initialize();
            if (_currentEnableIntroSkip) PlaySessionMonitor.Initialize();

            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemUpdated += OnItemUpdated;
            _libraryManager.ItemRemoved += OnItemRemoved;
            _providerManager.RefreshCompleted += OnRefreshCompleted;
            _userManager.UserCreated += (_, __) => LibraryApi.FetchUsers();
            _userManager.UserDeleted += (_, __) => LibraryApi.FetchUsers();
            _userManager.UserConfigurationUpdated += (_, e) => { if (e.Argument.Policy.IsAdministrator) LibraryApi.FetchAdminOrderedViews(); };
            _userDataManager.UserDataSaved += OnUserDataSaved;
            CollectionFolder.LibraryOptionsUpdated += OnLibraryOptionsUpdated;
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            try
            {
                if (e.Item == null) return;

                if (GetPluginOptions().SearchOptions.EnhanceChineseSearch)
                {
                    ChineseSearchIndex?.IndexItem(e.Item);
                }

                // Post-refresh Local TMDB / Fallback CHT-CHS / Genre enhancements
                MetadataEnhanceMod.ApplyPostRefreshMetadataEnhancements(e.Item);

                // Single-item Douban build when user edits Douban ProviderId on an item without cached data
                if (e.UpdateReason == ItemUpdateType.MetadataEdit &&
                    (e.Item is Movie || e.Item is Series || e.Item is Season) &&
                    e.Item.ProviderIds.TryGetValue(DoubanApi.DoubanProviderKey, out var doubanId) &&
                    !string.IsNullOrWhiteSpace(doubanId))
                {
                    e.Item.ProviderIds.TryGetValue(MetadataProviders.Imdb.ToString(), out var imdbId);
                    if (DoubanApi.LoadCachedMetadata(doubanId, imdbId) == null)
                    {
                        var targetItem = e.Item;
                        _ = Task.Run(async () =>
                        {
                            var meta = await DoubanApi.FetchAndCacheDoubanSubjectAsync(doubanId, imdbId, default).ConfigureAwait(false);
                            if (meta != null && GetPluginOptions().MetadataEnhanceOptions.EnableDoubanAssistScraping)
                            {
                                DoubanApi.ApplyDoubanMetadataToItem(targetItem, meta);
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("OnItemUpdated error: {0}", ex.Message);
            }
        }

        private void OnRefreshCompleted(object sender, GenericEventArgs<RefreshProgressInfo> e)
        {
            if (_libraryManager.IsScanRunning) return;
            if (_currentMergeMultiVersion && e.Argument.Item.IsTopParent)
            {
                var library = e.Argument.CollectionFolders.OfType<CollectionFolder>().FirstOrDefault();
                if (library != null && (library.CollectionType == CollectionType.Movies.ToString() || library.CollectionType is null))
                {
                    MergeMultiVersionTask.CurrentScanLibrary.Value = library;
                    var mergeTask = _taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is MergeMultiVersionTask);
                    if (mergeTask != null) _ = _taskManager.Execute(mergeTask, new TaskOptions());
                }
            }
        }

        private void OnLibraryOptionsUpdated(object sender, GenericEventArgs<Tuple<CollectionFolder, LibraryOptions>> e)
        {
            var library = e.Argument.Item1;
            if (!LibraryApi.ExcludedCollectionTypes.Contains(library.CollectionType))
            {
                LibraryApi.UpdateLibraryPathsInScope();
                if (library.CollectionType == CollectionType.TvShows.ToString() || library.CollectionType is null)
                {
                    PlaySessionMonitor.UpdateLibraryPathsInScope();
                    FingerprintApi.UpdateLibraryPathsInScope();
                    if (_currentUnlockIntroSkip) FingerprintApi.UpdateLibraryIntroDetectionFingerprintLength();
                    if (_currentMergeMultiVersion) LibraryApi.EnsureLibraryEnabledAutomaticSeriesGrouping();
                }
            }
        }

        private async void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            try
            {
                var restored = false;
                var opts = GetPluginOptions();

                if (opts.SearchOptions.EnhanceChineseSearch)
                {
                    ChineseSearchIndex?.IndexItem(e.Item);
                }

                if (_currentPersistMediaInfo && (e.Item is Video || (e.Item is Audio && opts.MediaInfoExtractOptions.EnableMusicJsonPersist)))
                {
                    restored = LibraryApi.HasMediaInfo(e.Item);
                    var ds = new DirectoryService(Logger, _fileSystem);
                    if (!restored)
                        restored = await MediaInfoApi.DeserializeMediaInfo(e.Item, ds, "OnItemAdded Restore", true).ConfigureAwait(false);
                    else
                        _ = MediaInfoApi.SerializeMediaInfo(e.Item.InternalId, ds, true, "OnItemAdded Overwrite").ConfigureAwait(false);
                }

                if (_currentCatchupMode && (e.Item is Video || e.Item is Audio))
                {
                    if (_currentUnlockIntroSkip && IsCatchupTaskSelected(CatchupTask.Fingerprint) &&
                        e.Item is Episode && FingerprintApi.IsLibraryInScope(e.Item) && (!restored || FingerprintApi.IsExtractNeeded(e.Item)))
                    {
                        QueueManager.FingerprintItemQueue.Enqueue(e.Item);
                    }
                    else
                    {
                        if (IsCatchupTaskSelected(CatchupTask.MediaInfo) && !restored)
                            QueueManager.MediaInfoExtractItemQueue.Enqueue(e.Item);

                        if (IsCatchupTaskSelected(CatchupTask.IntroSkip) && e.Item is Episode ep && PlaySessionMonitor.IsLibraryInScope(ep))
                        {
                            if (!restored) QueueManager.MediaInfoExtractItemQueue.Enqueue(ep);
                            else if (ChapterApi.SeasonHasIntroCredits(ep)) QueueManager.IntroSkipItemQueue.Enqueue(ep);
                        }
                    }

                    if (IsCatchupTaskSelected(CatchupTask.EpisodeRefresh) && e.Item is Episode epRef &&
                        LibraryApi.IsPremiereDateInScope(epRef, DateTimeOffset.UtcNow.AddDays(-90), false))
                    {
                        QueueManager.EpisodeRefreshItemQueue.Enqueue(epRef);
                    }
                }

                if (e.Item is Movie || e.Item is Series || e.Item is Episode)
                {
                    NotificationApi.FavoritesUpdateSendNotification(e.Item);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("OnItemAdded error: {0}", ex.Message);
            }
        }

        private void OnItemRemoved(object sender, ItemChangeEventArgs e)
        {
            if (e.Item != null)
            {
                ChineseSearchIndex?.RemoveItem(e.Item.InternalId);
            }

            if (!_currentMediaInfoRestoreMode && (e.Item is Video || e.Item is Audio))
            {
                MediaInfoApi.DeleteMediaInfoJson(e.Item, new DirectoryService(Logger, _fileSystem), "ItemRemoved");
            }
        }

        private void OnUserDataSaved(object sender, UserDataSaveEventArgs e)
        {
            if (e.UserData.IsFavorite && _currentCatchupMode)
            {
                if (_currentUnlockIntroSkip && IsCatchupTaskSelected(CatchupTask.Fingerprint) &&
                    FingerprintApi.IsLibraryInScope(e.Item) && (e.Item is Episode || e.Item is Series))
                {
                    QueueManager.FingerprintItemQueue.Enqueue(e.Item);
                }
                else if (IsCatchupTaskSelected(CatchupTask.MediaInfo))
                {
                    QueueManager.MediaInfoExtractItemQueue.Enqueue(e.Item);
                }
            }
        }

        public ImageFormat ThumbImageFormat => ImageFormat.Png;
        public override string Description => "Emby Assistant Pro - 全能增强插件（STRM/ISO/分布式提取、中文搜索、本地TMDB、豆瓣、片头、多版本与体验增强）";
        public override Guid Id => _id;
        public sealed override string Name => "Emby Assistant";
        public string CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0.0";
        public string UserAgent => $"{Name}/{CurrentVersion}";
        public CultureInfo DefaultUICulture => new CultureInfo("zh-CN");
        public bool DebugMode;

        public Stream GetThumbImage()
        {
            var type = GetType();
            return type.Assembly.GetManifestResourceStream(type.Namespace + ".Properties.thumb.png");
        }

        public PluginOptions GetPluginOptions() => GetOptions();

        public void SavePluginOptionsSuppress()
        {
            _suppressOnOptionsSaved = true;
            SaveOptions(GetOptions());
        }

        protected override void OnOptionsSaved(PluginOptions options)
        {
            InitializeOptionCache();

            if (_currentCatchupMode != options.GeneralOptions.CatchupMode)
            {
                _currentCatchupMode = options.GeneralOptions.CatchupMode;
                if (_currentCatchupMode) QueueManager.Initialize();
                else QueueManager.Dispose();
            }

            if (_currentMaxConcurrentCount != options.GeneralOptions.MaxConcurrentCount)
            {
                _currentMaxConcurrentCount = options.GeneralOptions.MaxConcurrentCount;
                QueueManager.UpdateMasterSemaphore(_currentMaxConcurrentCount);
                FingerprintApi.PatchTimeout(_currentMaxConcurrentCount);
            }

            if (_currentTier2ConcurrentCount != options.GeneralOptions.Tier2MaxConcurrentCount)
            {
                _currentTier2ConcurrentCount = options.GeneralOptions.Tier2MaxConcurrentCount;
                QueueManager.UpdateTier2Semaphore(_currentTier2ConcurrentCount);
            }

            _currentPersistMediaInfo = options.MediaInfoExtractOptions.PersistMediaInfoMode != PersistMediaInfoOption.None.ToString();
            _currentMediaInfoRestoreMode = options.MediaInfoExtractOptions.PersistMediaInfoMode == PersistMediaInfoOption.Restore.ToString();

            if (_currentEnableIntroSkip != options.IntroSkipOptions.EnableIntroSkip)
            {
                _currentEnableIntroSkip = options.IntroSkipOptions.EnableIntroSkip;
                if (_currentEnableIntroSkip) PlaySessionMonitor.Initialize();
                else PlaySessionMonitor.Dispose();
            }

            _currentUnlockIntroSkip = options.IntroSkipOptions.UnlockIntroSkip;
            _currentMergeMultiVersion = options.ExperienceEnhanceOptions.MergeMultiVersion;

            LibraryApi.UpdateLibraryPathsInScope();
            PlaySessionMonitor.UpdateLibraryPathsInScope();
            PlaySessionMonitor.UpdateUsersInScope();
            PlaySessionMonitor.UpdateClientInScope();
            FingerprintApi.UpdateLibraryPathsInScope();
            if (_currentUnlockIntroSkip) FingerprintApi.UpdateLibraryIntroDetectionFingerprintLength();

            LocalTmdbApi.InitializeDirectoryStructure(options.MetadataEnhanceOptions.MetadataCacheRootFolder);
            DoubanApi.RebuildCacheDirectoryIndex();
            NetworkProxyMod.RefreshProxyInstance();
            PatchManager.SyncWithOptions();

            if (options.SearchOptions.EnhanceChineseSearch && ChineseSearchIndex != null)
            {
                ChineseSearchIndex.TriggerBackgroundRebuild(force: !ChineseSearchIndex.IsReady);
            }

            _ = Task.Run(() => IsoMediaInfoApi.RefreshBinaryCapabilitiesAsync());

            if (_suppressOnOptionsSaved) _suppressOnOptionsSaved = false;
            base.OnOptionsSaved(options);
        }

        protected override PluginOptions OnBeforeShowUI(PluginOptions options)
        {
            options.RuntimeStatus.Caption = "运行状态";
            options.RuntimeStatus.StatusText = PatchManager?.GetSummaryText() ?? "Ready";
            options.RuntimeStatus.Status = ItemStatus.Succeeded;

            if (options.ShowConflictPluginLoadedStatus)
            {
                options.ConflictPluginLoadedStatus.Caption = "检测到冲突插件 (StrmAssistant / StrmExtract)，建议卸载以避免 Harmony 补丁冲突。";
                options.ConflictPluginLoadedStatus.Status = ItemStatus.Warning;
            }

            var libraries = _libraryManager.GetVirtualFolders();
            var list = new List<EditorSelectOption> { new EditorSelectOption { Value = "-1", Name = Resources.Favorites, IsEnabled = true } };
            var listShow = new List<EditorSelectOption>();
            var listMarkerEnabled = new List<EditorSelectOption> { new EditorSelectOption { Value = "-1", Name = Resources.Favorites, IsEnabled = true } };

            foreach (var lib in libraries)
            {
                if (LibraryApi.ExcludedCollectionTypes.Contains(lib.CollectionType)) continue;
                var opt = new EditorSelectOption { Value = lib.ItemId, Name = lib.Name, IsEnabled = true };
                list.Add(opt);
                if (lib.CollectionType == "tvshows" || lib.CollectionType is null)
                {
                    listShow.Add(opt);
                    if (lib.LibraryOptions.EnableMarkerDetection) listMarkerEnabled.Add(opt);
                }
            }

            options.MediaInfoExtractOptions.LibraryList = list;
            options.IntroSkipOptions.LibraryList = listShow;
            options.IntroSkipOptions.MarkerEnabledLibraryList = listMarkerEnabled;

            options.GeneralOptions.CatchupTaskList = BuildEnumOptions<CatchupTask>();
            options.GeneralOptions.ExclusiveControlList = BuildEnumOptions<ExclusiveControl>();
            options.MetadataEnhanceOptions.EpisodeRefreshOptionList = BuildEnumOptions<EpisodeRefreshOption>();
            options.MetadataEnhanceOptions.DoubanScrapeScopeList = BuildEnumOptions<DoubanScrapeField>();
            options.IntroSkipOptions.IntroSkipPreferenceList = BuildEnumOptions<IntroSkipPreference>();
            options.SearchOptions.SearchScopeList = BuildEnumOptions<SearchItemType>();

            options.MediaInfoExtractOptions.PersistMediaInfoOptionList = new List<EditorRadioOption>
            {
                new EditorRadioOption { Value = PersistMediaInfoOption.Default, PrimaryText = "持久化媒体信息（自动生成与恢复 JSON）" },
                new EditorRadioOption { Value = PersistMediaInfoOption.Restore, PrimaryText = "仅恢复模式（只从 JSON/BIF 恢复，不执行探测）" },
                new EditorRadioOption { Value = PersistMediaInfoOption.None, PrimaryText = "关闭" }
            };

            options.IntroSkipOptions.UserList = LibraryApi.AllUsers.Select(u => new EditorSelectOption
            {
                Value = u.Key.InternalId.ToString(),
                Name = (u.Value ? "👑 " : "👤 ") + u.Key.Name,
                IsEnabled = true
            }).ToList();

            options.AboutOptions.VersionInfoList.Clear();
            options.AboutOptions.VersionInfoList.Add(new GenericListItem
            {
                PrimaryText = $"Emby Assistant Pro v{CurrentVersion}",
                SecondaryText = PatchManager?.GetSummaryText(),
                Icon = IconNames.info,
                IconMode = ItemListIconMode.SmallRegular
            });

            return base.OnBeforeShowUI(options);
        }

        private static List<EditorSelectOption> BuildEnumOptions<TEnum>() where TEnum : Enum =>
            Enum.GetValues(typeof(TEnum)).Cast<Enum>().Select(e => new EditorSelectOption
            {
                Value = e.ToString(),
                Name = EnumExtensions.GetDescription(e),
                IsEnabled = true
            }).ToList();

        protected override void OnCreatePageInfo(PluginPageInfo pageInfo)
        {
            pageInfo.Name = Name;
            pageInfo.DisplayName = Resources.PluginTitle;
            pageInfo.EnableInMainMenu = true;
            pageInfo.MenuIcon = "video_settings";
            base.OnCreatePageInfo(pageInfo);
        }
    }
}
