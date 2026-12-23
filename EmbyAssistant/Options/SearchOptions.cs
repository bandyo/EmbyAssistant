using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Model.Attributes;
using System.Collections.Generic;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public enum SearchTermConversionMode
    {
        [Description("不转换")]
        None,
        [Description("繁体转简体（推荐：适配 Apple TV 语音搜索）")]
        TraditionalToSimplified,
        [Description("简体转繁体")]
        SimplifiedToTraditional
    }

    public class SearchOptions : EditableOptionsBase
    {
        public override string EditorTitle => "中文搜索增强 (Chinese Search)";

        [DisplayName("启用中文搜索增强")]
        [Description("自适应数据库分词器并完全适配 Emby 4.9 连接池，支持中文分词、拼音全拼/首字母、简繁混搜及外部 ID 搜索（开关变更需重启生效）")]
        public bool EnhanceChineseSearch { get; set; } = false;

        [DisplayName("搜索词简繁转换")]
        [Description("在查询前自动转换输入词（例如将 Apple TV 语音输入的繁体转为简体）")]
        public SearchTermConversionMode SearchTermConversion { get; set; } = SearchTermConversionMode.TraditionalToSimplified;

        [DisplayName("优化中文分词与简繁混搜")]
        [Description("自动处理中间点/连字符等特殊符号（如 hlbt 匹配“哈利·波特”）、中英文/拼汉混合（哈利bt/蜘蛛xia）、中文数字互通（蜘蛛侠3/三）及空格多词组合搜索")]
        public bool EnableMixedSimplifiedTraditional { get; set; } = true;

        [DisplayName("启用模糊拼音容错")]
        [Description("自动兼容平翘舌（z/zh、c/ch、s/sh）、鼻边音（n/l）与前后鼻音（in/ing、en/eng、an/ang），提升遥控器/语音搜索容错率")]
        public bool EnableFuzzyPinyin { get; set; } = true;

        [DisplayName("索引电视剧单集与季")]
        [Description("默认关闭以大幅加快启动速度（30 秒→1 秒内）并减少 70%+ 内存占用；仅在需要搜索单集标题时开启")]
        public bool IndexEpisodesAndSeasons { get; set; } = false;

        [DisplayName("排除原语言标题搜索")]
        [Description("避免原语言英文标题干扰拼音首字母搜索结果")]
        public bool ExcludeOriginalTitleFromSearch { get; set; } = false;

        [DisplayName("屏蔽搜索推荐列表")]
        [Description("打开搜索页时屏蔽默认推荐/热门搜索结果列表")]
        public bool BlockSearchRecommendations { get; set; } = false;

        public enum SearchItemType
        {
            [Description("电影")]
            Movie,
            [Description("合集")]
            BoxSet,
            [Description("电视节目")]
            Series,
            [Description("季")]
            Season,
            [Description("集")]
            Episode,
            [Description("演职人员")]
            Person,
            [Description("音乐专辑")]
            MusicAlbum,
            [Description("音乐艺术家")]
            MusicArtist,
            [Description("音频")]
            Audio,
            [Description("直播电视")]
            LiveTv
        }

        [Browsable(false)]
        public List<EditorSelectOption> SearchScopeList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("默认搜索范围")]
        [Description("当客户端未指定类型时限制搜索返回的项目类型（实时生效）")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(SearchScopeList))]
        public string SearchScope { get; set; } = "Movie,BoxSet,Series";

        [DisplayName("自定义 SQLite simple 分词器路径（可选）")]
        [Description("留空则自动在插件目录查找 simple.dll / libsimple.so / libsimple.dylib")]
        [EditFilePicker]
        public string CustomSimpleTokenizerPath { get; set; } = string.Empty;
    }
}
