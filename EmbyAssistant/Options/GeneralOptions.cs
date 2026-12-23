using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Model.Attributes;
using System.Collections.Generic;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public class GeneralOptions : EditableOptionsBase
    {
        public override string EditorTitle => "常规设置 (General)";

        [DisplayName("追更模式 (Catch-up Mode)")]
        [Description("新入库或收藏媒体时，通过后台多级队列自动提取媒体信息、片头声纹、同步片头及刷新剧集元数据")]
        [Required]
        public bool CatchupMode { get; set; } = false;

        public enum CatchupTask
        {
            [Description("提取媒体信息")]
            MediaInfo,
            [Description("提取片头声纹")]
            Fingerprint,
            [Description("同步行为片头片尾")]
            IntroSkip,
            [Description("刷新剧集元数据")]
            EpisodeRefresh
        }

        [Browsable(false)]
        public IEnumerable<EditorSelectOption> CatchupTaskList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("追更任务范围")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(CatchupTaskList))]
        [VisibleCondition(nameof(CatchupMode), SimpleCondition.IsTrue)]
        public string CatchupTaskScope { get; set; } = CatchupTask.MediaInfo.ToString();

        [DisplayName("主任务最大并发数")]
        [Description("用于媒体信息、片头声纹、视频截图和缩略图提取（1-20，默认 2）")]
        [Required, MinValue(1), MaxValue(20)]
        public int MaxConcurrentCount { get; set; } = 2;

        [DisplayName("单线程冷却时间（秒）")]
        [Description("仅在主并发数为 1 时生效，防止网盘 QPS 触发流控（0-60，默认 0）")]
        [VisibleCondition(nameof(MaxConcurrentCount), ValueCondition.IsEqual, 1)]
        [Required, MinValue(0), MaxValue(60)]
        public int CooldownDurationSeconds { get; set; } = 0;

        [DisplayName("次任务最大并发数")]
        [Description("用于外挂字幕/音轨扫描、元数据刷新、持久化 JSON、声纹季比对等本地/轻量任务（1-20，默认 2）")]
        [Required, MinValue(1), MaxValue(20)]
        public int Tier2MaxConcurrentCount { get; set; } = 2;

        [DisplayName("独占媒体信息提取模式")]
        [Description("入库和刷新元数据时自动拦截原生 ffprobe/ffmpeg，交由插件计划任务或追更模式多线程提取（播放自动放行）")]
        [Required]
        public bool ExclusiveExtract { get; set; } = false;

        public enum ExclusiveControl
        {
            [Description("忽略文件变更检测")]
            IgnoreFileChange,
            [Description("文件变更后自动提取")]
            ExtractOnFileChange,
            [Description("尽可能全阻止")]
            CatchAllBlock,
            [Description("尽可能全放行")]
            CatchAllAllow,
            [Description("忽略外挂字幕变更")]
            IgnoreExtSubChange,
            [Description("无持久化整合")]
            NoPersistIntegration,
            [Description("无片头标记保护")]
            NoIntroProtect,
            [Description("无 NFO 保存优化")]
            NoNfoOptimization,
            [Description("播放停止后提取其他版本")]
            ExtractAltVersionsOnStop,
            [Description("阻止远程刮削器（重建恢复用）")]
            BlockRemoteProviders,
            [Description("无条件阻止（含播放时探测）")]
            UnconditionalBlock
        }

        [Browsable(false)]
        public IEnumerable<EditorSelectOption> ExclusiveControlList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("独占模式可选控制")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(ExclusiveControlList))]
        [VisibleCondition(nameof(ExclusiveExtract), SimpleCondition.IsTrue)]
        public string ExclusiveControlScope { get; set; } = string.Empty;
    }
}
