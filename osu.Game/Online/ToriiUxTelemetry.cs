// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.IO.Network;
using osu.Framework.Logging;
using osu.Game.Configuration;
using osu.Game.Online.API;

namespace osu.Game.Online
{
    /// <summary>
    /// Ultra-lightweight, zero-lag in-memory counter buffer for anonymous UI/UX interaction telemetry
    /// (Song Select controls, Mod Select toggles & horizontal scroll, Toolbar & Cosmetic Store clicks).
    ///
    /// Hot path is a single volatile bool check + lock-free <see cref="Interlocked.Add(ref long, long)"/>
    /// on a <see cref="ConcurrentDictionary{TKey, TValue}"/> (zero disk I/O, zero JSON, zero allocations
    /// once a key exists). Batches are flushed asynchronously on a background thread only outside gameplay.
    /// </summary>
    public static class ToriiUxTelemetry
    {
        private const int max_distinct_keys = 256;

        private sealed class Counter
        {
            public long Value;
        }

        private static readonly ConcurrentDictionary<string, Counter> pending = new ConcurrentDictionary<string, Counter>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, byte> sessionFirstRecorded = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        private static volatile bool enabled = true;

        public static bool Enabled
        {
            get => enabled;
            set
            {
                enabled = value;
                if (!value)
                    Reset();
            }
        }

        /// <summary>
        /// Records a UI interaction counter increment. Safe to call from any thread; guaranteed never to throw or block.
        /// </summary>
        public static void Record(string eventKey, int delta = 1)
        {
            if (!enabled || delta <= 0 || string.IsNullOrEmpty(eventKey))
                return;

            if (pending.TryGetValue(eventKey, out var existing))
            {
                Interlocked.Add(ref existing.Value, delta);
                return;
            }

            if (pending.Count >= max_distinct_keys)
                return;

            string key = SanitizeKey(eventKey);
            if (key.Length == 0)
                return;

            var counter = pending.GetOrAdd(key, static _ => new Counter());
            Interlocked.Add(ref counter.Value, delta);
        }

        /// <summary>
        /// Helper for recording a slugged sub-key (e.g. prefix="ss.sort.", value="Difficulty" -> "ss.sort.difficulty").
        /// </summary>
        public static void RecordSlug(string prefix, string? rawValue)
        {
            if (!enabled || string.IsNullOrWhiteSpace(rawValue))
                return;

            string slug = SanitizeKey(rawValue);
            if (slug.Length == 0)
                return;

            Record(prefix + slug);
        }

        /// <summary>
        /// Maps a ToolbarButton runtime type name (e.g. "ToolbarCosmeticStoreButton") to a clean event key
        /// (e.g. "toolbar.cosmetic_store") and records one click.
        /// </summary>
        public static void RecordToolbarButton(string? typeName)
        {
            if (!enabled || string.IsNullOrEmpty(typeName))
                return;

            string name = typeName;
            if (name.StartsWith("Toolbar", StringComparison.Ordinal))
                name = name["Toolbar".Length..];
            else if (name.StartsWith("Torii", StringComparison.Ordinal))
                name = name["Torii".Length..];

            if (name.EndsWith("Button", StringComparison.Ordinal) && name.Length > "Button".Length)
                name = name[..^"Button".Length];

            var sb = new StringBuilder(name.Length + 8);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsUpper(c))
                {
                    if (i > 0)
                        sb.Append('_');
                    sb.Append(char.ToLowerInvariant(c));
                }
                else if (char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                }
            }

