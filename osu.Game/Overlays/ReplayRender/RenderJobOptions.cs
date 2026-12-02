#nullable enable

using System;
using System.IO;
using System.Linq;

namespace osu.Game.Overlays.ReplayRender
{
    public sealed class RenderJobOptions
    {
        public string? ReplayPath { get; set; }
        public string? BeatmapPath { get; set; }
        public string OutputPath { get; set; } = "render.mp4";
        public string? SavedReplayPath { get; set; }

        /// <summary>
        /// Skin name ("default", "argon", "argon-pro", "triangles", "classic", or custom skin name),
        /// or path to an .osk archive / skin folder.
        /// </summary>
        public string Skin { get; set; } = "default";

        public int Width { get; set; } = 1280;
        public int Height { get; set; } = 720;
        public int Fps { get; set; } = 60;

        public bool MotionBlur { get; set; }

        /// <summary>
        /// Subframes per output video frame when <see cref="MotionBlur"/> is enabled.
        /// Zero auto-scales to match ~240Hz simulation subframes (8x at 30fps, 4x at 60fps, 2x at 120fps).
        /// </summary>
        public int MotionBlurSubframes { get; set; }

        public int ResolveMotionBlurSubframes()
        {
            if (MotionBlurSubframes > 0)
                return Math.Max(2, MotionBlurSubframes);

            int safeFps = Math.Clamp(Fps, 1, 240);
            return Math.Clamp((int)Math.Round(240.0 / safeFps), 2, 8);
        }

        public bool ShowHud { get; set; } = true;
        public bool ShowStoryboard { get; set; } = false;
        public bool ShowVideo { get; set; } = false;
        public bool DisableVisualEffects { get; set; } = true;
        public double BackgroundDim { get; set; } = 0.8;
        public double CursorSize { get; set; } = 1.0;

        public double UniversalVolume { get; set; } = 1.0;
        public double MusicVolume { get; set; } = 0.8;
        public double EffectVolume { get; set; } = 0.8;

        public int Crf { get; set; } = 17;
        public string VideoPreset { get; set; } = "medium";
        public string AudioBitrate { get; set; } = "192k";
        public string FfmpegPath { get; set; } = "ffmpeg";

        /// <summary>
        /// Optional isolated storage dir for this render job (defaults to temp dir).
        /// </summary>
        public string? DataDir { get; set; }

        /// <summary>
        /// Optional Torii client storage directory to read existing skins/beatmaps from.
        /// </summary>
        public string? ToriiDataDir { get; set; }

        /// <summary>
        /// If true and ReplayPath is null, generates an Autoplay replay (or Cinema if CN is in Mods).
        /// </summary>
        public bool Autoplay { get; set; }

        /// <summary>
        /// Optional ruleset shortname override ("osu", "taiko", "fruits", "mania") when rendering without an .osr.
        /// </summary>
        public string? Ruleset { get; set; }

        /// <summary>
        /// Optional mod specs (e.g. ["DT", "HD", "AM:SpacingMultiplier=1.4", "PA:PitchShift=1.2"]) for autoplay renders.
        /// </summary>
        public string[] Mods { get; set; } = [];

        /// <summary>
        /// Optional JSON array of APIMod objects for exact mod settings in autoplay renders.
        /// </summary>
        public string? ModsJson { get; set; }

        public bool SkipIntro { get; set; }
        public bool ShowWindow { get; set; }
        public double? MaxDurationSeconds { get; set; }
        public double? EstimatedDurationSeconds { get; set; }

        /// <summary>
        /// Optional endpoint/user/leaderboard snapshots supplied by the signed-in Torii client
        /// so offline replay renders display full online leaderboards, avatars, and auras.
        /// </summary>
        public string? ApiUrl { get; set; }
        public string? WebsiteUrl { get; set; }
        public string? LeaderboardPath { get; set; }
        public string? AvatarsManifestPath { get; set; }
        public string? ReplayUserJson { get; set; }
        public string? LocalUserJson { get; set; }

        public bool ToriiAuraEnabled { get; set; } = true;
        public bool ToriiCosmeticsHidden { get; set; }
        public bool ToriiCosmeticsReducedMotion { get; set; }
        public string? ToriiEquippedAura { get; set; }
        public string? ToriiEquippedNameColour { get; set; }
        public string? ToriiEquippedCursorTrail { get; set; }
        public string? ToriiOwnedCursorTrails { get; set; }
        public string? ToriiCursorTrailCustomisations { get; set; }
        public bool ToriiCursorTrailAdjustUnlocked { get; set; }

        public static string? ResolveFfmpegExecutable(string? storageRoot = null)
        {
            string? envFfmpeg = Environment.GetEnvironmentVariable("TORII_FFMPEG_PATH");
            if (!string.IsNullOrWhiteSpace(envFfmpeg) && File.Exists(envFfmpeg))
                return envFfmpeg;

            string exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

            string[] directCandidates = OperatingSystem.IsWindows()
                ? new[]
                {
                    Path.Combine(AppContext.BaseDirectory, exeName),
                    string.IsNullOrEmpty(storageRoot) ? string.Empty : Path.Combine(storageRoot, exeName),
                    @"C:\ffmpeg\bin\ffmpeg.exe",
                    @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
                }
                : OperatingSystem.IsMacOS()
                    ? new[]
                    {
                        Path.Combine(AppContext.BaseDirectory, exeName),
                        string.IsNullOrEmpty(storageRoot) ? string.Empty : Path.Combine(storageRoot, exeName),
                        "/opt/homebrew/bin/ffmpeg",
                        "/usr/local/bin/ffmpeg",
                        "/opt/local/bin/ffmpeg",
                        "/usr/bin/ffmpeg",
                    }
                    : new[]
                    {
                        Path.Combine(AppContext.BaseDirectory, exeName),
                        string.IsNullOrEmpty(storageRoot) ? string.Empty : Path.Combine(storageRoot, exeName),
                        "/usr/bin/ffmpeg",
                        "/usr/local/bin/ffmpeg",
                        "/snap/bin/ffmpeg",
                    };

            string? foundDirect = directCandidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
            if (foundDirect != null)
                return foundDirect;

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    try
                    {
                        string candidate = Path.Combine(dir, exeName);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch
                    {
                    }
                }
            }

            return null;
        }
    }
}
