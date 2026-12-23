using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace EmbyAssistant.Web.Helper
{
    internal static class ShortcutMenuHelper
    {
        public static string ModifiedShortcutsString { get; private set; } = string.Empty;
        public static bool HasValidNativeShortcuts { get; private set; }
        public static MemoryStream EmbyAssistantJs { get; private set; } = new MemoryStream();

        private static IServerApplicationPaths _serverApplicationPaths;

        public static void Initialize(IServerConfigurationManager configurationManager, IServerApplicationPaths serverApplicationPaths)
        {
            _serverApplicationPaths = serverApplicationPaths;
            try
            {
                EmbyAssistantJs = GetResourceStream("embyassistant.js");
                // Do NOT hijack /{Web}/modules/shortcuts.js so Emby 4.8/4.9/4.10+ always serves its native Web UI shell unmodified.
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Warn("ShortcutMenuHelper init warning: {0}", e.Message);
            }
        }

        public static string GetOrBuildShortcutsScript()
        {
            if (!HasValidNativeShortcuts && _serverApplicationPaths != null)
            {
                BuildShortcutMenuScript(_serverApplicationPaths);
            }
            return ModifiedShortcutsString;
        }

        private static MemoryStream GetResourceStream(string resourceName)
        {
            var name = typeof(Plugin).Namespace + ".Web.Resources." + resourceName;
            using var stream = typeof(ShortcutMenuHelper).GetTypeInfo().Assembly.GetManifestResourceStream(name);
            var ms = new MemoryStream();
            if (stream != null) stream.CopyTo(ms);
            ms.Seek(0, SeekOrigin.Begin);
            return ms;
        }

        /// <summary>
        /// Reads the authentic native Emby Web modules/shortcuts.js directly from the running Emby Server
        /// (supports BOTH Emby 4.8 AMD modules and Emby 4.9/4.10/4.11+ native ES Modules).
        /// </summary>
        private static string LoadNativeEmbyShortcutsJs(IServerApplicationPaths serverApplicationPaths)
        {
            var logger = Plugin.Instance?.Logger;

            var webPathProp = serverApplicationPaths?.GetType().GetProperty("WebPath")?.GetValue(serverApplicationPaths) as string;
            var entryDir = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location ?? string.Empty);

            var diskCandidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(webPathProp))
                diskCandidates.Add(Path.Combine(webPathProp, "modules", "shortcuts.js"));
            if (!string.IsNullOrWhiteSpace(serverApplicationPaths?.ProgramSystemPath))
                diskCandidates.Add(Path.Combine(serverApplicationPaths.ProgramSystemPath, "dashboard-ui", "modules", "shortcuts.js"));
            if (!string.IsNullOrWhiteSpace(entryDir))
                diskCandidates.Add(Path.Combine(entryDir, "dashboard-ui", "modules", "shortcuts.js"));
            if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
                diskCandidates.Add(Path.Combine(AppContext.BaseDirectory, "dashboard-ui", "modules", "shortcuts.js"));
            diskCandidates.Add("/system/dashboard-ui/modules/shortcuts.js");

            foreach (var path in diskCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(path))
                    {
                        var content = File.ReadAllText(path, Encoding.UTF8);
                        // Accept both AMD (define(...)) and ES Module (import/export) native Emby shortcuts.js
                        if (!string.IsNullOrWhiteSpace(content) && content.Length > 200)
                        {
                            HasValidNativeShortcuts = true;
                            logger?.Info("ShortcutMenuHelper - Loaded native shortcuts.js from disk: {0} ({1} bytes)", path, content.Length);
                            return content;
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger?.Debug("ShortcutMenuHelper - Disk read skipped ({0}): {1}", path, ex.Message);
                }
            }

            // Try Emby.Web assembly embedded resources (works when dashboard-ui is compiled into Emby.Web.dll)
            try
            {
                var embyWebAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "Emby.Web", StringComparison.OrdinalIgnoreCase));
                if (embyWebAsm != null)
                {
                    var allResources = embyWebAsm.GetManifestResourceNames();
                    var resName = allResources.FirstOrDefault(n =>
                        n.EndsWith("shortcuts.js", StringComparison.OrdinalIgnoreCase) &&
                        n.IndexOf("modules", StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? allResources.FirstOrDefault(n => n.EndsWith("shortcuts.js", StringComparison.OrdinalIgnoreCase));

                    if (!string.IsNullOrEmpty(resName))
                    {
                        using var s = embyWebAsm.GetManifestResourceStream(resName);
                        if (s != null)
                        {
                            using var r = new StreamReader(s, Encoding.UTF8);
                            var content = r.ReadToEnd();
                            if (!string.IsNullOrWhiteSpace(content) && content.Length > 200)
                            {
                                HasValidNativeShortcuts = true;
                                logger?.Info("ShortcutMenuHelper - Loaded native shortcuts.js from Emby.Web resource: {0} ({1} bytes)", resName, content.Length);
                                return content;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Debug("ShortcutMenuHelper - Emby.Web resource read skipped: {0}", ex.Message);
            }

            HasValidNativeShortcuts = false;
            logger?.Warn("ShortcutMenuHelper - Could not locate native Emby modules/shortcuts.js; checked paths: {0}",
                string.Join(", ", diskCandidates.Distinct(StringComparer.OrdinalIgnoreCase)));
            return string.Empty;
        }

        private static void BuildShortcutMenuScript(IServerApplicationPaths serverApplicationPaths)
        {
            var baseShortcuts = LoadNativeEmbyShortcutsJs(serverApplicationPaths);
            if (!HasValidNativeShortcuts || string.IsNullOrEmpty(baseShortcuts))
            {
                ModifiedShortcutsString = string.Empty;
                return;
            }

            // Appended IIFE is valid in BOTH AMD (Emby 4.8) and native ES Modules (Emby 4.9/4.10/4.11+)
            const string injectCommand = @"
;(function() {
    try {
        function eaPost(apiClient, relUrl, body) {
            return apiClient.ajax({
                type: 'POST',
                url: apiClient.getUrl(relUrl),
                data: JSON.stringify(body || {}),
                contentType: 'application/json'
            });
        }

        const embyAssistantCommandSource = {
            getCommands: function(options) {
                if (!this.globalize || !options || !options.items || options.items.length === 0) return [];
                const locale = (this.globalize.getCurrentLocale() || 'en').toLowerCase();
                const isZhCn = locale === 'zh-cn';
                const isZhHant = locale === 'zh-hk' || locale === 'zh-tw';
                const t = (cn, hant, en) => isZhCn ? cn : (isZhHant ? hant : en);
                const isAdmin = (options.user && options.user.Policy && options.user.Policy.IsAdministrator) ||
                                (options.users && Object.values(options.users)[0]?.Policy?.IsAdministrator) || false;

                const first = options.items[0];
                const single = options.items.length === 1;

                if (single && first.LibraryOptions && first.Type === 'VirtualFolder') {
                    if (first.CollectionType === 'boxsets') {
                        return [{ name: this.globalize.translate('Remove'), id: 'ea_remove', icon: 'remove_circle_outline' }];
                    }
                    if (first.CollectionType !== 'playlists') {
                        return [{ name: t('\u590D\u5236', '\u8907\u88FD', 'Copy'), id: 'ea_copy', icon: 'content_copy' }];
                    }
                }

                const result = [];

                if (single && first.Type === 'Person' && isAdmin) {
                    result.push({ name: t('\u5220\u9664\u6B64\u6F14\u5458', '\u522A\u9664\u6B64\u6F14\u54E1', 'Delete This Person'), id: 'ea_delete_person', icon: 'person_remove' });
                    return result;
                }

                if (first.Type === 'Movie') {
                    result.push({ name: this.globalize.translate('HeaderScanLibraryFiles'), id: 'ea_traverse', icon: 'refresh' });
                }

                if (single && (first.Type === 'Movie' || first.Type === 'Episode') && first.CanDelete &&
                    options.mediaSourceId && first.MediaSources && first.MediaSources.length > 1) {
                    result.push({
                        name: t('\u5220\u9664\u7248\u672C', '\u522A\u9664\u7248\u672C', 'Delete Version'),
                        id: 'ea_delver_' + options.mediaSourceId,
                        icon: 'remove'
                    });
                }

                if (isAdmin && first.Type !== 'CollectionFolder') {
                    if (single && Object.prototype.hasOwnProperty.call(first, 'LockData')) {
                        result.push(first.LockData
                            ? { name: t('\u89E3\u9501\u5143\u6570\u636E', '\u89E3\u9396\u4E2D\u7E7C\u8CC7\u6599', 'Unlock Metadata'), id: 'ea_unlock', icon: 'lock_open' }
                            : { name: t('\u9501\u5B9A\u5143\u6570\u636E', '\u9396\u5B9A\u4E2D\u7E7C\u8CC7\u6599', 'Lock Metadata'), id: 'ea_lock', icon: 'lock' });
                    } else if (!single) {
                        result.push({ name: t('\u9501\u5B9A\u5143\u6570\u636E', '\u9396\u5B9A\u4E2D\u7E7C\u8CC7\u6599', 'Lock Metadata'), id: 'ea_lock', icon: 'lock' });
                        result.push({ name: t('\u89E3\u9501\u5143\u6570\u636E', '\u89E3\u9396\u4E2D\u7E7C\u8CC7\u6599', 'Unlock Metadata'), id: 'ea_unlock', icon: 'lock_open' });
                    }

                    if (first.Type === 'Series' || first.Type === 'Season' || first.Type === 'Episode') {
                        result.push({ name: t('\u6E05\u9664\u7247\u5934\u6807\u8BB0', '\u6E05\u9664\u7247\u982D\u6A19\u8A18', 'Clear Intro Markers'), id: 'ea_clear_intro', icon: 'clear_all' });
                    }

                    if (['Movie', 'Series', 'Season', 'Episode', 'Video'].includes(first.Type)) {
                        result.push({ name: t('\u6E05\u9664\u7AE0\u8282\u56FE\u548CBIF', '\u6E05\u9664\u7AE0\u7BC0\u5716\u8207BIF', 'Clear Chapter Images & BIF'), id: 'ea_clear_chapters', icon: 'broken_image' });
                        result.push({ name: t('\u6E05\u9664\u5A92\u4F53\u4FE1\u606F', '\u6E05\u9664\u5A92\u9AD4\u8CC7\u8A0A', 'Clear MediaInfo'), id: 'ea_clear_mediainfo', icon: 'delete_sweep' });
                    }
                }

                return result;
            },
            executeCommand: function(command, items) {
                if (!command || !items || !items.length) return Promise.resolve();
                const apiClient = this.connectionManager ? this.connectionManager.currentApiClient() : window.ApiClient;
                if (!apiClient) return Promise.resolve();

                if (command === 'ea_copy') {
                    return eaPost(apiClient, 'Library/VirtualFolders/Copy', { Id: items[0].Id });
                }
                if (command === 'ea_remove') {
                    if (!window.confirm('Confirm remove library: ' + items[0].Name + '?')) return Promise.resolve();
                    return eaPost(apiClient, 'Library/VirtualFolders/Delete?refreshLibrary=false&id=' + items[0].Id, {});
                }
                if (command === 'ea_traverse') {
                    return Promise.all(items.map(i => eaPost(apiClient, 'Items/' + (i.ParentId || i.Id) + '/Refresh?Recursive=true&ImageRefreshMode=Default&MetadataRefreshMode=Default&ReplaceAllImages=false&ReplaceAllMetadata=false', {})));
                }
                if (command === 'ea_lock' || command === 'ea_unlock') {
                    return Promise.all(items.map(i => eaPost(apiClient, 'Items/' + i.Id + '/Lock?LockData=' + (command === 'ea_lock'), {})));
                }
                if (command === 'ea_clear_intro') {
                    if (!window.confirm('Clear intro markers for ' + items.length + ' item(s)?')) return Promise.resolve();
                    return Promise.all(items.map(i => eaPost(apiClient, 'Items/' + i.Id + '/ClearIntro', {})));
                }
                if (command === 'ea_clear_chapters') {
                    if (!window.confirm('Clear chapter images & BIF for ' + items.length + ' item(s)?')) return Promise.resolve();
                    return Promise.all(items.map(i => eaPost(apiClient, 'Items/' + i.Id + '/ClearChapterImages', {})));
                }
                if (command === 'ea_clear_mediainfo') {
                    if (!window.confirm('Clear MediaInfo for ' + items.length + ' item(s)?')) return Promise.resolve();
                    return Promise.all(items.map(i => eaPost(apiClient, 'Items/' + i.Id + '/ClearMediaInfo', {})));
                }
                if (command === 'ea_delete_person') {
                    if (!window.confirm('Delete person: ' + items[0].Name + '?')) return Promise.resolve();
                    return eaPost(apiClient, 'Persons/' + items[0].Id + '/DeleteSingle', {});
                }
                if (command.startsWith('ea_delver_')) {
                    const msId = command.replace('ea_delver_', '');
                    const src = (items[0].MediaSources || []).find(s => s.Id === msId);
                    if (src && window.confirm('Delete version: ' + src.Name + '?')) {
                        return eaPost(apiClient, 'Items/' + src.ItemId + '/DeleteVersion', {});
                    }
                }
                return Promise.resolve();
            }
        };

        setTimeout(() => {
            if (window.Emby && Emby.importModule) {
                Promise.all([
                    Emby.importModule('./modules/common/globalize.js'),
                    Emby.importModule('./modules/common/itemmanager/itemmanager.js'),
                    Emby.importModule('./modules/emby-apiclient/connectionmanager.js').catch(() => null)
                ]).then(mods => {
                    embyAssistantCommandSource.globalize = mods[0];
                    embyAssistantCommandSource.connectionManager = mods[2];
                    if (mods[1] && mods[1].registerCommandSource) {
                        mods[1].registerCommandSource(embyAssistantCommandSource);
                    }
                }).catch(() => {});
            }
        }, 2500);
    } catch (e) {}
})();
";

            ModifiedShortcutsString = baseShortcuts + "\n" + injectCommand;
        }
    }
}
