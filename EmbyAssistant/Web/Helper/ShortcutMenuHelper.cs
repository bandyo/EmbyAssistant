using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace EmbyAssistant.Web.Helper
{
    internal static class ShortcutMenuHelper
    {
        public static string ModifiedShortcutsString { get; private set; } = string.Empty;
        public static MemoryStream EmbyAssistantJs { get; private set; } = new MemoryStream();

        public static void Initialize(IServerConfigurationManager configurationManager, IServerApplicationPaths serverApplicationPaths)
        {
            try
            {
                EmbyAssistantJs = GetResourceStream("embyassistant.js");
                BuildShortcutMenuScript(serverApplicationPaths);
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Warn("ShortcutMenuHelper init warning: {0}", e.Message);
            }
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
        /// (supporting Emby 4.8, 4.9, 4.10, 4.11+), falling back to Emby.Web assembly resources or bundled copy.
        /// </summary>
        private static string LoadNativeEmbyShortcutsJs(IServerApplicationPaths serverApplicationPaths)
        {
            var logger = Plugin.Instance?.Logger;

            // 1. Try disk paths from running Emby Server (always matches exact installed Emby version!)
            var webPathProp = serverApplicationPaths?.GetType().GetProperty("WebPath")?.GetValue(serverApplicationPaths) as string;
            var diskCandidates = new[]
            {
                !string.IsNullOrEmpty(webPathProp)
                    ? Path.Combine(webPathProp, "modules", "shortcuts.js")
                    : null,
                !string.IsNullOrEmpty(serverApplicationPaths?.ProgramSystemPath)
                    ? Path.Combine(serverApplicationPaths.ProgramSystemPath, "dashboard-ui", "modules", "shortcuts.js")
                    : null,
                Path.Combine(AppContext.BaseDirectory, "dashboard-ui", "modules", "shortcuts.js")
            }.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var path in diskCandidates)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        var content = File.ReadAllText(path, Encoding.UTF8);
                        if (!string.IsNullOrWhiteSpace(content) && content.Contains("define("))
                        {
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

            // 2. Try Emby.Web assembly embedded resource
            try
            {
                var embyWebAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "Emby.Web", StringComparison.OrdinalIgnoreCase));
                if (embyWebAsm != null)
                {
                    var resName = embyWebAsm.GetManifestResourceNames()
                        .FirstOrDefault(n => n.EndsWith("shortcuts.js", StringComparison.OrdinalIgnoreCase) &&
                                             n.IndexOf("modules", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!string.IsNullOrEmpty(resName))
                    {
                        using var s = embyWebAsm.GetManifestResourceStream(resName);
                        if (s != null)
                        {
                            using var r = new StreamReader(s, Encoding.UTF8);
                            var content = r.ReadToEnd();
                            if (!string.IsNullOrWhiteSpace(content))
                            {
                                logger?.Info("ShortcutMenuHelper - Loaded native shortcuts.js from Emby.Web resource: {0}", resName);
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

            // 3. Fallback to bundled shortcuts.js
            using var fallbackStream = GetResourceStream("shortcuts.js");
            using var reader = new StreamReader(fallbackStream, Encoding.UTF8);
            var fallback = reader.ReadToEnd();
            logger?.Warn("ShortcutMenuHelper - Falling back to bundled shortcuts.js ({0} bytes)", fallback.Length);
            return fallback;
        }

        private static void BuildShortcutMenuScript(IServerApplicationPaths serverApplicationPaths)
        {
            var baseShortcuts = LoadNativeEmbyShortcutsJs(serverApplicationPaths);

            const string injectCommand = @"
;(function() {
    try {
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
                    if (single && first.hasOwnProperty('LockData')) {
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
                if (!command || !items || !items.length) return;
                return require(['components/embyassistant/embyassistant']).then(responses => {
                    const api = responses[0];
                    if (command.startsWith('ea_delver_')) {
                        const msId = command.replace('ea_delver_', '');
                        const src = (items[0].MediaSources || []).find(s => s.Id === msId);
                        if (src) return api.delver(src.ItemId, src.Name, items[0].Type);
                    }
                    if (command === 'ea_copy') return api.copy(items[0].Id);
                    if (command === 'ea_remove') return api.remove(items[0].Id, items[0].Name);
                    if (command === 'ea_traverse') return Promise.all(items.map(i => api.traverse(i.ParentId || i.Id)));
                    if (command === 'ea_lock' || command === 'ea_unlock') return Promise.all(items.map(i => api.lock(i.Id, command === 'ea_lock')));
                    if (command === 'ea_clear_intro') return api.clearBatch(items, 'ClearIntro', '\u6E05\u9664\u7247\u5934\u6807\u8BB0');
                    if (command === 'ea_clear_chapters') return api.clearBatch(items, 'ClearChapterImages', '\u6E05\u9664\u7AE0\u8282\u56FE\u548CBIF');
                    if (command === 'ea_clear_mediainfo') return api.clearBatch(items, 'ClearMediaInfo', '\u6E05\u9664\u5A92\u4F53\u4FE1\u606F');
                    if (command === 'ea_delete_person') return api.deletePerson(items[0].Id, items[0].Name);
                });
            }
        };

        setTimeout(() => {
            if (window.Emby && Emby.importModule) {
                Emby.importModule('./modules/common/globalize.js').then(globalize => {
                    embyAssistantCommandSource.globalize = globalize;
                    return Emby.importModule('./modules/common/itemmanager/itemmanager.js');
                }).then(itemmanager => {
                    if (itemmanager && itemmanager.registerCommandSource) {
                        itemmanager.registerCommandSource(embyAssistantCommandSource);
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
