// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using osu.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Graphics;
using osu.Framework.IO.Network;
using osu.Framework.Logging;
using osu.Game.Configuration;
using osu.Game.Online.API;
using osu.Game.Skinning;

namespace osu.Game.Online
{
    /// <summary>
    /// Sends one anonymous configuration snapshot per session to <c>POST /api/v2/torii/settings-telemetry</c>
    /// when <see cref="OsuSetting.ToriiShareAnonymousTelemetry"/> is enabled.
    /// Never transmits usernames, user IDs, tokens, file paths, or skin/beatmap names.
    /// </summary>
    public partial class ToriiSettingsTelemetryCollector : Component
    {
        private const string hash_salt = "torii-settings-telemetry-v1:";
        private const double initial_delay_ms = 15_000;

        [Resolved(canBeNull: true)]
        private OsuConfigManager? config { get; set; }

        [Resolved(canBeNull: true)]
        private FrameworkConfigManager? frameworkConfig { get; set; }

        [Resolved(canBeNull: true)]
        private IAPIProvider? api { get; set; }

        [Resolved(canBeNull: true)]
        private OsuGameBase? game { get; set; }

        [Resolved(canBeNull: true)]
        private SkinManager? skins { get; set; }

        private bool sentThisSession;

        protected override void LoadComplete()
        {
            base.LoadComplete();

            Scheduler.AddDelayed(trySendSnapshot, initial_delay_ms);
        }

        private void trySendSnapshot()
        {
            if (sentThisSession || config == null || api == null)
                return;

            if (!config.Get<bool>(OsuSetting.ToriiShareAnonymousTelemetry))
                return;

            string apiUrl = api.Endpoints.APIUrl?.TrimEnd('/') ?? string.Empty;
            if (string.IsNullOrEmpty(apiUrl))
                return;

            sentThisSession = true;

            var snapshot = BuildSnapshot(config, frameworkConfig, game?.Version, skins);
            string endpoint = $"{apiUrl}/api/v2/torii/settings-telemetry";

            Task.Run(async () =>
            {
                try
                {
                    using var req = new WebRequest(endpoint)
                    {
                        Method = HttpMethod.Post,
                        ContentType = "application/json",
                        Timeout = 8000,
                    };

                    req.AddRaw(JsonConvert.SerializeObject(snapshot));
                    await req.PerformAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Log($"[ToriiTelemetry] settings snapshot skipped: {ex.Message}", LoggingTarget.Network, LogLevel.Debug);
                }
            });
        }

        public static string GetOrCreateInstallHash(OsuConfigManager config)
        {
            string rawId = config.Get<string>(OsuSetting.ToriiTelemetryInstallId);
            if (string.IsNullOrWhiteSpace(rawId))
            {
                rawId = Guid.NewGuid().ToString("N");
                config.SetValue(OsuSetting.ToriiTelemetryInstallId, rawId);
            }

            return ComputeInstallHash(rawId);
        }

