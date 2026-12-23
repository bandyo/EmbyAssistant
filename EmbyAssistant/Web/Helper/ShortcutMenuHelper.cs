using MediaBrowser.Controller.Configuration;
using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace EmbyAssistant.Web.Helper
{
    internal static class ShortcutMenuHelper
    {
        public static string ModifiedShortcutsString { get; private set; } = string.Empty;
        public static MemoryStream EmbyAssistantJs { get; private set; } = new MemoryStream();

        public static void Initialize(IServerConfigurationManager configurationManager)
        {
            try
            {
                EmbyAssistantJs = GetResourceStream("embyassistant.js");
                BuildShortcutMenuScript();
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

        private static void BuildShortcutMenuScript()
        {
            string baseShortcuts;
            using (var ms = GetResourceStream("shortcuts.js"))
            using (var reader = new StreamReader(ms, Encoding.UTF8))
            {
                baseShortcuts = reader.ReadToEnd();
            }

            const string injectCommand = @"
const embyAssistantCommandSource = {
    getCommands: function(options) {
        const locale = this.globalize.getCurrentLocale().toLowerCase();
        const isZhCn = locale === 'zh-cn';
        const isZhHant = locale === 'zh-hk' || locale === 'zh-tw';
        const t = (cn, hant, en) => isZhCn ? cn : (isZhHant ? hant : en);
        const isAdmin = (options.user && options.user.Policy && options.user.Policy.IsAdministrator) ||
                        (options.users && Object.values(options.users)[0]?.Policy?.IsAdministrator) || false;

        if (!options.items || options.items.length === 0) return [];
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
            Emby.importModule('./modules/common/itemmanager/itemmanager.js').then(itemmanager => {
                itemmanager.registerCommandSource(embyAssistantCommandSource);
            });
        });
    }
}, 2500);
";

            ModifiedShortcutsString = baseShortcuts + "\n" + injectCommand;
        }
    }
}
