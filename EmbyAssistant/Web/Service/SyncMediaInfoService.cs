using EmbyAssistant.Common;
using EmbyAssistant.Web.Api;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Options.MediaInfoExtractOptions;

namespace EmbyAssistant.Web.Service
{
    /// <summary>
    /// Distributed MediaInfo Extraction Centralized Sync Endpoint: POST /Items/SyncMediaInfo?Id=...&amp;Path=...
    /// Strictly implements all 7 rules of the Distributed Extract specification.
    /// </summary>
    public class SyncMediaInfoService : BaseApiService
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IFileSystem _fileSystem;
        private readonly IHttpResultFactory _resultFactory;

        public SyncMediaInfoService(ILibraryManager libraryManager, IJsonSerializer jsonSerializer,
            IFileSystem fileSystem, IHttpResultFactory resultFactory)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _jsonSerializer = jsonSerializer;
            _fileSystem = fileSystem;
            _resultFactory = resultFactory;
        }

        public async Task<object> Post(SyncMediaInfoRequest request)
        {
            if (!Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableDistributedExtract)
                throw new ResourceNotFoundException("Distributed MediaInfo extraction API is disabled.");

            var item = ResolveTargetItem(request.Id, request.Path);
            if (item == null || !(item is Video || item is Audio))
            {
                throw new ArgumentException("Target item not found or is neither Video nor Audio.");
            }

            string body = string.Empty;
            if (request.RequestStream != null)
            {
                using var reader = new StreamReader(request.RequestStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
                body = (await reader.ReadToEndAsync().ConfigureAwait(false))?.Trim() ?? string.Empty;
            }

            // Rule 3: Local-first — if item already has MediaInfo, return sanitized JSON directly
            if (Plugin.LibraryApi.HasMediaInfo(item))
            {
                var existingPayload = await Plugin.MediaInfoApi.BuildMediaInfoPayloadAsync(item, sanitizeForDistributed: true).ConfigureAwait(false);
                return BuildJsonResponse(existingPayload);
            }

            var ds = new DirectoryService(_logger, _fileSystem);

            // Rule 2: POST body contains JSON -> sanitize (strip ext subtitles & intro/credits) and restore
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    var incoming = _jsonSerializer.DeserializeFromString<List<MediaInfoApi.MediaSourceWithChapters>>(body);
                    MediaInfoApi.SanitizeDistributedPayload(incoming);
                    var first = incoming?.FirstOrDefault();

                    // Rule 5: Must have both Size > 0 and RunTimeTicks > 0
                    if (first?.MediaSourceInfo != null &&
                        first.MediaSourceInfo.Size.GetValueOrDefault() > 0 &&
                        first.MediaSourceInfo.RunTimeTicks.GetValueOrDefault() > 0)
                    {
                        var restored = await Plugin.MediaInfoApi.ApplyMediaInfoPayloadAsync(
                            item, first, ds, "SyncMediaInfo Restore", ignoreFileChange: true, restoreChapters: true).ConfigureAwait(false);

                        if (restored)
                        {
                            var outPayload = await Plugin.MediaInfoApi.BuildMediaInfoPayloadAsync(item, sanitizeForDistributed: true).ConfigureAwait(false);
                            return BuildJsonResponse(outPayload);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn("SyncMediaInfo - Failed to parse/restore incoming JSON for {0}: {1}", item.Path, ex.Message);
                }

                return BuildJsonResponse(new List<MediaInfoApi.MediaSourceWithChapters>());
            }

            // Rule 6: Restore-only mode must not perform real extraction
            var restoreOnly = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode ==
                              PersistMediaInfoOption.Restore.ToString();
            if (restoreOnly)
            {
                return BuildJsonResponse(new List<MediaInfoApi.MediaSourceWithChapters>());
            }

            // Rule 1 & Rule 7: Perform real extraction (skip video image capture, keep audio embedded cover)
            await Plugin.LibraryApi.OrchestrateMediaInfoProcessAsync(item, "SyncMediaInfo Extract", CancellationToken.None, skipImageCapture: true).ConfigureAwait(false);

            var refreshed = _libraryManager.GetItemById(item.InternalId);
            if (refreshed != null && Plugin.LibraryApi.HasMediaInfo(refreshed))
            {
                var extractedPayload = await Plugin.MediaInfoApi.BuildMediaInfoPayloadAsync(refreshed, sanitizeForDistributed: true).ConfigureAwait(false);
                return BuildJsonResponse(extractedPayload);
            }

            return BuildJsonResponse(new List<MediaInfoApi.MediaSourceWithChapters>());
        }

        private BaseItem ResolveTargetItem(string id, string path)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                var byId = _libraryManager.GetItemById(id.Trim());
                if (byId != null) return byId;
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                var decoded = Uri.UnescapeDataString(path);
                return _libraryManager.FindByPath(decoded, isFolder: false);
            }

            return null;
        }

        private object BuildJsonResponse(List<MediaInfoApi.MediaSourceWithChapters> payload)
        {
            var json = _jsonSerializer.SerializeToString(payload ?? new List<MediaInfoApi.MediaSourceWithChapters>());
            return _resultFactory.GetResult(json.AsSpan(), "application/json; charset=utf-8");
        }
    }
}
