using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Model.Attributes;
using System.Collections.Generic;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public enum RefreshPersonOption
    {
        Default,
        FullRefresh,
        NoAdult
    }

    public enum LocalTmdbCacheMode
    {
        [Description("关闭")]
        Off,
        [Description("仅使用覆盖缓存 (Override Only)")]
        OverrideOnly,
        [Description("在线刮削并缓存 (Online & Cache)")]
        OnlineAndCache,
        [Description("优先使用缓存 (Cache First)")]
        CacheFirst
    }

    public class MetadataEnhanceOptions : EditableOptionsBase
    {
        public override string EditorTitle => "元数据与刮削增强 (Metadata & Scrapers)";

        [DisplayName("新建媒体库默认首选 TMDB 刮削器")]
        [Description("创建新媒体库时默认将 TheMovieDb 设为元数据与图像第一优先级，而非 TheTVDB")]
        public bool DefaultTmdbOnNewLibrary { get; set; } = true;

        [DisplayName("启用自定义刮削备选语言")]
        [Description("自动按优先级回退 TMDB / TVDB 语言，补齐缺失的中文标题、简介、剧集中文别名及未翻译流派")]
        public bool EnableFallbackLanguages { get; set; } = true;

        [DisplayName("TMDB 备选语言顺序")]
        [Description("逗号分隔，从左至右回退，例如 zh-CN,zh-SG,zh-HK,zh-TW,ja-JP")]
        [VisibleCondition(nameof(EnableFallbackLanguages), SimpleCondition.IsTrue)]
        public string MovieDbFallbackLanguages { get; set; } = "zh-CN,zh-SG,zh-HK,zh-TW,ja-JP";

        [DisplayName("TVDB 备选语言顺序")]
        [Description("逗号分隔，从左至右回退，例如 zho,zhtw,yue,jpn")]
        [VisibleCondition(nameof(EnableFallbackLanguages), SimpleCondition.IsTrue)]
        public string TvdbFallbackLanguages { get; set; } = "zho,zhtw,yue,jpn";

        [DisplayName("优先繁体中文并执行简转繁")]
        [Description("启用后优先选取 zh-TW / zh-HK 元数据，并将获取到的简体中文转换为繁体中文；关闭则默认优先简体中文并繁转简")]
        [VisibleCondition(nameof(EnableFallbackLanguages), SimpleCondition.IsTrue)]
        public bool PreferTraditionalChinese { get; set; } = false;

        [DisplayName("屏蔽非备选语言的英文简介")]
        [Description("当所有备选语言均无简介时，不回退填充英文简介")]
        [VisibleCondition(nameof(EnableFallbackLanguages), SimpleCondition.IsTrue)]
        public bool BlockNonFallbackOverview { get; set; } = false;

        [DisplayName("清除标语/宣传语 (Tagline)")]
        public bool ClearTagline { get; set; } = true;

        [DisplayName("区分简体与繁体中文海报及徽标")]
        [Description("刮削海报(Poster)与徽标(ClearLogo)时严格区分 zh-CN/zh-SG 简中与 zh-TW/zh-HK 繁中，避免简繁混选")]
        public bool DistinguishSimplifiedTraditionalImages { get; set; } = true;

        [DisplayName("启用拼音首字母排序 (SortName)")]
        [Description("自动将中文标题转换为拼音首字母作为排序标题（不误处理日语，不覆盖已锁定字段）")]
        public bool EnableChineseSortName { get; set; } = false;

        [DisplayName("使用替代 TMDB 配置")]
        [Description("支持自定义 TMDB API 反代地址、图片 CDN 地址与自定义 API Key，并自动启用 HTTP GZip 压缩")]
        public bool EnableAltMovieDb { get; set; } = false;

        [DisplayName("替代 TMDB API 地址")]
        [VisibleCondition(nameof(EnableAltMovieDb), SimpleCondition.IsTrue)]
        public string AltMovieDbApiUrl { get; set; } = "https://api.tmdb.org";

        [DisplayName("替代 TMDB 图像地址")]
        [VisibleCondition(nameof(EnableAltMovieDb), SimpleCondition.IsTrue)]
        public string AltMovieDbImageUrl { get; set; } = "https://image.tmdb.org";

        [DisplayName("替代 TMDB API Key（可选）")]
        [VisibleCondition(nameof(EnableAltMovieDb), SimpleCondition.IsTrue)]
        public string AltMovieDbApiKey { get; set; } = string.Empty;

        [DisplayName("启用 HTTP GZip 自动解压")]
        [VisibleCondition(nameof(EnableAltMovieDb), SimpleCondition.IsTrue)]
        public bool EnableAutomaticDecompression { get; set; } = true;

        [DisplayName("本地 TMDB 元数据刮削源模式")]
        [Description("支持 cache/override/patches/images/tags.json/external_ids.json/episodegroup.json/episodeorder.json 及统一内容分级映射")]
        public LocalTmdbCacheMode LocalTmdbMode { get; set; } = LocalTmdbCacheMode.Off;

        [DisplayName("本地元数据缓存根目录")]
        [Description("同时用于本地 TMDB (cache/override) 与豆瓣元数据缓存 (cache/douban)")]
        [EditFolderPicker]
        public string MetadataCacheRootFolder { get; set; } = string.Empty;

        [DisplayName("本地 TMDB 可选图像类型（免联网补刮）")]
        [Description("例如 Logo,Backdrop：只要覆盖缓存已提供主海报，不再因缺少这些图像请求在线 TMDB 图像 API")]
        public string MetadataCacheOptionalImageTypes { get; set; } = string.Empty;

        [DisplayName("启用本地剧集组与扩展季信息")]
        [Description("支持 episodegroup.json 季集映射及扩展的 overview/air_date 字段")]
        public bool EnableLocalEpisodeGroup { get; set; } = true;

        [DisplayName("启用豆瓣辅助刮削")]
        [Description("基于预构建的豆瓣 JSON 缓存与季表，为电影/剧集/季自动补充豆瓣评分、烂番茄影评人评分、中文标题/简介、中文化演职员及豆瓣海报")]
        public bool EnableDoubanAssistScraping { get; set; } = false;

        public enum DoubanScrapeField
        {
            [Description("中文标题与简介（仅填充非中文）")]
            NameOverview,
            [Description("豆瓣评分与烂番茄评分")]
            Rating,
            [Description("演职人员与角色中文化")]
            CastCharacter,
            [Description("海报回退")]
            Poster
        }

        [Browsable(false)]
        public List<EditorSelectOption> DoubanScrapeScopeList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("豆瓣辅助刮削范围")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(DoubanScrapeScopeList))]
        [VisibleCondition(nameof(EnableDoubanAssistScraping), SimpleCondition.IsTrue)]
        public string DoubanAssistScrapeScope { get; set; } = "NameOverview,Rating,CastCharacter,Poster";

        [DisplayName("豆瓣评分刷新回溯天数")]
        [Description("首播日期在此天数内的影视剧将在任务中定期刷新豆瓣和烂番茄评分（默认 365 天）")]
        [Required, MinValue(1), MaxValue(3650)]
        [VisibleCondition(nameof(EnableDoubanAssistScraping), SimpleCondition.IsTrue)]
        public int DoubanRatingUpdateLookbackDays { get; set; } = 365;

        [DisplayName("豆瓣请求最小间隔（毫秒）")]
        [Description("单线程防流控延迟（默认 3500ms）")]
        [Required, MinValue(500), MaxValue(30000)]
        [VisibleCondition(nameof(EnableDoubanAssistScraping), SimpleCondition.IsTrue)]
        public int DoubanRequestDelayMs { get; set; } = 3500;

        public enum EpisodeRefreshOption
        {
            [Description("缺失简介")]
            NoOverview,
            [Description("缺失封面")]
            NoImage,
            [Description("非中文简介")]
            NonChineseOverview,
            [Description("默认集标题（第X集）")]
            DefaultEpisodeName,
            [Description("替换视频截图封面")]
            ReplaceCapturedImage
        }

        [Browsable(false)]
        public List<EditorSelectOption> EpisodeRefreshOptionList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("剧集元数据刷新范围")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(EpisodeRefreshOptionList))]
        public string EpisodeRefreshScope { get; set; } =
            string.Join(",", EpisodeRefreshOption.NoOverview.ToString(), EpisodeRefreshOption.NoImage.ToString());

        [DisplayName("剧集元数据刷新回溯天数")]
        [Required, MinValue(1)]
        public int EpisodeRefreshLookbackDays { get; set; } = 365;

        [Browsable(false)]
        public string RefreshPersonMode { get; set; } = RefreshPersonOption.Default.ToString();
    }
}
