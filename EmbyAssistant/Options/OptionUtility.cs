using Emby.Media.Common.Extensions;
using MediaBrowser.Controller.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using static EmbyAssistant.Options.GeneralOptions;
using static EmbyAssistant.Options.IntroSkipOptions;
using static EmbyAssistant.Options.MetadataEnhanceOptions;

namespace EmbyAssistant.Options
{
    public static class OptionUtility
    {
        private static HashSet<string> _selectedCatchupTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _selectedIntroSkipPreferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _selectedExclusiveControls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _selectedDoubanFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, int> _perLibraryFingerprintMinutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public static void InitializeOptionCache()
        {
            UpdateCatchupScope();
            UpdateIntroSkipPreferences();
            UpdateExclusiveControls();
            UpdateDoubanScope();
            UpdatePerLibraryFingerprintMinutes();
        }

        public static void UpdateCatchupScope()
        {
            var scope = Plugin.Instance?.GetPluginOptions()?.GeneralOptions?.CatchupTaskScope;
            _selectedCatchupTasks = SplitToSet(scope);
        }

        public static bool IsCatchupTaskSelected(params CatchupTask[] tasksToCheck) =>
            tasksToCheck.Any(f => _selectedCatchupTasks.Contains(f.ToString()));

        public static string GetSelectedCatchupTaskDescription() =>
            string.Join(", ", _selectedCatchupTasks);

        public static void UpdateIntroSkipPreferences()
        {
            var prefs = Plugin.Instance?.GetPluginOptions()?.IntroSkipOptions?.IntroSkipPreferences;
            _selectedIntroSkipPreferences = SplitToSet(prefs);
        }

        public static bool IsIntroSkipPreferenceSelected(params IntroSkipPreference[] prefsToCheck) =>
            prefsToCheck.Any(f => _selectedIntroSkipPreferences.Contains(f.ToString()));

        public static void UpdateExclusiveControls()
        {
            var controls = Plugin.Instance?.GetPluginOptions()?.GeneralOptions?.ExclusiveControlScope;
            _selectedExclusiveControls = SplitToSet(controls);
        }

        public static bool IsExclusiveControlSelected(params ExclusiveControl[] controlsToCheck) =>
            controlsToCheck.Any(f => _selectedExclusiveControls.Contains(f.ToString()));

        public static void UpdateDoubanScope()
        {
            var scope = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions?.DoubanAssistScrapeScope;
            _selectedDoubanFields = SplitToSet(scope);
        }

        public static bool IsDoubanFieldSelected(DoubanScrapeField field) =>
            _selectedDoubanFields.Contains(field.ToString());

        public static void UpdatePerLibraryFingerprintMinutes()
        {
            var raw = Plugin.Instance?.GetPluginOptions()?.IntroSkipOptions?.PerLibraryFingerprintMinutes;
            _perLibraryFingerprintMinutes = ParsePerLibraryMinutes(raw);
        }

        public static Dictionary<string, int> ParsePerLibraryMinutes(string raw)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(raw)) return result;

            var entries = raw.Split(new[] { ';', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var entry in entries)
            {
                var sepIdx = entry.IndexOf('=');
                if (sepIdx < 0) sepIdx = entry.IndexOf(':');
                if (sepIdx <= 0 || sepIdx >= entry.Length - 1) continue;

                var key = entry.Substring(0, sepIdx).Trim();
                var valStr = entry.Substring(sepIdx + 1).Trim();
                if (!string.IsNullOrEmpty(key) && int.TryParse(valStr, out var minutes) && minutes >= 2 && minutes <= 20)
                {
                    result[key] = minutes;
                }
            }

            return result;
        }

        public static int GetFingerprintMinutesForLibrary(string libraryId, string libraryName, int defaultMinutes)
        {
            if (!string.IsNullOrEmpty(libraryId) && _perLibraryFingerprintMinutes.TryGetValue(libraryId, out var byId))
                return byId;
            if (!string.IsNullOrEmpty(libraryName) && _perLibraryFingerprintMinutes.TryGetValue(libraryName, out var byName))
                return byName;
            return defaultMinutes;
        }

        public static HashSet<string> SplitToSet(string raw, params char[] separators)
        {
            var seps = separators != null && separators.Length > 0 ? separators : new[] { ',', ';', '\n', '\r' };
            return new HashSet<string>(
                (raw ?? string.Empty).Split(seps, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }

        public static string[] GetValidLibraryIds(string scope)
        {
            var libraryIds = scope?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var validLibraryIds = Array.Empty<string>();

            if (libraryIds?.Any() is true)
            {
                var parsedIds = libraryIds.Select(id => long.TryParse(id, out var result) ? result : (long?)null)
                    .Where(id => id.HasValue)
                    .Select(id => id.Value)
                    .ToArray();

                if (parsedIds.Any() && BaseItem.LibraryManager != null)
                {
                    validLibraryIds = BaseItem.LibraryManager
                        .GetInternalItemIds(new InternalItemsQuery { ItemIds = parsedIds })
                        .Select(id => id.ToString())
                        .ToArray();
                }
            }

            return validLibraryIds;
        }
    }
}
