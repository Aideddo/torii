#nullable enable

using osu.Framework.Timing;

namespace osu.Desktop.ReplayRender
{
    /// <summary>
    /// Deterministic simulation clock that advances in exact fixed steps during capture
    /// and falls back to smooth startup steps while the game is loading.
    /// </summary>
    public sealed class DeterministicClock : IFrameBasedClock
    {
        private readonly double fixedStepMs;
        private double currentTimeMs;
        private double elapsedMs;
        private bool captureMode;

        public DeterministicClock(double effectiveFps)
        {
            fixedStepMs = 1000.0 / effectiveFps;
        }

        public bool CaptureMode
        {
            get => captureMode;
            set => captureMode = value;
        }

        public double CurrentTime => currentTimeMs;
        public double Rate => 1.0;
        public bool IsRunning => true;
        public double ElapsedFrameTime => elapsedMs;
        public double FramesPerSecond => elapsedMs > 0 ? 1000.0 / elapsedMs : 0;

        public void Step()
        {
            double step = captureMode ? fixedStepMs : 1000.0 / 60.0;
            elapsedMs = step;
            currentTimeMs += step;
        }

        public void ProcessFrame()
        {
            // Driven explicitly by RenderGameHost.UpdateFrame()
        }
    }
}
