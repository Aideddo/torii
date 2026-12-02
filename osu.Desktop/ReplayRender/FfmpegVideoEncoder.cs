#nullable enable

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;
using osu.Framework.Extensions;
using osu.Framework.Logging;
using osu.Game.Overlays.ReplayRender;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace osu.Desktop.ReplayRender
{
    /// <summary>
    /// High-throughput FFmpeg encoder pipeline with async producer/consumer decoupling,
    /// pooled frame buffers (zero GC allocation per frame), subframe motion-blur accumulation,
    /// and automatic GPU hardware H.264 acceleration (NVENC / AMD AMF / Intel QSV / Linux VAAPI / macOS VideoToolbox -> fast libx264).
    /// </summary>
    public sealed class FfmpegVideoEncoder : IDisposable
    {
        public readonly record struct QualifiedGpuProfile(string Encoder, string Tier, long ProbeMs);

        private sealed record GpuCandidate(
            string Encoder,
            string Tier,
            Func<bool> IsSupportedOnCurrentOs,
            Func<string?>? ResolveInitHwArgs,
            string? VideoFilter,
            bool OutputsHardwareSurface,
            Func<BitrateBudget, int, int, string, int, int, string> BuildArgs);

        private const string cpu_bt709_vf = "scale=out_color_matrix=bt709:out_range=tv:flags=fast_bilinear+accurate_rnd,setsar=1:1,format=yuv420p";
        private const string amf_vpp_bt709_vf = "hwupload,vpp_amf=format=nv12:color_profile=bt709:in_color_range=full:out_color_range=studio:reset_sar=true";
        private const string vaapi_bt709_vf = "scale=out_color_matrix=bt709:out_range=tv:flags=fast_bilinear+accurate_rnd,setsar=1:1,format=nv12,hwupload";

        private static bool isNonMacDesktop() => !OperatingSystem.IsMacOS();

        private static string? resolveVaapiDevicePath()
        {
            if (!OperatingSystem.IsLinux())
                return null;

            string? envDev = Environment.GetEnvironmentVariable("TORII_VAAPI_DEVICE");
            if (!string.IsNullOrWhiteSpace(envDev) && File.Exists(envDev))
                return envDev;

            const string defaultRenderNode = "/dev/dri/renderD128";
            if (File.Exists(defaultRenderNode))
                return defaultRenderNode;

            try
            {
                if (Directory.Exists("/dev/dri"))
                {
                    string[] nodes = Directory.GetFiles("/dev/dri", "renderD*");
                    Array.Sort(nodes, StringComparer.Ordinal);
                    if (nodes.Length > 0)
                        return nodes[0];
                }
            }
            catch
            {
            }

            return null;
        }

        private static readonly GpuCandidate[] gpu_candidates =
        {
            // macOS Apple Silicon / Intel VideoToolbox hardware H.264
            new("h264_videotoolbox", "videotoolbox-hw", OperatingSystem.IsMacOS, null, null, false, (b, _, gop, level, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_videotoolbox -allow_sw 0 -realtime 0 -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -level:v {level} -g {gop}")),
            new("h264_videotoolbox", "videotoolbox-compat", OperatingSystem.IsMacOS, null, null, false, (b, _, gop, _, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_videotoolbox -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -g {gop}")),

            // NVIDIA NVENC tiers (low-stall fast/HQ transcoding -> legacy compat)
            new("h264_nvenc", "nvenc-hq-fast", isNonMacDesktop, null, null, false, (b, cq, gop, level, refs, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq {cq} -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -spatial-aq 1 -temporal-aq 1 -rc-lookahead 8 -bf 2 -refs {refs} -profile:v high -level:v {level} -g {gop}")),
            new("h264_nvenc", "nvenc-aq-nobf", isNonMacDesktop, null, null, false, (b, cq, gop, level, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_nvenc -preset p4 -rc vbr -cq {cq} -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -spatial-aq 1 -bf 0 -profile:v high -level:v {level} -g {gop}")),
            new("h264_nvenc", "nvenc-compat", isNonMacDesktop, null, null, false, (b, cq, gop, _, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_nvenc -preset fast -rc vbr -cq {cq} -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -g {gop}")),

            // AMD AMF tiers:
            // 1) Full GPU VPP + VCN (RDNA 2/3/4 incl. RX 9070 XT): no -preencode lookahead stall (2x+ faster GPU encode)
            new("h264_amf", "amf-rdna-vpp-fast", isNonMacDesktop, static () => "-init_hw_device amf=amf0 -filter_hw_device amf0", amf_vpp_bt709_vf, true, (b, _, gop, level, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_amf -usage transcoding -quality speed -rc vbr_peak -vbaq true -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -level:v {level} -g {gop}")),
            // 2) RDNA 2/3/4 fallback without vpp_amf
            new("h264_amf", "amf-rdna-fast", isNonMacDesktop, null, null, false, (b, _, gop, level, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_amf -usage transcoding -quality speed -rc vbr_peak -vbaq true -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -level:v {level} -g {gop}")),
            // 3) RDNA 1 (RX 5000) & Ryzen APUs
            new("h264_amf", "amf-hqvbr-compat", isNonMacDesktop, null, null, false, (b, _, gop, level, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_amf -usage transcoding -quality quality -rc hqvbr -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -vbaq true -profile:v high -level:v {level} -g {gop}")),
            // 4) Polaris RX 400/500 & Vega compat
            new("h264_amf", "amf-vbr-compat", isNonMacDesktop, null, null, false, (b, _, gop, _, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_amf -usage transcoding -quality speed -rc vbr_peak -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -g {gop}")),

            // Intel QSV tiers (Arc/Iris Xe -> legacy QuickSync compat)
            new("h264_qsv", "qsv-fast", isNonMacDesktop, null, null, false, (b, cq, gop, level, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_qsv -preset fast -global_quality {cq} -bf 2 -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -level:v {level} -g {gop}")),
            new("h264_qsv", "qsv-compat", isNonMacDesktop, null, null, false, (b, cq, gop, _, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_qsv -preset faster -global_quality {cq} -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -g {gop}")),

            // Linux VA-API (AMD Radeon Mesa / Intel iGPU)
            new("h264_vaapi", "vaapi-vbr", static () => resolveVaapiDevicePath() != null, static () =>
            {
                string? dev = resolveVaapiDevicePath();
                return dev != null ? $"-vaapi_device \"{dev}\"" : null;
            }, vaapi_bt709_vf, true, (b, _, gop, level, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_vaapi -rc_mode VBR -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -profile:v high -level:v {level} -g {gop}")),
            new("h264_vaapi", "vaapi-compat", static () => resolveVaapiDevicePath() != null, static () =>
            {
                string? dev = resolveVaapiDevicePath();
                return dev != null ? $"-vaapi_device \"{dev}\"" : null;
            }, vaapi_bt709_vf, true, (b, _, gop, _, _, _) => string.Create(CultureInfo.InvariantCulture,
                $"-c:v h264_vaapi -b:v {b.VideoKbps}k -maxrate {b.MaxRateKbps}k -bufsize {b.BufSizeKbps}k -g {gop}")),
        };

        private static readonly ConcurrentDictionary<string, QualifiedGpuProfile?> encoder_cache = new ConcurrentDictionary<string, QualifiedGpuProfile?>(StringComparer.OrdinalIgnoreCase);

        private readonly RenderJobOptions options;
        private readonly string tempVideoPath;
        private readonly string tempAudioPath;
        private readonly string ffmpegExecutable;
        private readonly int subframes;
        private readonly int pixelByteCount;
        private readonly byte[] outputFrameBytes;
        private readonly ushort[]? blurAccumulator;

        private readonly Channel<(byte[] Buffer, bool FromPool)> frameChannel;
        private Task? writerTask;
        private Process? videoProcess;
        private Stream? videoStdin;
        private readonly StringBuilder ffmpegStderr = new StringBuilder();
        private int subframeIndex;
        private bool finalized;

        public long EncodedVideoFrames { get; private set; }
        public string ActiveEncoderName { get; private set; } = "libx264";

        public FfmpegVideoEncoder(RenderJobOptions options, string tempVideoPath, string tempAudioPath)
        {
            this.options = options;
            this.tempVideoPath = tempVideoPath;
            this.tempAudioPath = tempAudioPath;
            ffmpegExecutable = !string.IsNullOrWhiteSpace(options.FfmpegPath) && File.Exists(options.FfmpegPath)
                ? options.FfmpegPath
                : RenderJobOptions.ResolveFfmpegExecutable() ?? options.FfmpegPath;

            subframes = options.MotionBlur ? options.ResolveMotionBlurSubframes() : 1;
            pixelByteCount = options.Width * options.Height * 4;
            outputFrameBytes = new byte[pixelByteCount];

            if (subframes > 1)
                blurAccumulator = new ushort[pixelByteCount];

            frameChannel = Channel.CreateBounded<(byte[], bool)>(new BoundedChannelOptions(32)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        private const long catbox_target_bytes = 184_000_000L;
        private const long catbox_hard_limit_bytes = 192_000_000L;

        public readonly record struct BitrateBudget(int VideoKbps, int MaxRateKbps, int BufSizeKbps, int AudioKbps);

        public static string ResolveH264Level(int width, int height, int fps) =>
            width <= 1920 && height <= 1080 && fps <= 60 ? "4.2" : "5.2";

        public static int ResolveReferenceFrames(int width, int height, int fps) =>
            width <= 1920 && height <= 1080 && fps <= 60 ? 4 : 3;

        public static int ComputeTargetCrf(int width, int height, int fps, double? estimatedDurationSeconds, int preferredCrf = 17)
        {
            BitrateBudget budget = ComputeBitrateBudget(width, height, fps, estimatedDurationSeconds);
            double pixelsRatio = (width * (double)height) / (1280.0 * 720.0);
            double fpsFactor = fps switch
            {
                <= 30 => 0.65,
                <= 60 => 1.0,
                _ => 1.45,
            };

            // Normalize available bits against resolution & frame rate so CRF avoids VBV thrashing on long maps.
            double normalizedKbps = budget.MaxRateKbps / Math.Max(0.5, Math.Pow(pixelsRatio, 0.72) * fpsFactor);
            int adaptiveFloor = normalizedKbps switch
            {
                >= 5200 => 17,
                >= 3400 => 18,
                >= 2200 => 19,
                >= 1500 => 21,
                _ => 23,
            };

            return Math.Max(Math.Clamp(preferredCrf, 14, 28), adaptiveFloor);
        }

        public static BitrateBudget ComputeBitrateBudget(int width, int height, int fps, double? estimatedDurationSeconds)
        {
            double durationSec = Math.Max(1.0, estimatedDurationSeconds ?? 180.0);
            int audioKbps = durationSec > 600 ? 128 : durationSec > 300 ? 160 : 192;

            double pixelsRatio = (width * (double)height) / (1280.0 * 720.0);
            double fpsFactor = fps switch
            {
                <= 30 => 0.65,
                <= 60 => 1.0,
                _ => 1.45,
            };

            // Quality-tuned peak budget (~5.2 Mbps for 720p60, ~9.0 Mbps for 1080p60, ~13.8 Mbps for 1440p60)
            // clamped strictly by the 184 MB target across the estimated duration.
            int qualityTargetKbps = Math.Clamp((int)Math.Round(5200.0 * Math.Pow(pixelsRatio, 0.72) * fpsFactor), 1500, 16000);

            int maxTotalKbps = (int)Math.Floor(catbox_target_bytes * 8.0 / (durationSec * 1000.0));
            int maxAllowedVideoKbps = Math.Max(450, maxTotalKbps - audioKbps);

            int videoKbps = Math.Min(qualityTargetKbps, (int)Math.Round(maxAllowedVideoKbps * 0.90));
            videoKbps = Math.Max(450, videoKbps);

            int maxRateKbps = Math.Clamp((int)Math.Round(videoKbps * 1.30), videoKbps, Math.Max(videoKbps, maxAllowedVideoKbps));
            int bufSizeKbps = maxRateKbps * 2;

            return new BitrateBudget(videoKbps, maxRateKbps, bufSizeKbps, audioKbps);
        }

        public void Start()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.OutputPath))!);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(tempVideoPath))!);

            BitrateBudget budget = ComputeBitrateBudget(options.Width, options.Height, options.Fps, options.EstimatedDurationSeconds);
            string videoCodecArgs = selectVideoEncoderArgs(ffmpegExecutable, budget, out string encoderName, out string? initHwArgs, out string vfFilter, out bool outputsHwSurface);
            ActiveEncoderName = encoderName;
            Logger.Log($"[ReplayRenderer] Using FFmpeg encoder: {ActiveEncoderName} ({videoCodecArgs}, audio={budget.AudioKbps}k)");

            string hwPrefix = string.IsNullOrEmpty(initHwArgs) ? string.Empty : initHwArgs + " ";
            string pixFmtTail = outputsHwSurface ? string.Empty : " -pix_fmt yuv420p";

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExecutable,
                Arguments = string.Create(CultureInfo.InvariantCulture,
                    $"-y {hwPrefix}-f rawvideo -pixel_format rgba -video_size {options.Width}x{options.Height} -framerate {options.Fps} -i pipe:0 ")
                            + $"-an -vf \"{vfFilter}\" {videoCodecArgs} -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv -tag:v avc1 -fps_mode cfr -r {options.Fps}{pixFmtTail} \"{tempVideoPath}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            videoProcess = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to launch ffmpeg ({ffmpegExecutable}).");

            videoProcess.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (ffmpegStderr)
                        ffmpegStderr.AppendLine(e.Data);
                }
            };
            videoProcess.BeginErrorReadLine();
            videoStdin = new BufferedStream(videoProcess.StandardInput.BaseStream, 4 * 1024 * 1024);

            writerTask = Task.Run(processFrameQueueAsync);
        }

        public void SubmitRawRgba(byte[] rentedBuffer, int length)
        {
            if (length != pixelByteCount || finalized)
            {
                ArrayPool<byte>.Shared.Return(rentedBuffer);
                return;
            }

            if (!frameChannel.Writer.TryWrite((rentedBuffer, true)))
            {
                // Bounded backpressure wait when FFmpeg falls slightly behind GPU capture
                frameChannel.Writer.WriteAsync((rentedBuffer, true)).AsTask().WaitSafely();
            }
        }

        public void SubmitSubframe(Image<Rgba32> image)
        {
            if (finalized)
                return;

            byte[] rented = ArrayPool<byte>.Shared.Rent(pixelByteCount);

            if (image.Width != options.Width || image.Height != options.Height)
            {
                using var resized = image.Clone(ctx => ctx.Resize(options.Width, options.Height));
                resized.CopyPixelDataTo(rented.AsSpan(0, pixelByteCount));
            }
            else
            {
                image.CopyPixelDataTo(rented.AsSpan(0, pixelByteCount));
            }

            SubmitRawRgba(rented, pixelByteCount);
        }

        private async Task processFrameQueueAsync()
        {
            await foreach (var (buf, fromPool) in frameChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    consumeSubframe(buf);
                }
                finally
                {
                    if (fromPool)
                        ArrayPool<byte>.Shared.Return(buf);
                }
            }

            // Flush partial blur frame if any subframes accumulated right at end
            if (blurAccumulator != null && subframeIndex > 0 && videoStdin != null)
            {
                finalizeBlurFrame(subframeIndex);
                subframeIndex = 0;
                await videoStdin.WriteAsync(outputFrameBytes.AsMemory(0, pixelByteCount)).ConfigureAwait(false);
                EncodedVideoFrames++;
            }
        }

        private void consumeSubframe(byte[] frameBytes)
        {
            if (videoStdin == null)
                return;

            if (blurAccumulator == null)
            {
                videoStdin.Write(frameBytes, 0, pixelByteCount);
                EncodedVideoFrames++;
                return;
            }

            accumulateBlurSubframe(frameBytes);

            subframeIndex++;
            if (subframeIndex < subframes)
                return;

            finalizeBlurFrame(subframes);

            subframeIndex = 0;
            videoStdin.Write(outputFrameBytes, 0, pixelByteCount);
            EncodedVideoFrames++;
        }

        private void accumulateBlurSubframe(byte[] frameBytes)
        {
            ushort[] acc = blurAccumulator!;
            int i = 0;

            if (Vector.IsHardwareAccelerated && pixelByteCount >= Vector<byte>.Count)
            {
                int vecStep = Vector<byte>.Count;
                int halfVec = Vector<ushort>.Count;
                int simdLimit = pixelByteCount - vecStep;
                for (; i <= simdLimit; i += vecStep)
                {
                    var src = new Vector<byte>(frameBytes, i);
                    Vector.Widen(src, out Vector<ushort> lo, out Vector<ushort> hi);
                    (new Vector<ushort>(acc, i) + lo).CopyTo(acc, i);
                    (new Vector<ushort>(acc, i + halfVec) + hi).CopyTo(acc, i + halfVec);
                }
            }

            for (; i < pixelByteCount; i++)
                acc[i] += frameBytes[i];
        }

        private void finalizeBlurFrame(int divisorInt)
        {
            ushort[] acc = blurAccumulator!;
            uint divisor = (uint)divisorInt;
            for (int i = 0; i < pixelByteCount; i++)
            {
                outputFrameBytes[i] = (byte)(acc[i] / divisor);
                acc[i] = 0;
            }
        }

        public void FinishAndMux()
        {
            if (finalized)
                return;

            finalized = true;
            frameChannel.Writer.TryComplete();
            writerTask?.WaitSafely();

            if (videoStdin != null)
            {
                videoStdin.Flush();
                videoStdin.Close();
                videoStdin = null;
            }

            if (videoProcess != null)
            {
                videoProcess.WaitForExit();
                if (videoProcess.ExitCode != 0)
                {
                    string err;
                    lock (ffmpegStderr)
                        err = ffmpegStderr.ToString();
                    throw new InvalidOperationException($"FFmpeg video encoding failed (exit {videoProcess.ExitCode}): {err}");
                }
            }

            BitrateBudget budget = ComputeBitrateBudget(options.Width, options.Height, options.Fps, options.EstimatedDurationSeconds);
            string outPath = Path.GetFullPath(options.OutputPath);
            const string bt709Bsf = "-bsf:v \"h264_metadata=colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1:video_full_range_flag=0\"";
            string muxArgs = File.Exists(tempAudioPath) && new FileInfo(tempAudioPath).Length > 0
                ? string.Create(CultureInfo.InvariantCulture,
                    $"-y -i \"{tempVideoPath}\" -f f32le -ar {OfflineAudioCapture.SampleRate} -ac {OfflineAudioCapture.Channels} -i \"{tempAudioPath}\" -map_metadata -1 -c:v copy {bt709Bsf} -tag:v avc1 -c:a aac -profile:a aac_low -ar 48000 -ac 2 -b:a {budget.AudioKbps}k -shortest -movflags +faststart \"{outPath}\"")
                : $"-y -i \"{tempVideoPath}\" -map_metadata -1 -c:v copy {bt709Bsf} -tag:v avc1 -movflags +faststart \"{outPath}\"";

            runFfmpegCommand(muxArgs, "FFmpeg mux");

            // Guarantee <200 MB (Catbox & Discord preview compliance) using high-efficiency 2-pass libx264 VBR if needed.
            var outInfo = new FileInfo(outPath);
            if (outInfo.Exists && outInfo.Length > catbox_hard_limit_bytes)
            {
                double actualDurationSec = Math.Max(1.0, EncodedVideoFrames / (double)Math.Max(1, options.Fps));
                int safeAudioKbps = actualDurationSec > 600 ? 112 : 128;
                int constrainedVideoKbps = Math.Max(350, (int)Math.Floor(180_000_000.0 * 8.0 / (actualDurationSec * 1000.0)) - safeAudioKbps);
                int constrainedMaxRate = (int)Math.Round(constrainedVideoKbps * 1.15);
                int constrainedBufSize = constrainedMaxRate * 2;
                int gop = Math.Clamp(options.Fps * 2, 30, 240);
                int keyintMin = Math.Clamp(options.Fps, 15, 120);
                string level = ResolveH264Level(options.Width, options.Height, options.Fps);
                int refs = ResolveReferenceFrames(options.Width, options.Height, options.Fps);

                string tempDir = Path.GetDirectoryName(tempVideoPath)!;
                string clampedTmp = Path.Combine(tempDir, "catbox_clamped.mp4");
                string passLogPrefix = Path.Combine(tempDir, "x264_2pass");
                string nullSink = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

                Logger.Log($"[ReplayRenderer] Output ({outInfo.Length / 1048576.0:F1} MB) exceeded size target; running 2-pass libx264 at {constrainedVideoKbps}k video / {safeAudioKbps}k audio.");

                string sharedVideoFlags = string.Create(CultureInfo.InvariantCulture,
                    $"-c:v libx264 -preset medium -b:v {constrainedVideoKbps}k -maxrate {constrainedMaxRate}k -bufsize {constrainedBufSize}k -aq-mode 3 -aq-strength 0.85 -deblock -1:-1 -psy-rd 1.0:0.15 -x264-params colorprim=bt709:transfer=bt709:colormatrix=bt709 -bf 4 -refs {refs} -profile:v high -level:v {level} -pix_fmt yuv420p -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv -g {gop} -keyint_min {keyintMin} -sc_threshold 40");

                try
                {
                    string pass1Args = $"-y -i \"{outPath}\" {sharedVideoFlags} -pass 1 -passlogfile \"{passLogPrefix}\" -an -f mp4 {nullSink}";
                    runFfmpegCommand(pass1Args, "FFmpeg 2-pass size clamp (pass 1)");

                    string pass2Args = string.Create(CultureInfo.InvariantCulture,
                        $"-y -i \"{outPath}\" {sharedVideoFlags} -map_metadata -1 -pass 2 -passlogfile \"{passLogPrefix}\" -tag:v avc1 -c:a aac -profile:a aac_low -ar 48000 -ac 2 -b:a {safeAudioKbps}k -movflags +faststart \"{clampedTmp}\"");
                    runFfmpegCommand(pass2Args, "FFmpeg 2-pass size clamp (pass 2)");

                    File.Move(clampedTmp, outPath, overwrite: true);
                }
                finally
                {
                    foreach (string leftover in Directory.GetFiles(tempDir, "x264_2pass*"))
                    {
                        try { File.Delete(leftover); } catch { }
                    }
                }
            }
        }

        private void runFfmpegCommand(string arguments, string stageName)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExecutable,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to launch ffmpeg for {stageName}.");

            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"{stageName} failed (exit {proc.ExitCode}): {err}");
        }

        private string selectVideoEncoderArgs(string ffmpegExe, BitrateBudget budget, out string encoderName, out string? initHwArgs, out string videoFilter, out bool outputsHardwareSurface)
        {
            int gop = Math.Clamp(options.Fps * 2, 30, 240);
            int keyintMin = Math.Clamp(options.Fps, 15, 120);
            string level = ResolveH264Level(options.Width, options.Height, options.Fps);
            int refs = ResolveReferenceFrames(options.Width, options.Height, options.Fps);
            int cq = ComputeTargetCrf(options.Width, options.Height, options.Fps, options.EstimatedDurationSeconds, options.Crf);

            // Auto-select the best compatible GPU hardware encoder (NVIDIA NVENC / AMD AMF / Intel QSV / Linux VAAPI / macOS VideoToolbox);
            // fall back to libx264 CPU encoding only if no capable GPU passes the speed/feature probe
            // or TORII_PREFER_CPU_ENCODER=1 is set.
            if (!string.Equals(Environment.GetEnvironmentVariable("TORII_PREFER_CPU_ENCODER"), "1", StringComparison.Ordinal))
            {
                QualifiedGpuProfile? profile = encoder_cache.GetOrAdd(ffmpegExe, ProbeQualifiedGpuProfile);
                if (profile is QualifiedGpuProfile qualified)
                {
                    GpuCandidate? candidate = Array.Find(gpu_candidates, c => c.Encoder == qualified.Encoder && c.Tier == qualified.Tier);
                    if (candidate != null && candidate.IsSupportedOnCurrentOs())
                    {
                        encoderName = $"{qualified.Encoder} ({qualified.Tier})";
                        initHwArgs = candidate.ResolveInitHwArgs?.Invoke();
                        videoFilter = candidate.VideoFilter ?? cpu_bt709_vf;
                        outputsHardwareSurface = candidate.OutputsHardwareSurface;
                        return candidate.BuildArgs(budget, cq, gop, level, refs, keyintMin);
                    }
                }
            }

            encoderName = "libx264";
            initHwArgs = null;
            videoFilter = cpu_bt709_vf;
            outputsHardwareSurface = false;
            return buildLibx264Args(budget, gop, keyintMin, level, refs);
        }

        private string buildLibx264Args(BitrateBudget budget, int gop, int keyintMin, string level, int refs)
        {
            string preset = string.IsNullOrWhiteSpace(options.VideoPreset) ? "medium" : options.VideoPreset.Trim();
            int crf = ComputeTargetCrf(options.Width, options.Height, options.Fps, options.EstimatedDurationSeconds, options.Crf);

            return string.Create(CultureInfo.InvariantCulture,
                $"-c:v libx264 -preset {preset} -crf {crf} -maxrate {budget.MaxRateKbps}k -bufsize {budget.BufSizeKbps}k -aq-mode 3 -aq-strength 0.85 -deblock -1:-1 -psy-rd 1.0:0.15 -x264-params colorprim=bt709:transfer=bt709:colormatrix=bt709 -bf 4 -refs {refs} -profile:v high -level:v {level} -g {gop} -keyint_min {keyintMin} -sc_threshold 40");
        }

        public static string ProbeHardwareEncoder(string ffmpegExe) =>
            ProbeQualifiedGpuProfile(ffmpegExe)?.Encoder ?? string.Empty;

        /// <summary>
        /// Probes GPU hardware H.264 encoders across high-quality and broad-compatibility tiers
        /// (RTX/GTX NVENC, AMD RDNA/Vega/Polaris AMF, Intel QSV, Linux VA-API, macOS VideoToolbox) using the exact encoder arguments
        /// used at render time, returning the highest-tier profile that encodes 720p60 cleanly and fast.
        /// Results are cached across worker invocations in TEMP for 24h to keep preparation near-instant.
        /// </summary>
        public static QualifiedGpuProfile? ProbeQualifiedGpuProfile(string ffmpegExe)
        {
            if (string.IsNullOrWhiteSpace(ffmpegExe))
                return null;

            string? cachePath = tryBuildProbeCacheKey(ffmpegExe, out string expectedKey)
                ? Path.Combine(Path.GetTempPath(), "torii_gpu_probe_v6.cache")
                : null;

            if (cachePath != null &&
                !string.Equals(Environment.GetEnvironmentVariable("TORII_FORCE_GPU_REPROBE"), "1", StringComparison.Ordinal) &&
                tryReadCachedProbe(cachePath, expectedKey, out QualifiedGpuProfile? cachedProfile))
            {
                return cachedProfile;
            }

            var probeBudget = new BitrateBudget(6000, 8000, 16000, 192);

            foreach (GpuCandidate candidate in gpu_candidates)
            {
                if (!candidate.IsSupportedOnCurrentOs())
                    continue;

                try
                {
                    string codecArgs = candidate.BuildArgs(probeBudget, 18, 120, "4.2", 4, 60);
                    string? resolvedHwArgs = candidate.ResolveInitHwArgs?.Invoke();
                    if (candidate.ResolveInitHwArgs != null && string.IsNullOrEmpty(resolvedHwArgs))
                        continue;

                    string hwPrefix = string.IsNullOrEmpty(resolvedHwArgs) ? string.Empty : resolvedHwArgs + " ";
                    string vfFilter = candidate.VideoFilter ?? "format=yuv420p";

                    var psi = new ProcessStartInfo
                    {
                        FileName = ffmpegExe,
                        Arguments = $"-hide_banner -loglevel error -nostats -y {hwPrefix}-f lavfi -i testsrc2=s=1280x720:r=60:d=1 -vf \"{vfFilter}\" {codecArgs} -f null -",
                        UseShellExecute = false,
                        RedirectStandardError = true,
                        RedirectStandardOutput = false,
                        CreateNoWindow = true,
                    };

                    var sw = Stopwatch.StartNew();
                    using var p = Process.Start(psi);
                    if (p == null)
                        continue;

                    var probeErr = new StringBuilder();
                    p.ErrorDataReceived += (_, e) =>
                    {
                        if (e.Data != null)
                        {
                            lock (probeErr)
                                probeErr.AppendLine(e.Data);
                        }
                    };
                    p.BeginErrorReadLine();

                    if (p.WaitForExit(4500))
                    {
                        p.WaitForExit();
                        if (p.ExitCode == 0 && sw.ElapsedMilliseconds <= 4500)
                        {
                            Logger.Log($"[ReplayRenderer] Selected qualified GPU encoder {candidate.Encoder} tier '{candidate.Tier}' (720p60 probe in {sw.ElapsedMilliseconds}ms)");
                            var result = new QualifiedGpuProfile(candidate.Encoder, candidate.Tier, sw.ElapsedMilliseconds);
                            writeCachedProbe(cachePath, expectedKey, result);
                            return result;
                        }
                    }

                    Logger.Log($"[ReplayRenderer] GPU probe skipped {candidate.Encoder} ({candidate.Tier}): {probeErr.ToString().Trim()}");
                    try { if (!p.HasExited) p.Kill(true); } catch { }
                }
                catch
                {
                }
            }

            return null;
        }

        private static bool tryBuildProbeCacheKey(string ffmpegExe, out string key)
        {
            try
            {
                var info = new FileInfo(ffmpegExe);
                if (info.Exists)
                {
                    key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
                    return true;
                }
            }
            catch
            {
            }

            key = string.Empty;
            return false;
        }

        private static bool tryReadCachedProbe(string cachePath, string expectedKey, out QualifiedGpuProfile? profile)
        {
            profile = null;
            try
            {
                var cacheInfo = new FileInfo(cachePath);
                if (!cacheInfo.Exists || DateTime.UtcNow - cacheInfo.LastWriteTimeUtc > TimeSpan.FromHours(24))
                    return false;

                string[] parts = File.ReadAllText(cachePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    string.Equals(parts[0].Trim(), expectedKey, StringComparison.Ordinal) &&
                    long.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms))
                {
                    string enc = parts[1].Trim();
                    string tier = parts[2].Trim();
                    if (Array.Exists(gpu_candidates, c => c.Encoder == enc && c.Tier == tier))
                    {
                        profile = new QualifiedGpuProfile(enc, tier, ms);
                        Logger.Log($"[ReplayRenderer] Using cached GPU encoder {enc} tier '{tier}'");
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private static void writeCachedProbe(string? cachePath, string key, QualifiedGpuProfile profile)
        {
            if (string.IsNullOrEmpty(cachePath) || string.IsNullOrEmpty(key))
                return;

            try
            {
                File.WriteAllText(cachePath, $"{key}\n{profile.Encoder}\n{profile.Tier}\n{profile.ProbeMs.ToString(CultureInfo.InvariantCulture)}");
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            finalized = true;
            try { frameChannel.Writer.TryComplete(); } catch { }
            try { if (videoProcess != null && !videoProcess.HasExited) videoProcess.Kill(true); } catch { }
            try { videoStdin?.Dispose(); } catch { }
            videoProcess?.Dispose();
        }
    }
}
