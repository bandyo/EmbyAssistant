using Emby.Web.GenericEdit;
using MediaBrowser.Model.Attributes;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public class ExperienceEnhanceOptions : EditableOptionsBase
    {
        public override string EditorTitle => "多版本、字幕、通知与体验增强 (Experience Enhance)";

        // --- Multi-Version ---
        [DisplayName("自动合并多版本")]
        [Description("扫库完成后自动按 TMDB/IMDB/TVDB 合并电影与剧集为多版本")]
        [Required]
        public bool MergeMultiVersion { get; set; } = false;

        public enum MergeMoviesScopeOption
        {
            [Description("同目录内合并")]
            SameDirectory,
            [Description("各媒体库内合并")]
            LibraryScope,
            [Description("跨媒体库全局合并")]
            GlobalScope
        }

        [DisplayName("电影合并范围偏好")]
        [VisibleCondition(nameof(MergeMultiVersion), SimpleCondition.IsTrue)]
        public MergeMoviesScopeOption MergeMoviesPreference { get; set; } = MergeMoviesScopeOption.LibraryScope;

        public enum MergeSeriesScopeOption
        {
            [Description("各媒体库内合并")]
            LibraryScope,
            [Description("跨媒体库全局合并")]
            GlobalScope
        }

        [DisplayName("剧集合并范围偏好")]
        [VisibleCondition(nameof(MergeMultiVersion), SimpleCondition.IsTrue)]
        public MergeSeriesScopeOption MergeSeriesPreference { get; set; } = MergeSeriesScopeOption.LibraryScope;

        [DisplayName("同目录电影多版本合并上限")]
        [Description("解除 Emby 原生同目录最多合并 8/12 个版本的限制（默认 32，范围 8-100）")]
        [Required, MinValue(8), MaxValue(100)]
        public int SameDirectoryMovieMergeLimit { get; set; } = 32;

        [DisplayName("不同媒体库的多版本分开记录播放进度和收藏")]
        [Description("使分布在不同媒体库的相同影视剧拥有独立的播放进度、已看状态与收藏记录（变更后需刷新缺失元数据生效）")]
        public bool SeparateProgressPerLibrary { get; set; } = false;

        public enum MultiVersionDisplayMode
        {
            [Description("保持 Emby 原生显示")]
            None,
            [Description("基于媒体信息美化显示（分辨率/编码/HDR/音轨/码率）")]
            MediaInfo,
            [Description("强制显示完整文件名")]
            FullFileName
        }

        [DisplayName("多版本显示美化方式")]
        public MultiVersionDisplayMode BeautifyMultiVersionMode { get; set; } = MultiVersionDisplayMode.MediaInfo;

        [DisplayName("按画质（分辨率与码率）排序多版本")]
        [Description("高分辨率、杜比视界/HDR 及高码率版本排在前面")]
        public bool SortMultiVersionByQuality { get; set; } = true;

        // --- Subtitles & External Audio ---
        [DisplayName("为 STRM 优化 OpenSubtitles 搜索与下载")]
        [Description("避免对 .strm 文本文件计算哈希失败，改用真实媒体元数据/大小/外部 ID 搜索并下载字幕")]
        public bool OptimizeOpenSubtitlesForStrm { get; set; } = true;

        [DisplayName("外挂字幕扫描同时支持外挂音轨（需 Emby 4.9）")]
        [Description("独立扫描外挂字幕时同步识别并更新外挂音轨 (.mka/.ac3/.dts/.flac 等)")]
        public bool EnableExternalAudioScan { get; set; } = true;

        // --- UI & Playback Experience ---
        [DisplayName("电视节目显示总集数而非未观看数")]
        [Description("在节目与季卡片角标显示总集数")]
        public bool ShowTotalEpisodeCount { get; set; } = false;

        [DisplayName("播放完成后自动将之前有进度的集标记为已播放")]
        [Description("当前集完整播放结束后，自动把同季/同剧之前存在未看完播放进度的集标记为已观看")]
        public bool AutoMarkPreviousEpisodesPlayed { get; set; } = false;

        [DisplayName("按偏好优化项目显示顺序（自然排序 & 合集入库时间）")]
        [Description("优化中文数字自然排序（如“白蛇：缘起”排在“白蛇2”之前）与合集按加入日期排序")]
        public bool EnableCustomDisplayOrder { get; set; } = false;

        [DisplayName("倒序显示季和集")]
        [Description("在剧集详情页倒序排列季列表与集列表（最新季/集优先）")]
        public bool ReverseSeasonEpisodeOrder { get; set; } = false;

        [DisplayName("电视节目页面显示合集时同时包含季所属合集")]
        [Description("当某一部剧的某个季加入合集时，在节目主页也关联显示该合集")]
        public bool IncludeSeasonCollectionsOnSeries { get; set; } = true;

        public enum SeasonEpisodeStyleOption
        {
            [Description("不强制（遵循用户默认）")]
            None,
            [Description("列表视图 (List)")]
            List,
            [Description("海报网格视图 (Poster)")]
            Poster,
            [Description("横图缩略图视图 (Thumb)")]
            Thumb,
            [Description("条幅视图 (Banner)")]
            Banner
        }

        [DisplayName("强制季集显示样式")]
        [Description("统一所有用户/客户端的季集展示样式")]
        public SeasonEpisodeStyleOption ForceSeasonEpisodeDisplayStyle { get; set; } = SeasonEpisodeStyleOption.None;

        [DisplayName("在主屏幕上显示媒体库项目数量标记")]
        [Description("在首页媒体库卡片上展示电影/电视节目/专辑总数")]
        public bool ShowLibraryItemCountBadges { get; set; } = false;

        [DisplayName("按从新到旧显示服务器日志")]
        [Description("控制台日志列表按修改时间倒序排列，最新日志置顶")]
        public bool SortServerLogsNewestFirst { get; set; } = true;

        [DisplayName("自动补全缺失元数据的剧集标题")]
        [Description("为未刮削到标题的集自动格式化为“第 X 集”，并修复含年份剧集正则误识别")]
        public bool EnableAutoEpisodeTitle { get; set; } = true;

        // --- Notifications ---
        [DisplayName("启用合集项目变更通知")]
        [Description("合集添加或移除项目时触发 collection.items.added / collection.items.removed 通知")]
        public bool EnableCollectionChangeNotification { get; set; } = true;

        [DisplayName("启用媒体元数据更新通知")]
        [Description("手动或通过 REST API 修改跟踪字段并发生变更时触发 metadata.update 通知")]
        public bool EnableMetadataUpdateNotification { get; set; } = true;

        [DisplayName("元数据更新跟踪字段")]
        [Description("支持：Name,Overview,OriginalTitle,Tagline,OfficialRating,CustomRating,CriticRating,CommunityRating,IndexNumber,ParentIndexNumber,PremiereDate,ProductionYear,EndDate,RunTimeTicks,Tags,Genres,Studios,ProductionLocations,ProviderIds,SeriesOrder")]
        [VisibleCondition(nameof(EnableMetadataUpdateNotification), SimpleCondition.IsTrue)]
        public string MetadataUpdateTrackedFields { get; set; } = "Name,Overview,OriginalTitle,Tags,Genres";

        [DisplayName("启用媒体图像更新通知")]
        [Description("手动或通过 REST API 更新电影/合集/节目/季/集任意图像时触发 image.update 通知")]
        public bool EnableImageUpdateNotification { get; set; } = true;

        [DisplayName("启用媒体深度删除通知")]
        [Description("用户主动删除 STRM/软链接媒体时发送含真实挂载路径的 deep.delete 通知")]
        public bool EnableDeepDeleteNotification { get; set; } = true;

        [DisplayName("按剧集分组通知中附加季集汇总")]
        [Description("在入库/删除通知首行添加 S01E01-E05 等季集摘要")]
        public bool EnableSeasonEpisodeNotification { get; set; } = true;
    }
}
