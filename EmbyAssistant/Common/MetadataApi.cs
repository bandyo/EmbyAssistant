using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Common.LanguageUtility;

namespace EmbyAssistant.Common
{
    public class MetadataApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IServerConfigurationManager _configurationManager;
        private readonly ILocalizationManager _localizationManager;
        private readonly IFileSystem _fileSystem;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IHttpClient _httpClient;

        private static readonly LruCache LruCache = new LruCache(64);
        private static long _lastRequestTicks;

        public const int RequestIntervalMs = 100;
        public static readonly TimeSpan DefaultCacheTime = TimeSpan.FromHours(6.0);

        public MetadataApi(ILibraryManager libraryManager, IFileSystem fileSystem,
            IServerConfigurationManager configurationManager, ILocalizationManager localizationManager,
            IJsonSerializer jsonSerializer, IHttpClient httpClient)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _configurationManager = configurationManager;
            _localizationManager = localizationManager;
            _fileSystem = fileSystem;
            _jsonSerializer = jsonSerializer;
            _httpClient = httpClient;
        }

        public MetadataRefreshOptions GetMetadataFullRefreshOptions() =>
            new MetadataRefreshOptions(new DirectoryService(_logger, _fileSystem))
            {
                EnableRemoteContentProbe = false,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllMetadata = true,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllImages = true,
                EnableThumbnailImageExtraction = false,
                EnableSubtitleDownloading = false
            };

        public MetadataRefreshOptions GetMetadataValidationRefreshOptions() =>
            new MetadataRefreshOptions(new DirectoryService(_logger, _fileSystem))
            {
                EnableRemoteContentProbe = false,
                MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                ReplaceAllMetadata = false,
                ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                ReplaceAllImages = false,
                EnableThumbnailImageExtraction = false,
                EnableSubtitleDownloading = false
            };

        public string GetPreferredMetadataLanguage(BaseItem item)
        {
            var libraryOptions = _libraryManager.GetLibraryOptions(item);
            var language = item.PreferredMetadataLanguage;
            if (string.IsNullOrEmpty(language))
                language = item.GetParents().Select(i => i.PreferredMetadataLanguage).FirstOrDefault(i => !string.IsNullOrEmpty(i));
            if (string.IsNullOrEmpty(language))
                language = libraryOptions?.PreferredMetadataLanguage;
            if (string.IsNullOrEmpty(language))
                language = _configurationManager.Configuration.PreferredMetadataLanguage;
            return language;
        }

        public string GetServerPreferredMetadataLanguage() =>
            _configurationManager.Configuration.PreferredMetadataLanguage;

        public string[] GetConfiguredMovieDbFallbackLanguages()
        {
            var opts = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions;
            var raw = (opts.MovieDbFallbackLanguages ?? string.Empty)
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .ToList();

            if (raw.Count == 0) raw.AddRange(DefaultMovieDbFallbackLanguages);

            // If PreferTraditionalChinese is enabled, prioritize zh-TW and zh-HK ahead of zh-CN/zh-SG
            if (opts.PreferTraditionalChinese)
            {
                raw = raw.OrderBy(l => IsTraditionalLanguageCode(l) ? 0 : (IsSimplifiedLanguageCode(l) ? 1 : 2)).ToList();
            }

            return raw.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        /// <summary>
        /// Scores an image language against the requested preferred language, strictly separating
        /// Simplified Chinese (zh-CN/zh-SG) and Traditional Chinese (zh-TW/zh-HK) when enabled.
        /// </summary>
        public static int ScoreImageLanguageMatch(string imageLang, string preferredLang, bool distinguishSimpTrad)
        {
            if (string.IsNullOrEmpty(imageLang)) return 10; // textless fallback
            if (string.IsNullOrEmpty(preferredLang)) return 50;

            if (string.Equals(imageLang, preferredLang, StringComparison.OrdinalIgnoreCase))
                return 100;

            if (distinguishSimpTrad)
            {
                bool prefSimp = IsSimplifiedLanguageCode(preferredLang);
                bool prefTrad = IsTraditionalLanguageCode(preferredLang);
                bool imgSimp = IsSimplifiedLanguageCode(imageLang);
                bool imgTrad = IsTraditionalLanguageCode(imageLang);

                if (prefSimp && imgSimp) return 90;
                if (prefTrad && imgTrad) return 90;
                if (prefSimp && imgTrad) return 20; // strongly deprioritize mismatch
                if (prefTrad && imgSimp) return 20;
            }

            var imgBase = imageLang.Split('-')[0];
            var prefBase = preferredLang.Split('-')[0];
            if (string.Equals(imgBase, prefBase, StringComparison.OrdinalIgnoreCase))
                return 70;

            return string.Equals(imgBase, "en", StringComparison.OrdinalIgnoreCase) ? 30 : 5;
        }

        public string ProcessTextWithChinesePreference(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            var preferTrad = Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions?.PreferTraditionalChinese ?? false;
            return ApplyChineseVariantPreference(input, preferTrad);
        }

        public string ProcessPersonInfo(string input, bool clean)
        {
            if (string.IsNullOrEmpty(input)) return input;
            input = ProcessTextWithChinesePreference(input);
            if (clean) input = CleanPersonName(input);
            return input;
        }

        public async Task<MetadataResult<Person>> GetPersonMetadataFromMovieDb(Person item,
            string preferredMetadataLanguage, IDirectoryService directoryService, CancellationToken cancellationToken)
        {
            var libraryOptions = _libraryManager.GetLibraryOptions(item);
            IHasLookupInfo<PersonLookupInfo> lookupItem = item;
            var lookupInfo = lookupItem.GetLookupInfo(libraryOptions);
            lookupInfo.MetadataLanguage = preferredMetadataLanguage;

            var provider = Plugin.Instance.ApplicationHost.GetExports<IMetadataProvider>()
                .FirstOrDefault(p => p.GetType().Name == "MovieDbPersonProvider")
                as IRemoteMetadataProvider<Person, PersonLookupInfo>;

            if (provider == null) return new MetadataResult<Person>();

            if (provider is IRemoteMetadataProviderWithOptions<Person, PersonLookupInfo> withOpts)
            {
                return await withOpts.GetMetadata(new RemoteMetadataFetchOptions<PersonLookupInfo>
                {
                    SearchInfo = lookupInfo,
                    DirectoryService = directoryService
                }, cancellationToken).ConfigureAwait(false);
            }

            return await provider.GetMetadata(lookupInfo, cancellationToken).ConfigureAwait(false);
        }

        public async Task<T> GetMovieDbResponse<T>(string url, string cacheKey, string cachePath,
            CancellationToken cancellationToken) where T : class
        {
            var cached = TryGetFromCache<T>(cacheKey, cachePath);
            if (cached != null) return cached;

            var waitMs = Math.Min((RequestIntervalMs * 10000L - (DateTimeOffset.UtcNow.Ticks - _lastRequestTicks)) / 10000L, RequestIntervalMs);
            if (waitMs > 0) await Task.Delay((int)waitMs, cancellationToken).ConfigureAwait(false);
            _lastRequestTicks = DateTimeOffset.UtcNow.Ticks;

            var options = new HttpRequestOptions
            {
                Url = url,
                CancellationToken = cancellationToken,
                AcceptHeader = "application/json",
                BufferContent = true,
                UserAgent = Plugin.Instance.UserAgent
            };

            try
            {
                using var response = await _httpClient.SendAsync(options, "GET").ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK) return null;

                await using var stream = response.Content;
                var result = _jsonSerializer.DeserializeFromStream<T>(stream);
                if (result != null) AddOrUpdateCache(result, cacheKey, cachePath);
                return result;
            }
            catch (Exception ex)
            {
                _logger.Debug("GetMovieDbResponse failed for {0}: {1}", url, ex.Message);
                return null;
            }
        }

        public T TryGetFromCache<T>(string cacheKey, string cachePath) where T : class
        {
            if (string.IsNullOrEmpty(cacheKey) || string.IsNullOrEmpty(cachePath)) return null;
            if (LruCache.TryGetFromCache(cacheKey, out T result)) return result;

            var info = _fileSystem.GetFileSystemInfo(cachePath);
            if (info.Exists && DateTimeOffset.UtcNow - _fileSystem.GetLastWriteTimeUtc(info) <= DefaultCacheTime)
            {
                result = _jsonSerializer.DeserializeFromFile<T>(cachePath);
                if (result != null) LruCache.AddOrUpdateCache(cacheKey, result);
                return result;
            }

            return null;
        }

        public void AddOrUpdateCache<T>(T result, string cacheKey, string cachePath)
        {
            if (result == null || string.IsNullOrEmpty(cacheKey) || string.IsNullOrEmpty(cachePath)) return;
            _fileSystem.CreateDirectory(_fileSystem.GetDirectoryName(cachePath));
            _jsonSerializer.SerializeToFile(result, cachePath);
            LruCache.AddOrUpdateCache(cacheKey, result);
        }
    }
}
