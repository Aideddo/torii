#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using osu.Framework;
using osu.Framework.Configuration;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Input.Handlers;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Timing;
using osu.Game.Overlays.ReplayRender;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace osu.Desktop.ReplayRender
{
    /// <summary>
    /// Offscreen deterministic DesktopGameHost that renders Torii's full GPU scene graph
    /// via an internal capture framebuffer at exact target resolution and locks BASS audio
    /// PCM output to the simulation clock.
    /// </summary>
    public sealed class RenderGameHost : DesktopGameHost
    {
        private readonly RenderJobOptions options;
        private readonly DeterministicClock simClock;
        private readonly FramedClock framedSimClock;
        private readonly int effectiveFps;
        private readonly string dataDir;

        private FfmpegVideoEncoder? encoder;
        private FastFrameGrabber? frameGrabber;
        private OfflineAudioCapture? audioCapture;
        private readonly SemaphoreSlim updatePermit = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim drawReady = new SemaphoreSlim(0, 1);
        private readonly CancellationTokenSource pipelineCts = new CancellationTokenSource();
        private bool drawFrameConsumedPermit;
        private double capturedSeconds;
        private bool captureStarted;
        private bool captureStopped;
        private long capturedFrameCount;
        private long ticksAudio;
        private long ticksUpdate;
        private long ticksDraw;
        private long ticksGrab;
        private long ticksSwap;

        public bool IsCapturing => captureStarted && !captureStopped;
        public bool ShowWindow => options.ShowWindow;
        internal string ActiveEncoderName => encoder?.ActiveEncoderName ?? "initializing";
        internal DeterministicClock DeterministicSimClock => simClock;
        internal IClock SimulationClock => simClock;
        internal IFrameBuffer? PendingCaptureBuffer { get; set; }

        public RenderGameHost(RenderJobOptions options)
            : base("ToriiReplayRenderer", new HostOptions { PortableInstallation = false })
        {
            this.options = options;
            int subframes = options.MotionBlur ? options.ResolveMotionBlurSubframes() : 1;
            effectiveFps = options.Fps * subframes;
            simClock = new DeterministicClock(effectiveFps);
            framedSimClock = new FramedClock(simClock);

            dataDir = Path.GetFullPath(options.DataDir ?? Path.Combine(Path.GetTempPath(), "ToriiReplayRenderer", Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(dataDir);
        }

        public override IEnumerable<string> UserStoragePaths => new[] { dataDir };

        protected override IFrameBasedClock SceneGraphClock => framedSimClock;

        protected override IEnumerable<InputHandler> CreateAvailableInputHandlers() => Array.Empty<InputHandler>();

        protected override bool RequiresWindowSwap => options.ShowWindow;

        protected override void SetupConfig(IDictionary<FrameworkSetting, object> defaultOverrides)
        {
            osu.Framework.Audio.AudioManager.SuppressHardwareOutput = true;
            osu.Framework.Audio.AudioManager.KeepSampleRawBytes = true;

            defaultOverrides[FrameworkSetting.WindowMode] = WindowMode.Windowed;
            defaultOverrides[FrameworkSetting.WindowedSize] = new System.Drawing.Size(Math.Min(options.Width, 1280), Math.Min(options.Height, 720));
            defaultOverrides[FrameworkSetting.ExecutionMode] = ExecutionMode.MultiThreaded;
            defaultOverrides[FrameworkSetting.AudioDevice] = "No sound";
            defaultOverrides[FrameworkSetting.FrameSync] = FrameSync.UnlimitedNoCap;
            defaultOverrides[FrameworkSetting.ShowLogOverlay] = false;
            defaultOverrides[FrameworkSetting.VolumeUniversal] = options.UniversalVolume;
            defaultOverrides[FrameworkSetting.VolumeMusic] = options.MusicVolume;
            defaultOverrides[FrameworkSetting.VolumeEffect] = options.EffectVolume;

            base.SetupConfig(defaultOverrides);

            Config.SetValue(FrameworkSetting.ExecutionMode, ExecutionMode.MultiThreaded);
            Config.SetValue(FrameworkSetting.AudioDevice, "No sound");
            Config.SetValue(FrameworkSetting.FrameSync, FrameSync.UnlimitedNoCap);
        }

        protected override void SetupForRun()
        {
            base.SetupForRun();
            MaximumUpdateHz = 0;
            MaximumDrawHz = 0;
            MaximumInactiveHz = 0;
        }

        protected override IWindow CreateWindow(GraphicsSurfaceType preferredSurface)
        {
            Assembly fwAsm = typeof(DesktopGameHost).Assembly;
            string title = Options.FriendlyGameName ?? "Torii Replay Renderer";

            string typeName = RuntimeInfo.OS switch
            {
                RuntimeInfo.Platform.Windows => FrameworkEnvironment.UseSDL3
                    ? "osu.Framework.Platform.Windows.SDL3WindowsWindow"
                    : "osu.Framework.Platform.Windows.SDL2WindowsWindow",
                RuntimeInfo.Platform.Linux => FrameworkEnvironment.UseSDL3
                    ? "osu.Framework.Platform.Linux.SDL3LinuxWindow"
                    : "osu.Framework.Platform.Linux.SDL2LinuxWindow",
                RuntimeInfo.Platform.macOS => FrameworkEnvironment.UseSDL3
                    ? "osu.Framework.Platform.MacOS.SDL3MacOSWindow"
                    : "osu.Framework.Platform.MacOS.SDL2MacOSWindow",
                _ => throw new PlatformNotSupportedException($"Unsupported OS for replay rendering: {RuntimeInfo.OS}")
            };

            Type windowType = fwAsm.GetType(typeName, throwOnError: true)!;
            object? instance = Activator.CreateInstance(
                windowType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: new object[] { preferredSurface, title },
                culture: null);

            var window = (IWindow)instance!;

            if (!options.ShowWindow)
            {
                FieldInfo? firstDrawField = windowType.GetField("firstDraw", BindingFlags.Instance | BindingFlags.NonPublic);
                for (Type? t = windowType; t != null && firstDrawField == null; t = t.BaseType)
                    firstDrawField = t.GetField("firstDraw", BindingFlags.Instance | BindingFlags.NonPublic);

                firstDrawField?.SetValue(window, false);
            }

            return window;
        }

        public void RunRender(ReplayRenderGame game)
        {
            osu.Framework.Timing.InterpolatingFramedClock.GlobalInterpolationClockFactory = () => simClock;
            try
            {
                Run(game);
            }
            finally
            {
                osu.Framework.Timing.InterpolatingFramedClock.GlobalInterpolationClockFactory = null;
            }

            if (captureStarted && !captureStopped)
                StopCapture();
        }

        internal OfflineAudioCapture EnsureOfflineAudio(osu.Framework.Audio.AudioManager audioManager)
        {
            if (audioCapture != null)
                return audioCapture;

            string workDir = Path.Combine(dataDir, "render_tmp");
            Directory.CreateDirectory(workDir);
            string tempAudio = Path.Combine(workDir, "audio.f32le");
            string ffmpegExe = !string.IsNullOrWhiteSpace(options.FfmpegPath) && File.Exists(options.FfmpegPath)
                ? options.FfmpegPath
                : RenderJobOptions.ResolveFfmpegExecutable() ?? options.FfmpegPath;

            audioCapture = new OfflineAudioCapture(audioManager, tempAudio, ffmpegExe);
            audioCapture.Attach();
            audioCapture.Capturing = false;
            return audioCapture;
        }

        internal void StartCapture(osu.Framework.Audio.AudioManager audioManager)
        {
            if (captureStarted)
                return;

            string workDir = Path.Combine(dataDir, "render_tmp");
            Directory.CreateDirectory(workDir);

            string tempVideo = Path.Combine(workDir, "video_only.mp4");
            EnsureOfflineAudio(audioManager);
            audioCapture!.ClearVoices();
            audioCapture.Capturing = true;

            encoder = new FfmpegVideoEncoder(options, tempVideo, audioCapture!.PcmFilePath);
            encoder.Start();

            frameGrabber = new FastFrameGrabber(Renderer);

            simClock.CaptureMode = true;
            captureStarted = true;
            Logger.Log($"[ReplayRenderer] Capture started: {options.Width}x{options.Height} @ {options.Fps}fps (motionBlur={options.MotionBlur}, fastGrabber={frameGrabber.IsAvailable})");
        }

        internal void SubmitCapturedFrame(Image<Rgba32> image)
        {
            if (!IsCapturing)
                return;

            encoder?.SubmitSubframe(image);
        }

        internal void StopCapture()
        {
            if (!captureStarted || captureStopped)
                return;

            if (audioCapture != null)
                audioCapture.Capturing = false;

            pipelineCts.Cancel();

            if (DrawThread != null)
            {
                using var drained = new ManualResetEventSlim(false);
                DrawThread.Scheduler.Add(() =>
                {
                    captureStopped = true;
                    simClock.CaptureMode = false;
                    if (frameGrabber != null && encoder != null)
                        frameGrabber.FlushPending((buf, len) => encoder.SubmitRawRgba(buf, len));
                    drained.Set();
                });
                drained.Wait(TimeSpan.FromSeconds(15));
            }
            else
            {
                captureStopped = true;
                simClock.CaptureMode = false;
                if (frameGrabber != null && encoder != null)
                    frameGrabber.FlushPending((buf, len) => encoder.SubmitRawRgba(buf, len));
            }

            audioCapture?.FlushAudio();
            encoder?.FinishAndMux();

            Logger.Log($"[ReplayRenderer] Capture finished: {encoder?.EncodedVideoFrames ?? 0} video frames ({capturedSeconds:F2}s) -> {options.OutputPath}");
            if (capturedFrameCount > 0)
            {
                double f = capturedFrameCount;
                double toMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
                Logger.Log($"[ReplayRenderer] Timing avg/frame ({capturedFrameCount} frames): audio={toMs(ticksAudio) / f:F2}ms, update={toMs(ticksUpdate) / f:F2}ms, draw={toMs(ticksDraw) / f:F2}ms, grab={toMs(ticksGrab) / f:F2}ms, swap={toMs(ticksSwap) / f:F2}ms");
            }
        }

        protected override void PerformExit(bool immediately)
        {
            pipelineCts.Cancel();
            base.PerformExit(immediately);
        }

        protected override void UpdateFrame()
        {
            if (!HasRoot)
            {
                base.UpdateFrame();
                return;
            }

            if (pipelineCts.IsCancellationRequested || ExecutionState == ExecutionState.Stopping)
                return;

            try
            {
                updatePermit.Wait(pipelineCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            bool releasedDraw = false;
            try
            {
                simClock.Step();
                framedSimClock.ProcessFrame();

                long t0 = Stopwatch.GetTimestamp();
                base.UpdateFrame();
                long t1 = Stopwatch.GetTimestamp();

                if (captureStarted && !captureStopped)
                {
                    double stepSeconds = 1.0 / effectiveFps;
                    capturedSeconds += stepSeconds;

                    long t2 = Stopwatch.GetTimestamp();
                    audioCapture?.PullToTime(capturedSeconds);
                    long t3 = Stopwatch.GetTimestamp();

                    ticksUpdate += t1 - t0;
                    ticksAudio += t3 - t2;
                }

                if (!pipelineCts.IsCancellationRequested)
                {
                    drawReady.Release();
                    releasedDraw = true;
                }
            }
            finally
            {
                if (!releasedDraw)
                    updatePermit.Release();
            }
        }

        protected override void OnDrawFrameAcquired()
        {
            drawFrameConsumedPermit = true;
            updatePermit.Release();
        }

        protected override void DrawFrame()
        {
            if (!HasRoot || ExecutionState != ExecutionState.Running || Window?.WindowState == WindowState.Minimised || pipelineCts.IsCancellationRequested)
                return;

            try
            {
                drawReady.Wait(pipelineCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            drawFrameConsumedPermit = false;
            try
            {
                if (captureStarted && !captureStopped)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    base.DrawFrame();
                    ticksDraw += Stopwatch.GetTimestamp() - t0;
                }
                else
                {
                    base.DrawFrame();
                }
            }
            finally
            {
                if (!drawFrameConsumedPermit)
                    updatePermit.Release();
            }
        }

        protected override void Swap()
        {
            IFrameBuffer? fb = PendingCaptureBuffer;
            PendingCaptureBuffer = null;

            long t0 = Stopwatch.GetTimestamp();
            if (IsCapturing && fb != null && encoder != null)
            {
                if (frameGrabber == null || !frameGrabber.TryCaptureFrame(fb, (buf, len) => encoder.SubmitRawRgba(buf, len)))
                {
                    using var image = Renderer.ExtractFrameBufferData(fb);
                    if (image != null)
                        SubmitCapturedFrame(image);
                }

                capturedFrameCount++;
            }

            long t1 = Stopwatch.GetTimestamp();
            if (options.ShowWindow)
                base.Swap();
            long t2 = Stopwatch.GetTimestamp();

            if (captureStarted && !captureStopped)
            {
                ticksGrab += t1 - t0;
                ticksSwap += t2 - t1;
            }
        }

        protected override void Dispose(bool isDisposing)
        {
            pipelineCts.Cancel();
            try
            {
                frameGrabber?.Dispose();
                encoder?.Dispose();
                audioCapture?.Dispose();
                updatePermit.Dispose();
                drawReady.Dispose();
                pipelineCts.Dispose();
            }
            catch
            {
            }

            base.Dispose(isDisposing);
        }
    }
}