        public static string ComputeInstallHash(string rawInstallId)
        {
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(hash_salt + rawInstallId));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        public static TelemetrySnapshot BuildSnapshot(OsuConfigManager config, FrameworkConfigManager? frameworkConfig, string? appVersion, SkinManager? skins = null)
        {
            string installHash = GetOrCreateInstallHash(config);
            string version = string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion;
            string stream = version.Contains("nova", StringComparison.OrdinalIgnoreCase) ? "nova" : "torii";

            var uiTheme = config.Get<UIThemeOption>(OsuSetting.UITheme);
            bool classicEnabled = string.Equals(uiTheme.ToString(), "StableUI", StringComparison.OrdinalIgnoreCase);
            bool nsfwEnabled = getOptionalBool(config, "ProfileMediaShowNsfw");
            bool openFoldersSkins = getOptionalBool(config, "ToriiOpenFoldersSkins");
            bool openFoldersSongs = getOptionalBool(config, "ToriiOpenFoldersSongs");
            bool potatoMode = getOptionalBool(config, "ToriiPotatoMode") || getOptionalBool(config, "PotatoMode");
            bool lightweightUi = getOptionalBool(config, "ToriiLightweightInterface");

            string renderer = frameworkConfig != null
                ? frameworkConfig.Get<Framework.Configuration.RendererType>(FrameworkSetting.Renderer).ToString()
                : "Unknown";

            string audioMode = frameworkConfig != null
                ? (frameworkConfig.Get<bool>(FrameworkSetting.AudioUseExperimentalWasapi) ? "LowLatency" : "LegacyShared")
                : "Unknown";

            var bag = new Dictionary<string, object>
            {
                ["classic_song_select"] = getOptionalBool(config, "ToriiStableUISongSelect"),
                ["classic_settings"] = getOptionalBool(config, "ToriiStableUISettings"),
                ["classic_gameplay_screens"] = getOptionalBool(config, "ToriiStableUIGameplayScreens"),
                ["classic_gameplay_leaderboard"] = getOptionalBool(config, "ToriiStableUIGameplayLeaderboard"),
                ["classic_fps_counter"] = getOptionalBool(config, "ToriiStableUIFpsCounter"),
                ["classic_results"] = getOptionalBool(config, "ToriiStableUIResults"),
                ["classic_mods"] = getOptionalBool(config, "ToriiStableUIMods"),
                ["classic_footer"] = getOptionalBool(config, "ToriiStableUIFooter"),
                ["classic_fonts"] = getOptionalBool(config, "ToriiStableUIFonts"),
                ["results_v2"] = config.Get<bool>(OsuSetting.UseV2ResultsScreen),
                ["unslanted_song_select"] = config.Get<bool>(OsuSetting.UnslantedSongSelectUI),
                ["cycle_skins_favourites_only"] = config.Get<bool>(OsuSetting.CycleSkinsThroughFavoritesOnly),
                ["custom_ui_hue_enabled"] = getOptionalBool(config, "CustomUIHueEnabled"),
                ["server_pulse_enabled"] = getOptionalBool(config, "ToriiServerPulseEnabled"),
                ["auto_hide_toolbar"] = getOptionalBool(config, "ToriiAutoHideToolbar"),
                ["skip_breaks_enabled"] = getOptionalBool(config, "ToriiSkipBreaksEnabled"),
                ["skip_breaks_single_confirm"] = getOptionalBool(config, "ToriiSkipBreaksSingleConfirmation"),
                ["constant_hitsound_volume"] = getOptionalBool(config, "ToriiConstantHitsoundVolume"),
                ["key_debounce_enabled"] = getOptionalBool(config, "ToriiKeyDebounceEnabled"),
                ["show_fps"] = config.Get<bool>(OsuSetting.ShowFpsDisplay),
                ["torii_perf_counter"] = getOptionalBool(config, "ToriiPerformanceCounter"),
                ["use_custom_theme_music"] = getOptionalBool(config, "UseCustomThemeMusic"),
                ["pinned_seasonal_bg"] = getOptionalBool(config, "PinnedSeasonalBackground"),
                ["menu_cursor_style"] = getOptionalString(config, "MenuCursorStyle", "Default"),
                ["input_audio_hz"] = getOptionalString(config, "ToriiInputAudioHz", "Unknown"),
                ["has_pinned_skins"] = skins != null && skins.PinnedSkins.GetAllPinned().Count > 0,
                ["auto_device_audio_offset"] = config.Get<bool>(OsuSetting.ToriiAutoDeviceAudioOffset),
                // Song Select configuration snapshot
                ["ss_stars_min"] = Math.Round(config.Get<double>(OsuSetting.DisplayStarsMinimum), 2),
                ["ss_stars_max"] = Math.Round(config.Get<double>(OsuSetting.DisplayStarsMaximum), 2),
                ["ss_sort_mode"] = config.Get<Screens.Select.Filter.SortMode>(OsuSetting.SongSelectSortingMode).ToString(),
                ["ss_group_mode"] = config.Get<Screens.Select.Filter.GroupMode>(OsuSetting.SongSelectGroupMode).ToString(),
                ["ss_show_converts"] = config.Get<bool>(OsuSetting.ShowConvertedBeatmaps),
                ["ss_detail_tab"] = config.Get<Screens.Select.BeatmapDetailTab>(OsuSetting.BeatmapDetailTab).ToString(),
                ["ss_lb_mods_filter"] = config.Get<bool>(OsuSetting.BeatmapDetailModsFilter),
                ["ss_has_collection_filter"] = !string.IsNullOrEmpty(config.Get<string>(OsuSetting.SongSelectCollectionFilter)),
                ["ss_bg_blur"] = config.Get<bool>(OsuSetting.SongSelectBackgroundBlur),
                ["ss_random_algo"] = config.Get<RandomSelectAlgorithm>(OsuSetting.RandomSelectAlgorithm).ToString(),
            };

            if (frameworkConfig != null)
            {
                bag["frame_sync"] = frameworkConfig.Get<FrameSync>(FrameworkSetting.FrameSync).ToString();
                bag["window_mode"] = frameworkConfig.Get<WindowMode>(FrameworkSetting.WindowMode).ToString();
                bag["execution_mode"] = frameworkConfig.Get<Framework.Platform.ExecutionMode>(FrameworkSetting.ExecutionMode).ToString();
            }

            return new TelemetrySnapshot
            {
                InstallHash = installHash,
                AppVersion = version.Length > 48 ? version[..48] : version,
                Stream = stream,
                Platform = RuntimeInfo.OS.ToString(),
                CpuArch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                UiTheme = uiTheme.ToString(),
                ClassicEnabled = classicEnabled,
                NsfwEnabled = nsfwEnabled,
                OpenFoldersSkins = openFoldersSkins,
                OpenFoldersSongs = openFoldersSongs,
                PotatoMode = potatoMode,
                LightweightInterface = lightweightUi,
                Renderer = renderer,
                AudioMode = audioMode,
                Settings = bag,
            };
        }

