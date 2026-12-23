using EmbyAssistant.Options;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static EmbyAssistant.Options.MediaInfoExtractOptions;

namespace EmbyAssistant.Common
{
    /// <summary>
    /// Handles video image capture post-processing:
    /// 1) Optimal aspect ratio cropping/scaling (16:9 landscape / 2:3 portrait / forced portrait).
    /// 2) Auto-generating 16:9 Fanart backdrop for Movies & HomeVideos.
    /// 3) Custom ffmpeg Vulkan+libplacebo tonemapping for Dolby Vision Profile 5 (fixes green tint)
    ///    and ISO video/chapter image extraction.
    /// </summary>
    public class ImagePostProcessor
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;

        public ImagePostProcessor(ILibraryManager libraryManager, IProviderManager providerManager, IFileSystem fileSystem)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _fileSystem = fileSystem;
        }

        public static bool IsDolbyVisionProfile5(BaseItem item)
        {
            var videoStream = item?.GetMediaStreams()?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (videoStream == null) return false;

            if (videoStream.ExtendedVideoType == ExtendedVideoTypes.DolbyVision ||
                (videoStream.VideoRange?.IndexOf("Dolby", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                if (videoStream.Title?.IndexOf("Profile 5", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    videoStream.ExtendedVideoSubTypeDescription?.IndexOf("5", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    string.IsNullOrEmpty(videoStream.ColorTransfer))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Builds an FFmpeg video filter expression that enforces target aspect ratio (16:9 or 2:3) by center-cropping.
        /// </summary>
        public static string BuildAspectRatioCropFilter(double targetAspectRatio)
        {
            // Center-crop to exact target aspect ratio without stretching
            var ratioStr = targetAspectRatio.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
            return $"crop='if(gt(a,{ratioStr}),ih*{ratioStr},iw)':'if(gt(a,{ratioStr}),ih,iw/{ratioStr})'";
        }

        /// <summary>
        /// Computes optimal target aspect ratio (16:9 for landscape, 2:3 for portrait or forced portrait).
        /// </summary>
        public static double? ResolveTargetAspectRatio(int width, int height, ImagePostProcessOption mode, bool isBackdrop)
        {
            if (mode == ImagePostProcessOption.None || width <= 0 || height <= 0) return null;

            double currentRatio = (double)width / height;
            if (isBackdrop)
            {
                const double target169 = 16.0 / 9.0;
                return Math.Abs(currentRatio - target169) > 0.04 ? target169 : (double?)null;
            }

            if (mode == ImagePostProcessOption.ForcePortrait)
            {
                const double target23 = 2.0 / 3.0;
                return Math.Abs(currentRatio - target23) > 0.04 ? target23 : (double?)null;
            }

            // OptimalAspect / OptimalAspectWithFanart:
            // Landscape (> 1.0) snaps to 16:9 (e.g. 21:9 cinema -> 16:9); Portrait (< 1.0) snaps to 2:3
            if (currentRatio >= 1.0)
            {
                const double target169 = 16.0 / 9.0;
                return Math.Abs(currentRatio - target169) > 0.04 ? target169 : (double?)null;
            }
            else
            {
                const double target23 = 2.0 / 3.0;
                return Math.Abs(currentRatio - target23) > 0.04 ? target23 : (double?)null;
            }
        }

        public static string BuildCustomCaptureFfmpegArgs(string inputPath, TimeSpan position, string outputPath,
            bool useVulkanLibplacebo, bool isBlurayIso, double? targetAspectRatio)
        {
            var posStr = position.ToString(@"hh\:mm\:ss\.fff");
            var resolvedInput = isBlurayIso ? IsoMediaInfoApi.BuildIsoFfprobeInput(inputPath, false) : inputPath;

            var filters = new System.Collections.Generic.List<string>();
            if (useVulkanLibplacebo)
            {
                filters.Add("libplacebo=tonemapping=auto:colorspace=bt709:color_primaries=bt709:color_trc=bt709:format=yuv420p");
            }
            if (targetAspectRatio.HasValue)
            {
                filters.Add(BuildAspectRatioCropFilter(targetAspectRatio.Value));
            }

            var hwPrefix = useVulkanLibplacebo ? "-init_hw_device vulkan=vulkan -filter_hw_device vulkan " : string.Empty;
            var vfArg = filters.Count > 0 ? $"-vf \"{string.Join(",", filters)}\" " : string.Empty;

            return $"{hwPrefix}-ss {posStr} -i \"{resolvedInput}\" -frames:v 1 {vfArg}-q:v 2 -y \"{outputPath}\"";
        }

        public async Task PostProcessVideoImagesAsync(Video video, string resolvedMediaPath,
            IDirectoryService directoryService, CancellationToken cancellationToken)
        {
            var opts = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var ffmpegCaps = Plugin.IsoMediaInfoApi.FfmpegCaps;
            var ffmpegPath = ffmpegCaps.IsAvailable
                ? ffmpegCaps.BinaryPath
                : Plugin.IsoMediaInfoApi.ResolveCustomBinaryPath(opts.CustomFfmpegPath, "ffmpeg");

            var isIso = IsoMediaInfoApi.IsIsoOrBdmvPath(resolvedMediaPath);
            var isDvP5 = IsDolbyVisionProfile5(video);
            var timeoutMs = (int)(60000 * Math.Max(1.0, opts.ImageExtractionTimeoutMultiplier));

            // 1) If DV P5 or ISO and custom ffmpeg is available, re-capture Primary cleanly via custom ffmpeg
            if (!string.IsNullOrEmpty(ffmpegPath) &&
                ((isDvP5 && ffmpegCaps.SupportsVulkanLibplacebo) || (isIso && ffmpegCaps.SupportsBluray)) &&
                video.RunTimeTicks.HasValue && video.RunTimeTicks.Value > 0)
            {
                var posTicks = (long)(video.RunTimeTicks.Value * (opts.ImageCapturePosition / 100.0));
                var tempOut = Path.Combine(Plugin.Instance.ApplicationPaths.TempDirectory, $"ea_cap_{Guid.NewGuid():N}.jpg");
                var targetRatio = ResolveTargetAspectRatio(video.Width > 0 ? video.Width : 1920, video.Height > 0 ? video.Height : 1080,
                    opts.ImagePostProcessMode, isBackdrop: false);

                var args = BuildCustomCaptureFfmpegArgs(resolvedMediaPath, TimeSpan.FromTicks(posTicks), tempOut,
                    useVulkanLibplacebo: isDvP5 && ffmpegCaps.SupportsVulkanLibplacebo,
                    isBlurayIso: isIso && !IsoMediaInfoApi.IsDvdPath(resolvedMediaPath),
                    targetAspectRatio: targetRatio);

                var (code, _, err) = await IsoMediaInfoApi.RunProcessAsync(ffmpegPath, args, timeoutMs, cancellationToken).ConfigureAwait(false);
                if (code == 0 && File.Exists(tempOut))
                {
                    var libOpts = _libraryManager.GetLibraryOptions(video);
                    await _providerManager.SaveImage(video, libOpts, tempOut, ImageType.Primary, null, Array.Empty<long>(),
                        directoryService, false, cancellationToken).ConfigureAwait(false);
                    _logger.Info("ImagePostProcessor - Custom ffmpeg captured Primary for {0} (DV5={1}, ISO={2})", video.Name, isDvP5, isIso);
                }
                else
                {
                    _logger.Debug("ImagePostProcessor - Custom ffmpeg capture exited {0}: {1}", code, err);
                }
            }

            if (opts.ImagePostProcessMode == ImagePostProcessOption.None || string.IsNullOrEmpty(ffmpegPath))
                return;

            // 2) Aspect ratio post-processing on existing Primary image
            var primary = video.GetImageInfo(ImageType.Primary, 0);
            if (primary != null && _fileSystem.FileExists(primary.Path) && primary.Width > 0 && primary.Height > 0)
            {
                var targetRatio = ResolveTargetAspectRatio(primary.Width, primary.Height, opts.ImagePostProcessMode, isBackdrop: false);
                if (targetRatio.HasValue)
                {
                    var croppedTemp = Path.Combine(Plugin.Instance.ApplicationPaths.TempDirectory, $"ea_crop_{Guid.NewGuid():N}.jpg");
                    var vf = BuildAspectRatioCropFilter(targetRatio.Value);
                    var (code, _, _) = await IsoMediaInfoApi.RunProcessAsync(
                        ffmpegPath, $"-i \"{primary.Path}\" -vf \"{vf}\" -q:v 2 -y \"{croppedTemp}\"", 30000, cancellationToken).ConfigureAwait(false);
                    if (code == 0 && File.Exists(croppedTemp))
                    {
                        var libOpts = _libraryManager.GetLibraryOptions(video);
                        await _providerManager.SaveImage(video, libOpts, croppedTemp, ImageType.Primary, null, Array.Empty<long>(),
                            directoryService, false, cancellationToken).ConfigureAwait(false);
                    }
                }

                // 3) Auto-generate 16:9 Fanart backdrop for Movies & non-Episode Videos
                if (opts.ImagePostProcessMode == ImagePostProcessOption.OptimalAspectWithFanart &&
                    !(video is Episode) && !video.HasImage(ImageType.Backdrop))
                {
                    var fanartTemp = Path.Combine(Plugin.Instance.ApplicationPaths.TempDirectory, $"ea_fanart_{Guid.NewGuid():N}.jpg");
                    var vf = BuildAspectRatioCropFilter(16.0 / 9.0);
                    var (code, _, _) = await IsoMediaInfoApi.RunProcessAsync(
                        ffmpegPath, $"-i \"{primary.Path}\" -vf \"{vf}\" -q:v 2 -y \"{fanartTemp}\"", 30000, cancellationToken).ConfigureAwait(false);
                    if (code == 0 && File.Exists(fanartTemp))
                    {
                        var libOpts = _libraryManager.GetLibraryOptions(video);
                        await _providerManager.SaveImage(video, libOpts, fanartTemp, ImageType.Backdrop, null, Array.Empty<long>(),
                            directoryService, false, cancellationToken).ConfigureAwait(false);
                        _logger.Info("ImagePostProcessor - Generated 16:9 Fanart backdrop for: {0}", video.Name);
                    }
                }
            }
        }
    }
}
