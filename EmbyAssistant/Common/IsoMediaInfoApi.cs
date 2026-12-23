using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EmbyAssistant.Common
{
    public class CustomBinaryCapabilities
    {
        public string BinaryPath { get; set; }
        public bool IsAvailable { get; set; }
        public bool SupportsBluray { get; set; }
        public bool SupportsSmb { get; set; }
        public bool SupportsChromaprint { get; set; }
        public bool SupportsVulkanLibplacebo { get; set; }
        public bool UsesRffmpegBackend { get; set; }
    }

    /// <summary>
    /// Handles custom static ffprobe/ffmpeg discovery & self-testing (including rffmpeg distributed backend),
    /// Blu-ray/DVD ISO & BDMV MediaInfo probing, MPLS language/chapter/DV-P7 enrichment, and HDR Vivid recognition.
    /// </summary>
    public class IsoMediaInfoApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly IApplicationPaths _applicationPaths;

        public CustomBinaryCapabilities FfprobeCaps { get; private set; } = new CustomBinaryCapabilities();
        public CustomBinaryCapabilities FfmpegCaps { get; private set; } = new CustomBinaryCapabilities();

        public IsoMediaInfoApi(ILibraryManager libraryManager, IItemRepository itemRepository, IApplicationPaths applicationPaths)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _applicationPaths = applicationPaths;
        }

        public static bool IsIsoOrBdmvPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            if (path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".iso.strm", StringComparison.OrdinalIgnoreCase) ||
                path.IndexOf(".iso.", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (Directory.Exists(path) &&
                (Directory.Exists(Path.Combine(path, "BDMV")) || Directory.Exists(Path.Combine(path, "VIDEO_TS"))))
            {
                return true;
            }

            return path.IndexOf("BDMV", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf("VIDEO_TS", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsDvdPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (Directory.Exists(path) && Directory.Exists(Path.Combine(path, "VIDEO_TS"))) return true;
            return path.IndexOf("VIDEO_TS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf("DVD", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool HasHdrVividNameHint(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var name = Path.GetFileName(path);
            return name.IndexOf("HDRVivid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("HDR Vivid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("HDR.Vivid", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public string ResolveCustomBinaryPath(string configuredPath, string binaryBaseName)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
                return configuredPath;

            var ext = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : string.Empty;
            var candidate = Path.Combine(_applicationPaths.ConfigurationDirectoryPath, "bin", binaryBaseName + ext);
            return File.Exists(candidate) ? candidate : null;
        }

        public async Task RefreshBinaryCapabilitiesAsync(CancellationToken cancellationToken = default)
        {
            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var ffprobePath = ResolveCustomBinaryPath(opts.CustomFfprobePath, "ffprobe");
            var ffmpegPath = ResolveCustomBinaryPath(opts.CustomFfmpegPath, "ffmpeg");

            FfprobeCaps = await ProbeBinaryCapabilitiesAsync(ffprobePath, isFfmpeg: false, cancellationToken).ConfigureAwait(false);
            FfmpegCaps = await ProbeBinaryCapabilitiesAsync(ffmpegPath, isFfmpeg: true, cancellationToken).ConfigureAwait(false);
        }

        private async Task<CustomBinaryCapabilities> ProbeBinaryCapabilitiesAsync(string path, bool isFfmpeg, CancellationToken ct)
        {
            var caps = new CustomBinaryCapabilities { BinaryPath = path };
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return caps;

            try
            {
                var (code, stdout, stderr) = await RunProcessAsync(path, "-version", 15000, ct).ConfigureAwait(false);
                var combined = (stdout ?? string.Empty) + "\n" + (stderr ?? string.Empty);

                caps.IsAvailable = code == 0;
                caps.SupportsBluray = combined.IndexOf("--enable-libbluray", StringComparison.OrdinalIgnoreCase) >= 0;
                caps.SupportsSmb = combined.IndexOf("--enable-libsmbclient", StringComparison.OrdinalIgnoreCase) >= 0;
                caps.SupportsChromaprint = combined.IndexOf("--enable-chromaprint", StringComparison.OrdinalIgnoreCase) >= 0;
                caps.UsesRffmpegBackend = combined.IndexOf("rffmpeg", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isFfmpeg && caps.IsAvailable &&
                    combined.IndexOf("--enable-vulkan", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    combined.IndexOf("--enable-libplacebo", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var testArgs = "-init_hw_device vulkan=vulkan -filter_hw_device vulkan -f lavfi -i color=c=black:s=16x16:d=1 -vf \"libplacebo\" -f null -";
                    var (vCode, _, _) = await RunProcessAsync(path, testArgs, 20000, ct).ConfigureAwait(false);
                    caps.SupportsVulkanLibplacebo = vCode == 0;
                }

                var label = isFfmpeg ? "ffmpeg" : "ffprobe";
                _logger.Info("Custom {0} self-test ({1}): available={2}, bluray={3}, smb={4}, chromaprint={5}, vulkan+libplacebo={6}, rffmpeg={7}",
                    label, path, caps.IsAvailable, caps.SupportsBluray, caps.SupportsSmb,
                    caps.SupportsChromaprint, caps.SupportsVulkanLibplacebo, caps.UsesRffmpegBackend);
            }
            catch (Exception ex)
            {
                _logger.Warn("Custom binary self-test failed for {0}: {1}", path, ex.Message);
            }

            return caps;
        }

        public async Task<bool> ExtractIsoMediaInfoAsync(BaseItem item, string resolvedPath,
            IDirectoryService directoryService, CancellationToken cancellationToken)
        {
            if (item == null || string.IsNullOrWhiteSpace(resolvedPath)) return false;

            var ffprobePath = FfprobeCaps.IsAvailable
                ? FfprobeCaps.BinaryPath
                : ResolveCustomBinaryPath(Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.CustomFfprobePath, "ffprobe");

            if (string.IsNullOrEmpty(ffprobePath))
            {
                _logger.Warn("IsoMediaInfo - Custom ffprobe not configured; skipping ISO extraction for: {0}", resolvedPath);
                return false;
            }

            var isDvd = IsDvdPath(resolvedPath);
            var inputArg = BuildIsoFfprobeInput(resolvedPath, isDvd);
            var timeoutMs = Math.Max(600000, Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.MediaInfoExtractionTimeoutMs);

            var args = $"-v quiet -print_format json -show_format -show_streams -show_chapters \"{inputArg}\"";
            var (exitCode, stdout, stderr) = await RunProcessAsync(ffprobePath, args, timeoutMs, cancellationToken).ConfigureAwait(false);

            // Auto fallback: if bluray failed, retry as DVD / raw input
            if (exitCode != 0 && !isDvd && inputArg.StartsWith("bluray:", StringComparison.OrdinalIgnoreCase))
            {
                _logger.Debug("IsoMediaInfo - bluray probe failed, retrying as raw/DVD ISO: {0}", resolvedPath);
                args = $"-v quiet -print_format json -show_format -show_streams -show_chapters \"{resolvedPath}\"";
                (exitCode, stdout, stderr) = await RunProcessAsync(ffprobePath, args, timeoutMs, cancellationToken).ConfigureAwait(false);
            }

            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                _logger.Warn("IsoMediaInfo - ffprobe exited with {0} for {1}: {2}", exitCode, resolvedPath, stderr);
                return false;
            }

            try
            {
                var (streams, chapters, runtimeTicks, size, bitrate, container) = ParseFfprobeJson(stdout, HasHdrVividNameHint(item.Path));

                // Enrich with MPLS languages, chapters, and Dolby Vision Profile 7 Dual-Layer info when BDMV folder is accessible
                if (Directory.Exists(resolvedPath))
                {
                    var mpls = MplsParser.ParseMainPlaylistFromBdmvFolder(resolvedPath);
                    if (mpls != null)
                    {
                        EnrichWithMpls(streams, chapters, mpls);
                    }
                }

                if (streams.Count == 0) return false;

                _itemRepository.SaveMediaStreams(item.InternalId, streams, cancellationToken);
                if (chapters.Count > 0)
                {
                    _itemRepository.SaveChapters(item.InternalId, true, chapters);
                }

                item.RunTimeTicks = runtimeTicks > 0 ? runtimeTicks : item.RunTimeTicks;
                item.Size = size > 0 ? size : (File.Exists(resolvedPath) ? new FileInfo(resolvedPath).Length : item.Size);
                item.TotalBitrate = bitrate > 0 ? bitrate : item.TotalBitrate;
                item.Container = container ?? (isDvd ? "dvd" : "bluray");

                var primaryVideo = streams.Where(s => s.Type == MediaStreamType.Video && s.Width.HasValue && s.Height.HasValue)
                    .OrderByDescending(s => (long)s.Width.Value * s.Height.Value)
                    .FirstOrDefault();
                if (primaryVideo != null)
                {
                    item.Width = primaryVideo.Width.Value;
                    item.Height = primaryVideo.Height.Value;
                }

                _libraryManager.UpdateItems(new List<BaseItem> { item }, null,
                    ItemUpdateType.MetadataImport, false, false, null, cancellationToken);

                _logger.Info("IsoMediaInfo - Extracted {0} streams & {1} chapters for: {2}", streams.Count, chapters.Count, item.Path);
                return true;
            }
            catch (Exception ex)
            {
                _logger.Error("IsoMediaInfo - Parse failed for {0}: {1}", resolvedPath, ex.Message);
                return false;
            }
        }

        public static string BuildIsoFfprobeInput(string path, bool isDvd)
        {
            if (isDvd) return path;
            if (path.StartsWith("bluray:", StringComparison.OrdinalIgnoreCase)) return path;
            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
            {
                return "bluray:" + path;
            }
            return "bluray:" + path;
        }

        public static (List<MediaStream> Streams, List<ChapterInfo> Chapters, long RuntimeTicks, long Size, int Bitrate, string Container)
            ParseFfprobeJson(string json, bool hdrVividHint = false)
        {
            var streams = new List<MediaStream>();
            var chapters = new List<ChapterInfo>();
            long runtimeTicks = 0;
            long size = 0;
            int bitrate = 0;
            string container = null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("format", out var fmt))
            {
                if (fmt.TryGetProperty("duration", out var durProp) &&
                    double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var durSec))
                {
                    runtimeTicks = (long)(durSec * TimeSpan.TicksPerSecond);
                }
                if (fmt.TryGetProperty("size", out var szProp) && long.TryParse(szProp.GetString(), out var sz))
                    size = sz;
                if (fmt.TryGetProperty("bit_rate", out var brProp) && int.TryParse(brProp.GetString(), out var br))
                    bitrate = br;
                if (fmt.TryGetProperty("format_name", out var fnProp))
                    container = fnProp.GetString()?.Split(',').FirstOrDefault();
            }

            if (root.TryGetProperty("streams", out var streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var s in streamsEl.EnumerateArray())
                {
                    var codecType = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                    var type = codecType switch
                    {
                        "video" => MediaStreamType.Video,
                        "audio" => MediaStreamType.Audio,
                        "subtitle" => MediaStreamType.Subtitle,
                        _ => MediaStreamType.Data
                    };
                    if (type == MediaStreamType.Data) continue;

                    var ms = new MediaStream
                    {
                        Index = s.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var iv) ? iv : idx,
                        Type = type,
                        Codec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null,
                        Profile = s.TryGetProperty("profile", out var pf) ? pf.GetString() : null,
                        PixelFormat = s.TryGetProperty("pix_fmt", out var px) ? px.GetString() : null,
                        ColorSpace = s.TryGetProperty("color_space", out var cs) ? cs.GetString() : null,
                        ColorTransfer = s.TryGetProperty("color_transfer", out var ctr) ? ctr.GetString() : null,
                        ColorPrimaries = s.TryGetProperty("color_primaries", out var cp) ? cp.GetString() : null
                    };

                    if (s.TryGetProperty("width", out var w) && w.TryGetInt32(out var wv)) ms.Width = wv;
                    if (s.TryGetProperty("height", out var h) && h.TryGetInt32(out var hv)) ms.Height = hv;
                    if (s.TryGetProperty("channels", out var ch) && ch.TryGetInt32(out var chv)) ms.Channels = chv;
                    if (s.TryGetProperty("channel_layout", out var cl)) ms.ChannelLayout = cl.GetString();
                    if (s.TryGetProperty("sample_rate", out var sr) && int.TryParse(sr.GetString(), out var srv)) ms.SampleRate = srv;
                    if (s.TryGetProperty("bit_rate", out var sbr) && int.TryParse(sbr.GetString(), out var sbrv)) ms.BitRate = sbrv;

                    if (s.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
                    {
                        if (tags.TryGetProperty("language", out var lg)) ms.Language = lg.GetString();
                        if (tags.TryGetProperty("title", out var tt)) ms.Title = tt.GetString();
                    }

                    // Detect Dolby Vision (side_data_list) and HDR Vivid
                    if (type == MediaStreamType.Video)
                    {
                        bool isDv = false;
                        int dvProfile = -1;
                        if (s.TryGetProperty("side_data_list", out var sdl) && sdl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var sd in sdl.EnumerateArray())
                            {
                                var sdType = sd.TryGetProperty("side_data_type", out var sdt) ? sdt.GetString() : string.Empty;
                                if (sdType != null && sdType.IndexOf("DOVI", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    isDv = true;
                                    if (sd.TryGetProperty("dv_profile", out var dvp) && dvp.TryGetInt32(out var p))
                                        dvProfile = p;
                                }
                            }
                        }

                        if (isDv)
                        {
                            ms.ExtendedVideoType = ExtendedVideoTypes.DolbyVision;
                            ms.Title = dvProfile >= 0 ? $"Dolby Vision Profile {dvProfile}" : ms.Title;
                        }
                        else if (hdrVividHint)
                        {
                            ms.ExtendedVideoType = ExtendedVideoTypes.Hdr10;
                            ms.Title = string.IsNullOrEmpty(ms.Title) ? "HDR Vivid" : ms.Title;
                        }
                        else if (string.Equals(ms.ColorTransfer, "smpte2084", StringComparison.OrdinalIgnoreCase))
                        {
                            ms.ExtendedVideoType = ExtendedVideoTypes.Hdr10;
                        }
                        else if (string.Equals(ms.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase))
                        {
                            ms.ExtendedVideoType = ExtendedVideoTypes.HyperLogGamma;
                        }
                    }

                    streams.Add(ms);
                    idx++;
                }
            }

            if (root.TryGetProperty("chapters", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
            {
                int ci = 0;
                foreach (var c in chEl.EnumerateArray())
                {
                    if (c.TryGetProperty("start_time", out var st) &&
                        double.TryParse(st.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var stSec))
                    {
                        string title = $"Chapter {ci + 1}";
                        if (c.TryGetProperty("tags", out var ctags) && ctags.TryGetProperty("title", out var ctTitle) &&
                            !string.IsNullOrWhiteSpace(ctTitle.GetString()))
                        {
                            title = ctTitle.GetString();
                        }

                        chapters.Add(new ChapterInfo
                        {
                            ChapterIndex = ci++,
                            Name = title,
                            MarkerType = MarkerType.Chapter,
                            StartPositionTicks = (long)(stSec * TimeSpan.TicksPerSecond)
                        });
                    }
                }
            }

            return (streams, chapters, runtimeTicks, size, bitrate, container);
        }

        public static void EnrichWithMpls(List<MediaStream> streams, List<ChapterInfo> chapters, MplsParseResult mpls)
        {
            if (mpls == null) return;

            var mplsAudios = mpls.Streams.Where(s => s.MediaStreamType == MediaStreamType.Audio).ToList();
            var probedAudios = streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
            for (int i = 0; i < Math.Min(mplsAudios.Count, probedAudios.Count); i++)
            {
                if (string.IsNullOrEmpty(probedAudios[i].Language) && !string.IsNullOrEmpty(mplsAudios[i].Language))
                    probedAudios[i].Language = mplsAudios[i].Language;
            }

            var mplsSubs = mpls.Streams.Where(s => s.MediaStreamType == MediaStreamType.Subtitle).ToList();
            var probedSubs = streams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
            for (int i = 0; i < Math.Min(mplsSubs.Count, probedSubs.Count); i++)
            {
                if (string.IsNullOrEmpty(probedSubs[i].Language) && !string.IsNullOrEmpty(mplsSubs[i].Language))
                    probedSubs[i].Language = mplsSubs[i].Language;
            }

            if (mpls.HasDolbyVisionProfile7DualLayer)
            {
                var mainVideo = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                if (mainVideo != null)
                {
                    mainVideo.ExtendedVideoType = ExtendedVideoTypes.DolbyVision;
                    mainVideo.ExtendedVideoSubType = ExtendedVideoSubTypes.DoviProfile76;
                    if (string.IsNullOrEmpty(mainVideo.Title))
                        mainVideo.Title = "Dolby Vision Profile 7 (Dual Layer FEL/MEL)";
                }
            }

            if (chapters.Count == 0 && mpls.Chapters.Count > 0)
            {
                chapters.AddRange(mpls.Chapters);
            }
        }

        public static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
            string fileName, string arguments, int timeoutMs, CancellationToken cancellationToken)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = psi };
            process.Start();

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);

            var waitTask = Task.Run(() => process.WaitForExit(), timeoutCts.Token);
            var completed = await Task.WhenAny(waitTask, Task.Delay(timeoutMs, cancellationToken)).ConfigureAwait(false);

            if (completed != waitTask)
            {
                try { process.Kill(); } catch { }
                return (-1, string.Empty, $"Process timed out after {timeoutMs}ms");
            }

            return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
    }
}