        private static bool getOptionalBool(OsuConfigManager config, string settingName)
        {
            if (!Enum.TryParse<OsuSetting>(settingName, out var setting))
                return false;

            try
            {
                return config.Get<bool>(setting);
            }
            catch
            {
                return false;
            }
        }

        private static string getOptionalString(OsuConfigManager config, string settingName, string fallback)
        {
            if (!Enum.TryParse<OsuSetting>(settingName, out var setting))
                return fallback;

            try
            {
                return config.GetBindable<object>(setting).Value?.ToString() ?? fallback;
            }
            catch
            {
                try
                {
                    return config.Get<string>(setting) ?? fallback;
                }
                catch
                {
                    return fallback;
                }
            }
        }

        public sealed class TelemetrySnapshot
        {
            [JsonProperty("install_hash")]
            public string InstallHash { get; set; } = string.Empty;

            [JsonProperty("app_version")]
            public string AppVersion { get; set; } = string.Empty;

            [JsonProperty("stream")]
            public string Stream { get; set; } = string.Empty;

            [JsonProperty("platform")]
            public string Platform { get; set; } = string.Empty;

            [JsonProperty("cpu_arch")]
            public string CpuArch { get; set; } = string.Empty;

            [JsonProperty("ui_theme")]
            public string UiTheme { get; set; } = string.Empty;

            [JsonProperty("classic_enabled")]
            public bool ClassicEnabled { get; set; }

            [JsonProperty("nsfw_enabled")]
            public bool NsfwEnabled { get; set; }

            [JsonProperty("open_folders_skins")]
            public bool OpenFoldersSkins { get; set; }

            [JsonProperty("open_folders_songs")]
            public bool OpenFoldersSongs { get; set; }

            [JsonProperty("potato_mode")]
            public bool PotatoMode { get; set; }

            [JsonProperty("lightweight_interface")]
            public bool LightweightInterface { get; set; }

            [JsonProperty("renderer")]
            public string Renderer { get; set; } = string.Empty;

            [JsonProperty("audio_mode")]
            public string AudioMode { get; set; } = string.Empty;

            [JsonProperty("settings")]
            public Dictionary<string, object> Settings { get; set; } = new Dictionary<string, object>();
        }
    }
}
