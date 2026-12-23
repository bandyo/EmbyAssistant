using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.MediaInfo;
using System.Collections.Generic;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public class MediaInfoExtractOptions : EditableOptionsBase
    {
        public override string EditorTitle => "媒体信息与图像提取 (MediaInfo & Capture)";

        [DisplayName("包含附加内容 (Extras)")]
        [Description("提取媒体信息和缩略图时同时处理花絮、预告片等附加视频")]
        [Required]
        public bool IncludeExtra { get; set; } = false;

        [DisplayName("视频截图增强 (Image Capture)")]
        [Description("解锁 STRM 视频截图与 STRM 音乐内嵌封面提取，跳过视频内嵌广告封面")]
        [Required]
        public bool EnableImageCapture { get; set; } = false;

        [DisplayName("视频截图位置（%）")]
        [Description("按视频总时长的百分比截取封面（10-90，默认 10）")]
        [Required, MinValue(10), MaxValue(90)]
        [VisibleCondition(nameof(EnableImageCapture), SimpleCondition.IsTrue)]
        public int ImageCapturePosition { get; set; } = 10;

        public enum ImagePostProcessOption
        {
            [Description("关闭后处理")]
            None,
            [Description("自动最佳比例（横屏 16:9 / 竖屏 2:3）")]
            OptimalAspect,
            [Description("强制海报竖图 2:3（横屏自动裁剪）")]
            ForcePortrait,
            [Description("最佳比例 + 自动生成 16:9 背景图 (Fanart)")]
            OptimalAspectWithFanart
        }

        [DisplayName("视频截图与缩略图后处理")]
        [Description("自动调整截图与章节图/BIF 图像比例为 16:9 或 2:3，可选为电影/家庭视频自动生成 16:9 Fanart")]
        public ImagePostProcessOption ImagePostProcessMode { get; set; } = ImagePostProcessOption.OptimalAspect;

        [DisplayName("支持提取 ISO / BDMV 媒体信息")]
        [Description("通过自定义静态 ffprobe 与 MPLS 解析，支持本地/HTTP/SMB 蓝光及 DVD ISO、双层杜比视界 P7、音轨/字幕语言与章节")]
        [Required]
        public bool EnableIsoExtract { get; set; } = true;

        [DisplayName("自定义 ffprobe 路径")]
        [Description("留空则自动检测 Emby config/bin/ffprobe；支持静态版 ffprobe (libbluray/libsmbclient) 与 rffmpeg 分布式节点")]
        [EditFilePicker]
        public string CustomFfprobePath { get; set; } = string.Empty;

        [DisplayName("自定义 ffmpeg 路径")]
        [Description("留空则自动检测 Emby config/bin/ffmpeg；支持 Vulkan+libplacebo 解决 DV P5 截图发绿、ISO 截图/章节图及 rffmpeg 分布式声纹")]
        [EditFilePicker]
        public string CustomFfmpegPath { get; set; } = string.Empty;

        [DisplayName("启用分布式媒体信息同步接口 (POST /Items/SyncMediaInfo)")]
        [Description("允许外部中央调度服务通过 REST API 查询、推送恢复或触发提取媒体信息")]
        [Required]
        public bool EnableDistributedExtract { get; set; } = true;

        public enum PersistMediaInfoOption
        {
            None,
            Default,
            Restore
        }

        [Browsable(false)]
        public List<EditorRadioOption> PersistMediaInfoOptionList { get; set; } = new List<EditorRadioOption>();

        [DisplayName("媒体信息持久化模式")]
        [SelectItemsSource(nameof(PersistMediaInfoOptionList))]
        [SelectShowRadioGroup]
        public string PersistMediaInfoMode { get; set; } = PersistMediaInfoOption.None.ToString();

        [DisplayName("支持音乐持久化 JSON（含专辑/艺术家/内嵌封面）")]
        [Description("持久化与恢复音频文件的媒体流、专辑、艺术家、流派、年份及 Base64 内嵌封面")]
        [VisibleCondition(nameof(PersistMediaInfoMode), ValueCondition.IsNotEqual, PersistMediaInfoOption.None)]
        public bool EnableMusicJsonPersist { get; set; } = true;

        [DisplayName("媒体信息 JSON 根目录（可选）")]
        [Description("留空则保存在媒体文件同目录；指定后按平行目录结构统一存储 *-mediainfo.json")]
        [EditFolderPicker]
        [VisibleCondition(nameof(PersistMediaInfoMode), ValueCondition.IsNotEqual, PersistMediaInfoOption.None)]
        public string MediaInfoJsonRootFolder { get; set; } = string.Empty;

        [Browsable(false)]
        public IEnumerable<EditorSelectOption> LibraryList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("提取媒体库范围")]
        [Description("留空包含所有受支持的媒体库；可单独勾选“最爱”")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(LibraryList))]
        public string LibraryScope { get; set; } = string.Empty;

        [DisplayName("媒体信息提取黑名单关键字")]
        [Description("逗号或分号分隔的路径/文件名关键字（配合元数据标签 mediainfo-exclude 共同生效）")]
        public string MediaInfoExcludeKeywords { get; set; } = string.Empty;

        [DisplayName("视频缩略图/BIF 黑名单关键字")]
        [Description("逗号或分号分隔的路径/文件名关键字（配合元数据标签 videothumbnail-exclude 共同生效）")]
        public string VideoThumbnailExcludeKeywords { get; set; } = string.Empty;

        [DisplayName("媒体信息排除容器类型")]
        [Description("逗号分隔容器名，例如 MpegTs,Ts,M2Ts 或 Iso")]
        public string MediaInfoExcludeMediaContainers { get; set; } = string.Empty;

        [DisplayName("视频截图排除容器类型")]
        public string ImageCaptureExcludeMediaContainers { get; set; } =
            string.Join(",", new[] { MediaContainers.MpegTs, MediaContainers.Ts, MediaContainers.M2Ts });

        [DisplayName("章节图/BIF 排除容器类型")]
        public string VideoThumbnailExcludeMediaContainers { get; set; } =
            string.Join(",", new[] { MediaContainers.MpegTs, MediaContainers.Ts, MediaContainers.M2Ts });

        [DisplayName("单任务 ffprobe 超时（毫秒）")]
        [Description("默认 60000ms，ISO 自动不低于 600000ms")]
        [Required, MinValue(10000), MaxValue(1800000)]
        public int MediaInfoExtractionTimeoutMs { get; set; } = 60000;

        [DisplayName("视频截图与 BIF 超时倍率")]
        [Description("默认 2.0（范围 1.0 - 10.0）")]
        [Required, MinValue(1), MaxValue(10)]
        public double ImageExtractionTimeoutMultiplier { get; set; } = 2.0;

        [DisplayName("自动清理内嵌广告元数据")]
        [Description("提取电影/剧集媒体信息时自动清理视频内嵌标题与注释广告")]
        public bool ClearEmbeddedMetadata { get; set; } = true;
    }
}
