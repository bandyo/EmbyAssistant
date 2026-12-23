using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements.List;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public class AboutOptions : EditableOptionsBase
    {
        public AboutOptions()
        {
            VersionInfoList = new GenericItemList();
        }

        public override string EditorTitle => "关于 (About)";

        public GenericItemList VersionInfoList { get; set; }

        [DisplayName("调试日志模式")]
        [Description("开启后在下次重启时输出详细 Harmony 补丁和内部调试信息")]
        public bool DebugMode { get; set; } = false;

        [Browsable(false)]
        public string GitHubToken { get; set; } = string.Empty;

        [Browsable(false)]
        public string GitHubProxy { get; set; } = string.Empty;
    }
}
