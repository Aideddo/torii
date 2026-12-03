// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Logging;
using osu.Game.Beatmaps;
using osu.Game.Configuration;

namespace osu.Game.Audio
{
    /// <summary>
    /// Automatically computes and applies an optimal universal audio offset from the active audio
    /// device's reported output buffer latency when <see cref="OsuSetting.ToriiAutoDeviceAudioOffset"/> is enabled.
    /// Preserves the player's previous manual offset in <see cref="OsuSetting.ToriiSavedManualAudioOffset"/>
    /// and restores it when the option is turned off.
    /// </summary>
    public partial class ToriiAutoAudioOffsetController : Component
    {
        private readonly IBindable<double>? latencyOverride;
        private readonly IBindable<bool>? wasapiOverride;
        private readonly RuntimeInfo.Platform? osOverride;

        private Bindable<bool> autoEnabled = null!;
        private Bindable<double> audioOffset = null!;
        private Bindable<double> savedManualOffset = null!;
        private IBindable<double> outputLatency = null!;
        private IBindable<bool> useExperimentalWasapi = null!;

        private OsuConfigManager config = null!;
        private bool applyingInternally;
        private bool suppressRestoreOnDisable;

        public ToriiAutoAudioOffsetController()
        {
        }

        internal ToriiAutoAudioOffsetController(
            IBindable<double> latencyOverride,
            IBindable<bool> wasapiOverride,
            RuntimeInfo.Platform osOverride)
        {
            this.latencyOverride = latencyOverride;
            this.wasapiOverride = wasapiOverride;
            this.osOverride = osOverride;
        }

        private RuntimeInfo.Platform activeOS => osOverride ?? RuntimeInfo.OS;

        /// <summary>
        /// Computes the recommended universal audio offset (in ms) for a device with the given
        /// reported output latency and Windows audio mode.
        /// </summary>
        public static bool TryComputeRecommendedOffset(
            double outputLatencyMs,
            bool useExperimentalWasapi,
            RuntimeInfo.Platform os,
            out double recommendedOffsetMs)
        {
            recommendedOffsetMs = 0;

            if (outputLatencyMs <= 0 || double.IsNaN(outputLatencyMs) || double.IsInfinity(outputLatencyMs))
                return false;

            double platformOffset = 0;

            if (os == RuntimeInfo.Platform.Windows)
            {
                platformOffset = FramedBeatmapClock.WINDOWS_BASE_AUDIO_OFFSET;
                if (useExperimentalWasapi)
                    platformOffset += FramedBeatmapClock.WINDOWS_EXPERIMENTAL_AUDIO_OFFSET;
            }

            // Track clock reports the audio buffer write head (+outputLatencyMs ahead of speakers),
            // and FramedBeatmapClock shifts it by +platformOffset. Cancel the remaining delta.
            recommendedOffsetMs = Math.Clamp(Math.Round(-(outputLatencyMs + platformOffset)), -100.0, 50.0);
            return true;
        }

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config, AudioManager? audio)
        {
            this.config = config;

            autoEnabled = config.GetBindable<bool>(OsuSetting.ToriiAutoDeviceAudioOffset);
            audioOffset = config.GetBindable<double>(OsuSetting.AudioOffset);
            savedManualOffset = config.GetBindable<double>(OsuSetting.ToriiSavedManualAudioOffset);
            outputLatency = (latencyOverride ?? audio!.OutputLatency).GetBoundCopy();
            useExperimentalWasapi = (wasapiOverride ?? audio!.EffectiveUseExperimentalWasapi).GetBoundCopy();
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            autoEnabled.ValueChanged += onAutoEnabledChanged;
            audioOffset.ValueChanged += onAudioOffsetChanged;

            // OutputLatency and UseExperimentalWasapi can notify from AudioThread; always marshal to update thread.
            outputLatency.BindValueChanged(_ => Scheduler.AddOnce(applyRecommendedIfEnabled));
            useExperimentalWasapi.BindValueChanged(_ => Scheduler.AddOnce(applyRecommendedIfEnabled));

            if (autoEnabled.Value)
                Scheduler.AddOnce(applyRecommendedIfEnabled);
        }

        private void onAutoEnabledChanged(ValueChangedEvent<bool> e)
        {
            if (e.NewValue)
            {
                // Snapshot the player's current manual offset BEFORE overriding it.
                savedManualOffset.Value = audioOffset.Value;
                config.Save();
                applyRecommendedIfEnabled();
            }
            else if (suppressRestoreOnDisable)
            {
                suppressRestoreOnDisable = false;
            }
            else
            {
                setOffsetInternally(savedManualOffset.Value);
                config.Save();
                Logger.Log($"Torii: auto device audio offset disabled; restored manual offset ({savedManualOffset.Value:0} ms).");
            }
        }

        private void onAudioOffsetChanged(ValueChangedEvent<double> e)
        {
            if (applyingInternally || !autoEnabled.Value)
                return;

            // Player manually edited the offset slider/wizard while auto-detect was on:
            // turn auto-detect off and keep their explicit new value instead of snapping back.
            suppressRestoreOnDisable = true;
            autoEnabled.Value = false;
            config.Save();
        }

        private void applyRecommendedIfEnabled()
        {
            if (!autoEnabled.Value)
                return;

            if (!TryComputeRecommendedOffset(outputLatency.Value, useExperimentalWasapi.Value, activeOS, out double recommended))
                return;

            if (Math.Abs(audioOffset.Value - recommended) < 1.0)
                return;

            setOffsetInternally(recommended);
            config.Save();
            Logger.Log($"Torii: auto device audio offset applied {recommended:0} ms (measured latency: {outputLatency.Value:F2} ms, wasapi={useExperimentalWasapi.Value}).");
        }

        private void setOffsetInternally(double targetOffset)
        {
            applyingInternally = true;
            try
            {
                audioOffset.Value = targetOffset;
            }
            finally
            {
                applyingInternally = false;
            }
        }
    }
}
