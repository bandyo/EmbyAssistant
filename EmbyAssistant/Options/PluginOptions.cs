using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using Emby.Web.GenericEdit.Validation;
using MediaBrowser.Model.Attributes;
using System;
using System.ComponentModel;
using System.Linq;
using static EmbyAssistant.Options.GeneralOptions;

namespace EmbyAssistant.Options
{
    public class PluginOptions : EditableOptionsBase
    {
        public override string EditorTitle => "Emby Assistant Pro";

        public override string EditorDescription => "全能 Emby 增强插件（STRM/ISO/分布式提取、中文搜索、本地 TMDB、豆瓣辅助、片头刮削、多版本与体验增强）";

        public GenericItemList Disclaimer { get; set; } = new GenericItemList();

        [VisibleCondition(nameof(ShowConflictPluginLoadedStatus), SimpleCondition.IsTrue)]
        public StatusItem ConflictPluginLoadedStatus { get; set; } = new StatusItem();

        public StatusItem RuntimeStatus { get; set; } = new StatusItem();

        [DisplayName("常规与独占提取设置")]
        public GeneralOptions GeneralOptions { get; set; } = new GeneralOptions();

        [DisplayName("媒体信息与图像提取")]
        public MediaInfoExtractOptions MediaInfoExtractOptions { get; set; } = new MediaInfoExtractOptions();

        [DisplayName("元数据与刮削增强")]
        public MetadataEnhanceOptions MetadataEnhanceOptions { get; set; } = new MetadataEnhanceOptions();

        [DisplayName("片头片尾探测与刮削")]
        public IntroSkipOptions IntroSkipOptions { get; set; } = new IntroSkipOptions();

        [DisplayName("中文搜索增强")]
        public SearchOptions SearchOptions { get; set; } = new SearchOptions();

        [DisplayName("网络与代理设置")]
        public NetworkOptions NetworkOptions { get; set; } = new NetworkOptions();

        [DisplayName("多版本、字幕、通知与体验增强")]
        public ExperienceEnhanceOptions ExperienceEnhanceOptions { get; set; } = new ExperienceEnhanceOptions();

        [DisplayName("关于")]
        public AboutOptions AboutOptions { get; set; } = new AboutOptions();

        [Browsable(false)]
        public bool ShowConflictPluginLoadedStatus =>
            AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetName().Name)
                .Any(n => string.Equals(n, "StrmExtract", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(n, "StrmAssistant", StringComparison.OrdinalIgnoreCase));

        protected override void Validate(ValidationContext context)
        {
            if (GeneralOptions.CatchupMode &&
                (GeneralOptions.CatchupTaskScope ?? string.Empty).Contains(CatchupTask.Fingerprint.ToString()) &&
                !IntroSkipOptions.UnlockIntroSkip)
            {
                context.AddValidationError("启用追更片头声纹提取前，请先开启“解锁原生片头声纹探测”。");
            }

            if (GeneralOptions.ExclusiveExtract && !string.IsNullOrEmpty(GeneralOptions.ExclusiveControlScope))
            {
                var controls = GeneralOptions.ExclusiveControlScope.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                bool hasBlock = controls.Contains(ExclusiveControl.CatchAllBlock.ToString());
                bool hasAllow = controls.Contains(ExclusiveControl.CatchAllAllow.ToString());
                bool hasOnChange = controls.Contains(ExclusiveControl.ExtractOnFileChange.ToString());
                bool hasIgnoreChange = controls.Contains(ExclusiveControl.IgnoreFileChange.ToString());

                if (hasBlock && (hasAllow || hasOnChange))
                {
                    context.AddValidationError("独占模式：“尽可能全阻止”不能与“尽可能全放行”或“文件变更后自动提取”同时启用。");
                }

                if (hasIgnoreChange && hasOnChange)
                {
                    context.AddValidationError("独占模式：“忽略文件变更检测”不能与“文件变更后自动提取”同时启用。");
                }
            }

            if (NetworkOptions.EnableProxyServer &&
                !string.IsNullOrWhiteSpace(NetworkOptions.ProxyServerUrl) &&
                !Common.CommonUtility.IsValidProxyUrl(NetworkOptions.ProxyServerUrl))
            {
                context.AddValidationError("代理服务器地址格式无效，请使用 http://ip:port 或 http://user:pass@ip:port。");
            }

            if (!string.IsNullOrWhiteSpace(NetworkOptions.CustomLocalDiscoveryAddress) &&
                !string.Equals(NetworkOptions.CustomLocalDiscoveryAddress.Trim(), "BLOCKED", StringComparison.OrdinalIgnoreCase) &&
                !Common.CommonUtility.IsValidHttpUrl(NetworkOptions.CustomLocalDiscoveryAddress.Trim()))
            {
                context.AddValidationError("自定义本地发现地址必须为有效的 http(s):// URL，或关键字 BLOCKED。");
            }
        }
    }
}