            if (sb.Length > 0)
                Record("toolbar." + sb);
        }

        public static string SanitizeKey(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            int maxLen = Math.Min(raw.Length, 96);
            var sb = new StringBuilder(maxLen);
            for (int i = 0; i < raw.Length && sb.Length < 96; i++)
            {
                char c = char.ToLowerInvariant(raw[i]);
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-' || c == ':')
                    sb.Append(c);
                else if (c == ' ' || c == '/')
                    sb.Append('_');
            }

            return sb.ToString().Trim('.', '_', '-');
        }

        /// <summary>
        /// Atomically drains all pending non-zero counters for flushing and identifies which keys
        /// are being reported for the first time in the current client session.
        /// </summary>
        internal static (Dictionary<string, long> Events, List<string> SessionFirst) DrainPending()
        {
            var events = new Dictionary<string, long>(StringComparer.Ordinal);
            var sessionFirst = new List<string>();

            foreach (var kv in pending)
            {
                long count = Interlocked.Exchange(ref kv.Value.Value, 0);
                if (count <= 0)
                    continue;

                events[kv.Key] = count;
                if (sessionFirstRecorded.TryAdd(kv.Key, 1))
                    sessionFirst.Add(kv.Key);
            }

            return (events, sessionFirst);
        }

        /// <summary>
        /// Clears all buffered counters and session-first markers (used on opt-out or in unit tests).
        /// </summary>
        public static void Reset()
        {
            pending.Clear();
            sessionFirstRecorded.Clear();
        }
    }

    /// <summary>
    /// Lifecycle component attached to <see cref="OsuGame"/> that binds <see cref="OsuSetting.ToriiShareAnonymousTelemetry"/>
    /// and flushes <see cref="ToriiUxTelemetry"/> counters asynchronously on idle/periodic intervals (never during gameplay).
    /// </summary>
    public partial class ToriiUxTelemetryCollector : Component
    {
        private const double first_flush_delay_ms = 45_000;
        private const double periodic_flush_interval_ms = 240_000; // 4 minutes

        [Resolved(canBeNull: true)]
        private OsuConfigManager? config { get; set; }

        [Resolved(canBeNull: true)]
        private IAPIProvider? api { get; set; }

        [Resolved(canBeNull: true)]
        private OsuGameBase? game { get; set; }

        private Bindable<bool>? telemetryEnabled;
        private volatile bool inGameplay;
        private int flushInFlight;
        private string cachedInstallHash = string.Empty;
        private string cachedEndpoint = string.Empty;
        private string cachedVersion = "unknown";
        private string cachedStream = "torii";

        [BackgroundDependencyLoader]
        private void load()
        {
            if (config != null)
            {
                telemetryEnabled = config.GetBindable<bool>(OsuSetting.ToriiShareAnonymousTelemetry);
                telemetryEnabled.BindValueChanged(e => ToriiUxTelemetry.Enabled = e.NewValue, true);
                cachedInstallHash = ToriiSettingsTelemetryCollector.GetOrCreateInstallHash(config);
            }

            string? ver = game?.Version;
            if (!string.IsNullOrWhiteSpace(ver))
            {
                cachedVersion = ver.Length > 48 ? ver[..48] : ver;
                cachedStream = ver.Contains("nova", StringComparison.OrdinalIgnoreCase) ? "nova" : "torii";
            }

            if (api != null)
            {
                string apiUrl = api.Endpoints.APIUrl?.TrimEnd('/') ?? string.Empty;
                if (!string.IsNullOrEmpty(apiUrl))
                    cachedEndpoint = $"{apiUrl}/api/v2/torii/ux-telemetry";
            }
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            ToriiUxTelemetry.Record("session.start");

            Scheduler.AddDelayed(() =>
            {
                triggerBackgroundFlush(isExit: false);
                Scheduler.AddDelayed(() => triggerBackgroundFlush(isExit: false), periodic_flush_interval_ms, repeat: true);
            }, first_flush_delay_ms);
        }

        public void SetGameplay(bool playing)
        {
            inGameplay = playing;
        }

        private void triggerBackgroundFlush(bool isExit)
        {
            if (!ToriiUxTelemetry.Enabled)
                return;

            if (!isExit && inGameplay)
                return;

            if (string.IsNullOrEmpty(cachedEndpoint) || string.IsNullOrEmpty(cachedInstallHash))
                return;

            if (Interlocked.CompareExchange(ref flushInFlight, 1, 0) != 0)
                return;

            var (events, sessionFirst) = ToriiUxTelemetry.DrainPending();
            if (events.Count == 0)
            {
                Interlocked.Exchange(ref flushInFlight, 0);
                return;
            }

            var payload = new UxTelemetryPayload
            {
                InstallHash = cachedInstallHash,
                AppVersion = cachedVersion,
                Stream = cachedStream,
                Events = events,
                SessionFirst = sessionFirst,
            };

            string endpoint = cachedEndpoint;
            int timeoutMs = isExit ? 2000 : 8000;

            Task.Run(async () =>
            {
                try
                {
                    using var req = new WebRequest(endpoint)
                    {
                        Method = HttpMethod.Post,
                        ContentType = "application/json",
                        Timeout = timeoutMs,
                    };

                    req.AddRaw(JsonConvert.SerializeObject(payload));
                    await req.PerformAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Log($"[ToriiUxTelemetry] flush skipped: {ex.Message}", LoggingTarget.Network, LogLevel.Debug);
                }
                finally
                {
                    Interlocked.Exchange(ref flushInFlight, 0);
                }
            });
        }

        protected override void Dispose(bool isDisposing)
        {
            if (isDisposing)
                triggerBackgroundFlush(isExit: true);

            base.Dispose(isDisposing);
        }

        private sealed class UxTelemetryPayload
        {
            [JsonProperty("install_hash")]
            public string InstallHash { get; set; } = string.Empty;

            [JsonProperty("app_version")]
            public string AppVersion { get; set; } = string.Empty;

            [JsonProperty("stream")]
            public string Stream { get; set; } = string.Empty;

            [JsonProperty("events")]
            public Dictionary<string, long> Events { get; set; } = new Dictionary<string, long>();

            [JsonProperty("session_first")]
            public List<string> SessionFirst { get; set; } = new List<string>();
        }
    }
}
