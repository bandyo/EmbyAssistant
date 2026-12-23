using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Model.Attributes;
using System.Collections.Generic;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public class IntroSkipOptions : EditableOptionsBase
    {
        public override string EditorTitle => "片头片尾探测与刮削 (Intro & Credits)";

        [DisplayName("解锁原生片头声纹探测（支持 STRM）")]
        [Description("解锁 Emby 原生音频声纹片头检测对 .strm 的支持，并启用多线程声纹提取与并行比对")]
        [Required]
        public bool UnlockIntroSkip { get; set; } = false;

        [DisplayName("默认片头声纹探测时长（分钟）")]
        [Description("范围 2-20 分钟，默认 10 分钟")]
        [MinValue(2), MaxValue(20)]
        [Required]
        [VisibleCondition(nameof(UnlockIntroSkip), SimpleCondition.IsTrue)]
        public int IntroDetectionFingerprintMinutes { get; set; } = 10;

        [DisplayName("各媒体库自定义声纹探测时长")]
        [Description("按媒体库名称或 ID 单独指定探测分钟数（2-20），格式：国产剧=5;日漫=4;美剧=10（分号或换行分隔）")]
        [VisibleCondition(nameof(UnlockIntroSkip), SimpleCondition.IsTrue)]
        public string PerLibraryFingerprintMinutes { get; set; } = string.Empty;

        [DisplayName("启用声纹并行计算加速")]
        [Description("最大化利用多核 CPU 并行执行季内声纹序列比对与帧特征匹配")]
        [VisibleCondition(nameof(UnlockIntroSkip), SimpleCondition.IsTrue)]
        public bool EnableParallelFingerprint { get; set; } = true;

        [DisplayName("声纹提取黑名单关键字")]
        [Description("逗号或分号分隔的路径/文件名关键字（配合元数据标签 fingerprint-exclude 共同生效）")]
        [VisibleCondition(nameof(UnlockIntroSkip), SimpleCondition.IsTrue)]
        public string FingerprintExcludeKeywords { get; set; } = string.Empty;

        [Browsable(false)]
        public IEnumerable<EditorSelectOption> MarkerEnabledLibraryList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("原生声纹媒体库范围")]
        [Description("留空包含所有已启用片头标记的剧集库；可单选“最爱”")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(MarkerEnabledLibraryList))]
        [VisibleCondition(nameof(UnlockIntroSkip), SimpleCondition.IsTrue)]
        public string MarkerEnabledLibraryScope { get; set; } = string.Empty;

        [DisplayName("启用片头片尾聚合刮削器 (Unified IntroDb)")]
        [Description("从 theintrodb.org / introdb.app / skipdb.tv 刮削片头片尾标记（带 #DB 后缀，6小时缓存）")]
        public bool EnableUnifiedIntroDb { get; set; } = true;

        [DisplayName("入库时自动刮削片头片尾 (Unified IntroDb)")]
        [Description("默认仅在手动刷新元数据时触发，勾选后新入库时也会自动请求聚合刮削源")]
        [VisibleCondition(nameof(EnableUnifiedIntroDb), SimpleCondition.IsTrue)]
        public bool UnifiedIntroDbAutoScrape { get; set; } = false;

        [DisplayName("Unified IntroDb 刮削源优先级")]
        [Description("按逗号顺序尝试直到命中，支持 Tidb,IntroDb,SkipDb")]
        [VisibleCondition(nameof(EnableUnifiedIntroDb), SimpleCondition.IsTrue)]
        public string UnifiedIntroDbPriority { get; set; } = "Tidb,IntroDb,SkipDb";

        [DisplayName("TheIntroDB (Tidb) API Key（可选）")]
        [VisibleCondition(nameof(EnableUnifiedIntroDb), SimpleCondition.IsTrue)]
        public string TidbApiKey { get; set; } = string.Empty;

        [DisplayName("IntroDb.app API Key（可选）")]
        [VisibleCondition(nameof(EnableUnifiedIntroDb), SimpleCondition.IsTrue)]
        public string IntroDbApiKey { get; set; } = string.Empty;

        [DisplayName("启用播放行为片头片尾探测")]
        [Description("根据用户快进跳过片头、暂停/恢复重置及片尾停止等播放行为自动记录并同步整季片头片尾（#SA）")]
        public bool EnableIntroSkip { get; set; } = false;

        [DisplayName("最大片头时长（秒）")]
        [MinValue(10), MaxValue(600)]
        [Required]
        [VisibleCondition(nameof(EnableIntroSkip), SimpleCondition.IsTrue)]
        public int MaxIntroDurationSeconds { get; set; } = 150;

        [DisplayName("最大片尾时长（秒）")]
        [MinValue(10), MaxValue(600)]
        [Required]
        [VisibleCondition(nameof(EnableIntroSkip), SimpleCondition.IsTrue)]
        public int MaxCreditsDurationSeconds { get; set; } = 360;

        [DisplayName("最小前情提要时长（秒）")]
        [MinValue(30), MaxValue(120)]
        [Required]
        [VisibleCondition(nameof(EnableIntroSkip), SimpleCondition.IsTrue)]
        public int MinOpeningPlotDurationSeconds { get; set; } = 60;

        [Browsable(false)]
        public IEnumerable<EditorSelectOption> LibraryList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("行为探测媒体库范围")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(LibraryList))]
        [VisibleCondition(nameof(EnableIntroSkip), SimpleCondition.IsTrue)]
        public string LibraryScope { get; set; } = string.Empty;

        [Browsable(false)]
        public IEnumerable<EditorSelectOption> UserList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("行为探测用户范围")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(UserList))]
        [VisibleCondition(nameof(EnableIntroSkip), SimpleCondition.IsTrue)]
        public string UserScope { get; set; } = string.Empty;

        [DisplayName("行为探测客户端白名单")]
        [Required]
        [VisibleCondition(nameof(EnableIntroSkip), SimpleCondition.IsTrue)]
        public string ClientScope { get; set; } = "Emby,Infuse,SenPlayer";

        public enum IntroSkipPreference
        {
            [Description("允许重置并覆盖已有片头标记")]
            ResetAndOverwrite,
            [Description("仅暂停重置，不自动快进探测")]
            NoDetectionButReset
        }

        [Browsable(false)]
        public List<EditorSelectOption> IntroSkipPreferenceList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("行为探测偏好")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(IntroSkipPreferenceList))]
        [VisibleCondition(nameof(EnableIntroSkip), SimpleCondition.IsTrue)]
        public string IntroSkipPreferences { get; set; } = string.Empty;
    }
}
