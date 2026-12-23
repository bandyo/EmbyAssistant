using EmbyAssistant.Common;
using EmbyAssistant.Options;
using HarmonyLib;
using System;
using System.Net;
using System.Net.Http;
using System.Reflection;

namespace EmbyAssistant.Mod
{
    /// <summary>
    /// Implements an IWebProxy supporting both "Scrape Whitelist" mode and "Global Proxy" mode
    /// (bypassing loopback & RFC1918 private networks).
    /// </summary>
    public class EmbyAssistantWebProxy : IWebProxy
    {
        private readonly Uri _proxyUri;
        private readonly ProxyServerMode _mode;
        private readonly string _customWhitelist;

        public ICredentials Credentials { get; set; }

        public EmbyAssistantWebProxy(string scheme, string host, int port, string username, string password,
            ProxyServerMode mode, string customWhitelist)
        {
            _proxyUri = new UriBuilder(scheme, host, port).Uri;
            _mode = mode;
            _customWhitelist = customWhitelist;

            if (!string.IsNullOrEmpty(username))
            {
                Credentials = new NetworkCredential(username, password ?? string.Empty);
            }
        }

        public Uri GetProxy(Uri destination) => IsBypassed(destination) ? destination : _proxyUri;

        public bool IsBypassed(Uri host)
        {
            if (host == null) return true;
            return !CommonUtility.ShouldUseProxy(host, _mode, _customWhitelist);
        }
    }

    /// <summary>
    /// Network Harmony Mod:
    /// 1) Injects ScrapeWhitelist / GlobalProxy into outgoing HttpClientHandler / Emby HttpClient calls + optional GZip decompression.
    /// 2) Overrides Local Discovery Address (HTTP system info + UDP broadcast discovery, supporting BLOCKED to mute UDP replies).
    /// </summary>
    public class NetworkProxyMod : PatchBase
    {
        private static EmbyAssistantWebProxy _activeProxy;

        public NetworkProxyMod(Harmony harmony) : base(harmony) { }

        protected override void OnInitialize()
        {
            RefreshProxyInstance();
        }

        public static void RefreshProxyInstance()
        {
            var netOpts = Plugin.Instance?.GetPluginOptions()?.NetworkOptions;
            if (netOpts == null || !netOpts.EnableProxyServer ||
                !CommonUtility.TryParseProxyUrl(netOpts.ProxyServerUrl, out var scheme, out var host, out var port, out var user, out var pass))
            {
                _activeProxy = null;
                return;
            }

            _activeProxy = new EmbyAssistantWebProxy(scheme, host, port, user, pass, netOpts.ProxyMode, netOpts.CustomProxyWhitelistDomains);
        }

        protected override void OnApply()
        {
            RefreshProxyInstance();

            // 1) Patch HttpClientHandler constructor for proxy + GZip
            var handlerCtor = typeof(HttpClientHandler).GetConstructor(Type.EmptyTypes);
            if (handlerCtor != null)
            {
                PatchMethod(handlerCtor,
                    postfix: typeof(NetworkProxyMod).GetMethod(nameof(HttpClientHandlerCtorPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            }

            // 2) Patch Emby ServerApplicationHost GetLocalApiUrl overloads (both sync string and async Task<string>)
            var appHostType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.ApplicationHost");
            if (appHostType != null)
            {
                PatchMethodsByName(appHostType, "GetLocalApiUrl",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    postfix: typeof(NetworkProxyMod).GetMethod(nameof(GetLocalApiUrlStringPostfix), BindingFlags.Static | BindingFlags.NonPublic),
                    filter: m => m.ReturnType == typeof(string));

                PatchMethodsByName(appHostType, "GetLocalApiUrl",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    postfix: typeof(NetworkProxyMod).GetMethod(nameof(GetLocalApiUrlTaskPostfix), BindingFlags.Static | BindingFlags.NonPublic),
                    filter: m => m.ReturnType == typeof(System.Threading.Tasks.Task<string>));
            }

            // 3) Patch Emby UDP ServerDiscovery responder to mute when set to BLOCKED
            var udpType = FindEmbyType("Emby.Server.Implementations", "Emby.Server.Implementations.Udp.UdpServer");
            if (udpType != null)
            {
                PatchMethodsByName(udpType, "RespondToMessage",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    prefix: typeof(NetworkProxyMod).GetMethod(nameof(UdpRespondPrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }
        }

        protected override void OnRevert()
        {
            _activeProxy = null;
        }

        private static void HttpClientHandlerCtorPostfix(HttpClientHandler __instance)
        {
            if (__instance == null) return;
            try
            {
                var proxy = _activeProxy;
                if (proxy != null)
                {
                    __instance.Proxy = proxy;
                    __instance.UseProxy = true;
                }

                var metaOpts = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions;
                if (metaOpts != null && metaOpts.EnableAltMovieDb && metaOpts.EnableAutomaticDecompression &&
                    __instance.SupportsAutomaticDecompression)
                {
                    __instance.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                }
            }
            catch { }
        }

        private static void GetLocalApiUrlStringPostfix(ref string __result)
        {
            var custom = Plugin.Instance?.GetPluginOptions()?.NetworkOptions?.CustomLocalDiscoveryAddress?.Trim();
            if (string.IsNullOrWhiteSpace(custom) || string.Equals(custom, "BLOCKED", StringComparison.OrdinalIgnoreCase))
                return;

            if (CommonUtility.IsValidHttpUrl(custom))
            {
                __result = custom.TrimEnd('/');
            }
        }

        private static void GetLocalApiUrlTaskPostfix(ref System.Threading.Tasks.Task<string> __result)
        {
            var custom = Plugin.Instance?.GetPluginOptions()?.NetworkOptions?.CustomLocalDiscoveryAddress?.Trim();
            if (string.IsNullOrWhiteSpace(custom) || string.Equals(custom, "BLOCKED", StringComparison.OrdinalIgnoreCase))
                return;

            if (CommonUtility.IsValidHttpUrl(custom))
            {
                __result = System.Threading.Tasks.Task.FromResult(custom.TrimEnd('/'));
            }
        }

        private static bool UdpRespondPrefix()
        {
            var custom = Plugin.Instance?.GetPluginOptions()?.NetworkOptions?.CustomLocalDiscoveryAddress?.Trim();
            if (string.Equals(custom, "BLOCKED", StringComparison.OrdinalIgnoreCase))
            {
                // Suppress Emby UDP discovery broadcast response completely
                return false;
            }
            return true;
        }
    }
}
