// Copyright (c) Torii contributors. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Online.API;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Scoring;
using osu.Game.Rulesets.Mods;
using osu.Game.Screens.Play;
using osu.Game.Screens.Select;
using osu.Game.Scoring;

namespace osu.Game.IPC
{
    public partial class ToriiOverlayExport : Component
    {
        [Resolved]
        private OsuGame game { get; set; } = null!;

        [Resolved]
        private IBindable<WorkingBeatmap> beatmap { get; set; } = null!;

        [Resolved]
        private IBindable<RulesetInfo> ruleset { get; set; } = null!;

        [Resolved]
        private IBindable<IReadOnlyList<Mod>> mods { get; set; } = null!;

        [Resolved]
        private OsuConfigManager config { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private GameHost? host { get; set; }

        private Bindable<bool> enabled = null!;
        private ToriiOverlayPipeServer? server;
        private volatile bool available;
        private bool disposed;
        private double lastErrorTime = double.NegativeInfinity;

        protected override void LoadComplete()
        {
            base.LoadComplete();
            enabled = config.GetBindable<bool>(OsuSetting.ToriiLocalOverlayExport);
            enabled.BindValueChanged(_ => updateEnabled(), true);
        }

        private void updateEnabled()
        {
            available = enabled.Value && OperatingSystem.IsWindows() && !disposed;
            if (available && server == null)
            {
                server = new ToriiOverlayPipeServer($"Torii.Overlay.v1.{Environment.ProcessId}", read, ex =>
                    Schedule(() =>
                    {
                        if (Clock.CurrentTime - lastErrorTime < 30_000)
                            return;
                        lastErrorTime = Clock.CurrentTime;
                        Logger.Log($"Local overlay integration: {ex.GetType().Name}: {ex.Message}", level: LogLevel.Important);
                    }));
            }
            else if (!available)
            {
                server?.Dispose();
                server = null;
            }
        }

        private async Task<string> read(string command, string? expectedHash, CancellationToken token)
        {
            var completion = new TaskCompletionSource<Capture>(TaskCreationOptions.RunContinuationsAsynchronously);
            Schedule(() =>
            {
                if (token.IsCancellationRequested || !available)
                {
                    completion.TrySetCanceled(token.IsCancellationRequested ? token : new CancellationToken(true));
                    return;
                }
                try
                {
                    completion.TrySetResult(capture());
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });
            Capture current = await completion.Task.WaitAsync(token).ConfigureAwait(false);
            string? rawBeatmap = null;
            string? error = null;
            if (command == "beatmap")
            {
                if (expectedHash != current.Hash || string.IsNullOrEmpty(current.StoragePath))
                    error = "beatmap_changed";
                else
                {
                    using var stream = current.Working.GetStream(current.StoragePath) ?? throw new FileNotFoundException("The selected beatmap file is unavailable.");
                    using var buffer = new MemoryStream();
                    byte[] chunk = new byte[8192];
                    int count;
                    while ((count = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + count > 8 * 1024 * 1024)
                            throw new InvalidDataException("Beatmap exceeds the overlay export size limit.");
                        buffer.Write(chunk, 0, count);
                    }
                    buffer.Position = 0;
                    using var reader = new StreamReader(buffer);
                    rawBeatmap = await reader.ReadToEndAsync(token).ConfigureAwait(false);
                }
            }
            if (!available)
                throw new OperationCanceledException("Local overlay export is disabled.");
            return JsonSerializer.Serialize(new
            {
                schema = 1,
                processId = Environment.ProcessId,
                capturedAt = current.At,
                payload = current.Payload,
                hash = current.Hash,
                rawBeatmap,
                error
            });
        }

        private Capture capture()
        {
            WorkingBeatmap working = beatmap.Value;
            var info = working.BeatmapInfo;
            var screen = game.ScreenStack?.CurrentScreen;
            Player? player = screen as Player;
            GameplayState? gameplay = player?.GameplayState;
            var clock = player?.OverlayClock;
            bool playing = gameplay != null && clock != null;
            string state = playing ? "Play" : screen?.GetType().Name.Contains("Results", StringComparison.Ordinal) == true ? "ResultsScreen" : "SelectPlay";
            if (player is SpectatorPlayer)
                state = "Spectating";
            else if (playing && player!.OverlayIsReplay)
                state = "Replay";
            double time = clock?.CurrentTime ?? 0;
            IReadOnlyList<Mod> selected = playing ? gameplay!.Mods : mods.Value;
            double rate = clock?.Rate ?? selected.OfType<IApplicableToRate>().Aggregate(1.0, (value, mod) => mod.ApplyToRate(0, value));
            object modList = new { list = selected.Select(mod => new APIMod(mod)).Select(mod => new { acronym = mod.Acronym, settings = mod.Settings }).ToArray() };
            var score = gameplay?.ScoreProcessor;
            int hit(HitResult result) => score?.Statistics.GetValueOrDefault(result) ?? 0;
            var difficulty = info.Difficulty;
            double[] hitErrors = score != null ? extractRecentHitErrors(score.HitEvents) : Array.Empty<double>();
            double unstableRate = score != null ? (score.HitEvents.CalculateUnstableRate()?.Result ?? 0) : 0;
            return new Capture(working, info.MD5Hash, info.Path == null ? null : info.BeatmapSet?.GetPathForFile(info.Path), DateTimeOffset.UtcNow, new
            {
                toriiProcessId = Environment.ProcessId,
                state = new { name = state, number = playing ? 2 : 5 },
                game = new { paused = clock?.IsPaused.Value ?? false, focused = host?.IsActive.Value ?? true },
                beatmap = new
                {
                    id = info.OnlineID > 0 ? info.OnlineID.ToString() : info.MD5Hash,
                    hash = info.MD5Hash,
                    set = info.BeatmapSet?.OnlineID ?? -1,
                    artist = info.Metadata.Artist,
                    title = info.Metadata.Title,
                    version = info.DifficultyName,
                    mapper = info.Metadata.Author.Username,
                    bpm = info.BPM,
                    mode_int = playing ? gameplay!.Ruleset.RulesetInfo.OnlineID : ruleset.Value.OnlineID,
                    cs = difficulty.CircleSize,
                    od = difficulty.OverallDifficulty,
                    ar = difficulty.ApproachRate,
                    hp = difficulty.DrainRate,
                    time = new { live = (int)time }
                },
                menu = new { mods = modList, speedRate = rate },
                play = new
                {
                    mods = modList,
                    speedRate = rate,
                    score = score?.TotalScore.Value ?? 0,
                    accuracy = (score?.Accuracy.Value ?? 1) * 100.0,
                    combo = new { current = score?.Combo.Value ?? 0, max = score?.HighestCombo.Value ?? 0 },
                    healthBar = new { normal = gameplay?.HealthProcessor.Health.Value ?? 1 },
                    hits = new Dictionary<string, int>
                    {
                        ["geki"] = hit(HitResult.Perfect),
                        ["300"] = hit(HitResult.Great),
                        ["katu"] = hit(HitResult.Good),
                        ["100"] = hit(HitResult.Ok),
                        ["50"] = hit(HitResult.Meh),
                        ["0"] = hit(HitResult.Miss)
                    },
                    hitErrorArray = hitErrors,
                    unstableRate = double.IsFinite(unstableRate) ? Math.Round(unstableRate, 2) : 0,
                    failed = gameplay?.HasFailed ?? false
                }
            });
        }

        private static double[] extractRecentHitErrors(IReadOnlyList<HitEvent> events)
        {
            if (events.Count == 0)
                return Array.Empty<double>();

            const int max_errors = 256;
            int start = Math.Max(0, events.Count - max_errors);
            var list = new List<double>(events.Count - start);

            for (int i = start; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev.Result.AffectsAccuracy() && ev.Result != HitResult.Miss && double.IsFinite(ev.TimeOffset))
                    list.Add(Math.Round(ev.TimeOffset, 1));
            }

            return list.Count > 0 ? list.ToArray() : Array.Empty<double>();
        }

        protected override void Dispose(bool isDisposing)
        {
            disposed = true;
            available = false;
            enabled?.UnbindAll();
            server?.Dispose();
            base.Dispose(isDisposing);
        }

        private record Capture(WorkingBeatmap Working, string Hash, string? StoragePath, DateTimeOffset At, object Payload);
    }
}
