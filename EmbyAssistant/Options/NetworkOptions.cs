using Emby.Web.GenericEdit;
using MediaBrowser.Model.Attributes;
using System.ComponentModel;

namespace EmbyAssistant.Options
{
    public enum ProxyServerMode
    {
        [Description("刮削白名单模式（仅代理刮削源/插件商店等域名）")]
        ScrapeWhitelist,
        [Description("全局代理模式（排除本机与 RFC1918 私有网段）")]
        GlobalProxy
    }

    public class NetworkOptions : EditableOptionsBase
    {
        public override string EditorTitle => "网络与代理设置 (Network & Proxy)";

        [DisplayName("启用代理服务器")]
        [Description("Emby 对外 HTTP 请求走代理服务器（启用/关闭/变更后建议重启 Emby 彻底生效）")]
        public bool EnableProxyServer { get; set; } = false;

        [DisplayName("代理服务器地址")]
        [Description("格式：http://ip:port 或 http://user:pass@ip:port")]
        [VisibleCondition(nameof(EnableProxyServer), SimpleCondition.IsTrue)]
        public string ProxyServerUrl { get; set; } = string.Empty;

        [DisplayName("代理模式")]
        [Description("默认使用“刮削白名单”模式，仅代理刮削源/GitHub/Emby商店/通知/IntroDb等；全局模式仅绕过 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16")]
        [VisibleCondition(nameof(EnableProxyServer), SimpleCondition.IsTrue)]
        public ProxyServerMode ProxyMode { get; set; } = ProxyServerMode.ScrapeWhitelist;

        [DisplayName("自定义额外白名单域名（可选）")]
        [Description("逗号分隔的域名通配符，例如 *.example.com,api.custom.org（在刮削白名单模式下生效）")]
        [VisibleCondition(nameof(EnableProxyServer), SimpleCondition.IsTrue)]
        public string CustomProxyWhitelistDomains { get; set; } = string.Empty;

        [DisplayName("自定义本地发现地址")]
        [Description("覆盖 Emby 系统信息与局域网 UDP 广播返回的本地入口地址（例如 https://emby.local:8443）；填入 BLOCKED 则彻底禁用 UDP 应答")]
        public string CustomLocalDiscoveryAddress { get; set; } = string.Empty;
    }
}
