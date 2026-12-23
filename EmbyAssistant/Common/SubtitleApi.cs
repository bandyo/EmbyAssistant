using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.Common
{
    /// <summary>
    /// Independent external subtitle & Emby 4.9+ external audio track scanner.
    /// </summary>
    public class SubtitleApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly IFileSystem _fileSystem;
        private readonly IMediaProbeManager _mediaProbeManager;

        private readonly object _subtitleResolver;
        private readonly MethodInfo _getExternalSubtitleStreams;
        private readonly object _ffProbeSubtitleInfo;
        private readonly MethodInfo _updateExternalSubtitleStream;

        // Emby 4.9+ External Audio support via reflection
        private readonly object _externalAudioResolver;
        private readonly MethodInfo _getExternalAudioStreams;
        private readonly MethodInfo _updateExternalAudioStream;

        private static readonly HashSet<string> ProbeSubExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".sub", ".smi", ".sami", ".mpl", ".sup", ".idx" };

        private static readonly HashSet<string> ExternalAudioExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".mka", ".ac3", ".eac3", ".dts", ".dtshd", ".thd", ".flac", ".aac", ".m4a", ".mp3", ".opus", ".ogg", ".wav", ".wma"
            };

        public bool SupportsExternalAudio =>
            Plugin.Instance.ApplicationHost.ApplicationVersion >= new Version("4.9.0.0") &&
            Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.EnableExternalAudioScan;

        public SubtitleApi(ILibraryManager libraryManager, IFileSystem fileSystem, IMediaProbeManager mediaProbeManager,
            ILocalizationManager localizationManager, IItemRepository itemRepository)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _fileSystem = fileSystem;
            _mediaProbeManager = mediaProbeManager;

            try
            {
                var embyProviders = Assembly.Load("Emby.Providers");
                var subtitleResolverType = embyProviders.GetType("Emby.Providers.MediaInfo.SubtitleResolver");
                if (subtitleResolverType != null)
                {
                    var ctor = subtitleResolverType.GetConstructor(new[]
                    {
                        typeof(ILocalizationManager), typeof(IFileSystem), typeof(ILibraryManager)
                    });
                    _subtitleResolver = ctor?.Invoke(new object[] { localizationManager, fileSystem, libraryManager });
                    _getExternalSubtitleStreams = subtitleResolverType.GetMethod("GetExternalSubtitleStreams");
                    // Emby 4.9 may also expose GetExternalAudioStreams on SubtitleResolver or ExternalAudioResolver
                    _getExternalAudioStreams = subtitleResolverType.GetMethod("GetExternalAudioStreams");
                    if (_getExternalAudioStreams != null)
                    {
                        _externalAudioResolver = _subtitleResolver;
                    }
                }

                if (_externalAudioResolver == null)
                {
                    var audioResolverType = embyProviders.GetType("Emby.Providers.MediaInfo.ExternalAudioResolver")
                                            ?? embyProviders.GetType("Emby.Providers.MediaInfo.AudioResolver");
                    if (audioResolverType != null)
                    {
                        var ctor = audioResolverType.GetConstructors().FirstOrDefault();
                        if (ctor != null)
                        {
                            var args = ctor.GetParameters().Select(p =>
                            {
                                if (p.ParameterType == typeof(ILocalizationManager)) return (object)localizationManager;
                                if (p.ParameterType == typeof(IFileSystem)) return fileSystem;
                                if (p.ParameterType == typeof(ILibraryManager)) return libraryManager;
                                return null;
                            }).ToArray();
                            _externalAudioResolver = ctor.Invoke(args);
                            _getExternalAudioStreams = audioResolverType.GetMethod("GetExternalAudioStreams")
                                                       ?? audioResolverType.GetMethod("GetExternalStreams");
                        }
                    }
                }

                var ffProbeSubType = embyProviders.GetType("Emby.Providers.MediaInfo.FFProbeSubtitleInfo");
                if (ffProbeSubType != null)
                {
                    var ctor = ffProbeSubType.GetConstructor(new[] { typeof(IMediaProbeManager) });
                    _ffProbeSubtitleInfo = ctor?.Invoke(new object[] { mediaProbeManager });
                    _updateExternalSubtitleStream = ffProbeSubType.GetMethod("UpdateExternalSubtitleStream");
                    _updateExternalAudioStream = ffProbeSubType.GetMethod("UpdateExternalAudioStream");
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("SubtitleApi reflection init partial/failed: {0}", ex.Message);
            }
        }

        private List<MediaStream> GetExternalSubtitleStreams(BaseItem item, int startIndex,
            IDirectoryService directoryService, bool clearCache)
        {
            if (_subtitleResolver == null || _getExternalSubtitleStreams == null)
                return new List<MediaStream>();

            var namingOptions = _libraryManager.GetNamingOptions();
            var parameters = _getExternalSubtitleStreams.GetParameters();
            object[] args = parameters.Length == 5
                ? new object[] { item, startIndex, directoryService, namingOptions, clearCache }
                : new object[] { item, startIndex, directoryService, namingOptions };

            return (List<MediaStream>)_getExternalSubtitleStreams.Invoke(_subtitleResolver, args) ?? new List<MediaStream>();
        }

        private List<MediaStream> GetExternalAudioStreams(BaseItem item, int startIndex,
            IDirectoryService directoryService, bool clearCache)
        {
            if (!SupportsExternalAudio) return new List<MediaStream>();

            // Prefer Emby 4.9 built-in resolver if available
            if (_externalAudioResolver != null && _getExternalAudioStreams != null)
            {
                try
                {
                    var namingOptions = _libraryManager.GetNamingOptions();
                    var pCount = _getExternalAudioStreams.GetParameters().Length;
                    object[] args = pCount == 5
                        ? new object[] { item, startIndex, directoryService, namingOptions, clearCache }
                        : new object[] { item, startIndex, directoryService, namingOptions };
                    var resolved = (List<MediaStream>)_getExternalAudioStreams.Invoke(_externalAudioResolver, args);
                    if (resolved != null) return resolved;
                }
                catch (Exception ex)
                {
                    _logger.Debug("ExternalAudio native resolver fallback: {0}", ex.Message);
                }
            }

            // Clean filesystem fallback matching `<basename>*.<audioExt>` alongside media file
            var result = new List<MediaStream>();
            try
            {
                var folder = item.ContainingFolderPath;
                var baseName = item.FileNameWithoutExtension;
                if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(baseName)) return result;

                var files = directoryService.GetFiles(folder);
                int idx = startIndex;
                foreach (var f in files)
                {
                    var ext = Path.GetExtension(f.Name);
                    if (string.IsNullOrEmpty(ext) || !ExternalAudioExtensions.Contains(ext)) continue;

                    var nameWithoutExt = Path.GetFileNameWithoutExtension(f.Name);
                    if (!nameWithoutExt.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (nameWithoutExt.Length > baseName.Length && nameWithoutExt[baseName.Length] != '.') continue;

                    var langTag = ExtractLanguageTag(nameWithoutExt, baseName);
                    result.Add(new MediaStream
                    {
                        Type = MediaStreamType.Audio,
                        Index = idx++,
                        IsExternal = true,
                        Protocol = MediaProtocol.File,
                        Path = f.FullName,
                        Codec = ext.TrimStart('.').ToLowerInvariant(),
                        Language = langTag,
                        IsDefault = nameWithoutExt.IndexOf(".default", StringComparison.OrdinalIgnoreCase) >= 0,
                        IsForced = nameWithoutExt.IndexOf(".forced", StringComparison.OrdinalIgnoreCase) >= 0
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("ExternalAudio filesystem scan failed for {0}: {1}", item?.Path, ex.Message);
            }

            return result;
        }

        private static string ExtractLanguageTag(string fileNameWithoutExt, string baseName)
        {
            if (fileNameWithoutExt.Length <= baseName.Length + 1) return null;
            var suffix = fileNameWithoutExt.Substring(baseName.Length + 1);
            var tokens = suffix.Split(new[] { '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                if (token.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("forced", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (token.Length >= 2 && token.Length <= 5 && token.All(char.IsLetter))
                    return token.ToLowerInvariant();
            }
            return null;
        }

        private Task<bool> UpdateExternalSubtitleStream(BaseItem item, MediaStream subtitleStream,
            MetadataRefreshOptions options, CancellationToken cancellationToken)
        {
            if (_ffProbeSubtitleInfo == null || _updateExternalSubtitleStream == null)
                return Task.FromResult(false);

            var libraryOptions = _libraryManager.GetLibraryOptions(item);
            return (Task<bool>)_updateExternalSubtitleStream.Invoke(_ffProbeSubtitleInfo,
                new object[] { item, subtitleStream, options, libraryOptions, cancellationToken });
        }

        public MetadataRefreshOptions GetExternalSubtitleRefreshOptions() =>
            new MetadataRefreshOptions(new DirectoryService(_logger, _fileSystem))
            {
                EnableRemoteContentProbe = true,
                MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                ReplaceAllMetadata = false,
                ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                ReplaceAllImages = false,
                EnableThumbnailImageExtraction = false,
                EnableSubtitleDownloading = false
            };

        public bool HasExternalSubtitleOrAudioChanged(BaseItem item, IDirectoryService directoryService, bool clearCache)
        {
            var currentStreams = item.GetMediaStreams();
            var currentSubs = new HashSet<string>(_libraryManager.GetExternalSubtitleFiles(item.InternalId), StringComparer.Ordinal);
            var currentAudios = new HashSet<string>(
                currentStreams.Where(s => s.IsExternal && s.Type == MediaStreamType.Audio && !string.IsNullOrEmpty(s.Path))
                    .Select(s => s.Path),
                StringComparer.Ordinal);

            try
            {
                var newSubs = new HashSet<string>(
                    GetExternalSubtitleStreams(item, 0, directoryService, clearCache).Select(i => i.Path),
                    StringComparer.Ordinal);
                if (!currentSubs.SetEquals(newSubs)) return true;

                if (SupportsExternalAudio)
                {
                    var newAudios = new HashSet<string>(
                        GetExternalAudioStreams(item, 0, directoryService, clearCache).Select(i => i.Path),
                        StringComparer.Ordinal);
                    if (!currentAudios.SetEquals(newAudios)) return true;
                }
            }
            catch
            {
                // ignored
            }

            return false;
        }

        public async Task UpdateExternalSubtitlesAndAudio(BaseItem item, MetadataRefreshOptions refreshOptions,
            bool clearCache, bool persistMediaInfo, CancellationToken cancellationToken = default)
        {
            var directoryService = refreshOptions.DirectoryService;
            var scanAudio = SupportsExternalAudio;

            var currentStreams = item.GetMediaStreams()
                .FindAll(i => !(i.IsExternal && i.Protocol == MediaProtocol.File &&
                                (i.Type == MediaStreamType.Subtitle || (scanAudio && i.Type == MediaStreamType.Audio))));

            var startIndex = currentStreams.Count == 0 ? 0 : currentStreams.Max(i => i.Index) + 1;

            var externalSubs = GetExternalSubtitleStreams(item, startIndex, directoryService, clearCache);
            foreach (var sub in externalSubs)
            {
                var ext = Path.GetExtension(sub.Path);
                if (!string.IsNullOrEmpty(ext) && ProbeSubExtensions.Contains(ext))
                {
                    var ok = await UpdateExternalSubtitleStream(item, sub, refreshOptions, cancellationToken).ConfigureAwait(false);
                    if (!ok) _logger.Warn("No probe result for external subtitle: {0}", sub.Path);
                }
                _logger.Info("ExternalSubtitle - Subtitle Processed: {0}", sub.Path);
            }
            currentStreams.AddRange(externalSubs);

            if (scanAudio)
            {
                var audioStartIndex = currentStreams.Count == 0 ? 0 : currentStreams.Max(i => i.Index) + 1;
                var externalAudios = GetExternalAudioStreams(item, audioStartIndex, directoryService, clearCache);
                foreach (var audio in externalAudios)
                {
                    if (_ffProbeSubtitleInfo != null && _updateExternalAudioStream != null)
                    {
                        try
                        {
                            var libraryOptions = _libraryManager.GetLibraryOptions(item);
                            await ((Task<bool>)_updateExternalAudioStream.Invoke(_ffProbeSubtitleInfo,
                                new object[] { item, audio, refreshOptions, libraryOptions, cancellationToken })).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.Debug("ExternalAudio probe skipped for {0}: {1}", audio.Path, ex.Message);
                        }
                    }
                    _logger.Info("ExternalAudio - Audio Track Processed: {0}", audio.Path);
                }
                currentStreams.AddRange(externalAudios);
            }

            _itemRepository.SaveMediaStreams(item.InternalId, currentStreams, cancellationToken);

            if (persistMediaInfo && Plugin.LibraryApi.IsLibraryInScope(item))
            {
                _ = Plugin.MediaInfoApi.SerializeMediaInfo(item.InternalId, directoryService, true,
                    "External Subtitle/Audio Update").ConfigureAwait(false);
            }
        }
    }
}
