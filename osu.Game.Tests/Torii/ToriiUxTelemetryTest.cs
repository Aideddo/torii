// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Testing;
using osu.Game.Configuration;
using osu.Game.Online;

namespace osu.Game.Tests.Torii
{
    [TestFixture]
    public class ToriiUxTelemetryTest
    {
        [SetUp]
        public void SetUp()
        {
            ToriiUxTelemetry.Enabled = true;
            ToriiUxTelemetry.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            ToriiUxTelemetry.Enabled = true;
            ToriiUxTelemetry.Reset();
        }

        [Test]
        public void TestDefaultTelemetryEnabled()
        {
            using var storage = new TemporaryNativeStorage("torii-ux-telemetry-default");
            using var config = new OsuConfigManager(storage);

            Assert.That(config.Get<bool>(OsuSetting.ToriiShareAnonymousTelemetry), Is.True);
        }

        [Test]
        public void TestRecordAndDrainSessionFirstSemantics()
        {
            ToriiUxTelemetry.Record("ss.enter");
            ToriiUxTelemetry.Record("ss.enter");
            ToriiUxTelemetry.Record("mods.scroll_right");
            ToriiUxTelemetry.RecordSlug("mods.after_scroll.", "FL");
            ToriiUxTelemetry.RecordToolbarButton("ToolbarCosmeticStoreButton");
            ToriiUxTelemetry.RecordToolbarButton("ToriiServerPulseButton");

            var (firstEvents, firstSessionKeys) = ToriiUxTelemetry.DrainPending();
            Assert.That(firstEvents["ss.enter"], Is.EqualTo(2));
            Assert.That(firstEvents["mods.scroll_right"], Is.EqualTo(1));
            Assert.That(firstEvents["mods.after_scroll.fl"], Is.EqualTo(1));
            Assert.That(firstEvents["toolbar.cosmetic_store"], Is.EqualTo(1));
            Assert.That(firstEvents["toolbar.server_pulse"], Is.EqualTo(1));
            Assert.That(firstSessionKeys, Does.Contain("ss.enter"));
            Assert.That(firstSessionKeys, Does.Contain("toolbar.cosmetic_store"));

            // Second flush in the same session should NOT re-report session_first for already-seen keys.
            ToriiUxTelemetry.Record("ss.enter", 3);
            ToriiUxTelemetry.Record("ss.star_slider.max_lt_6");

            var (secondEvents, secondSessionKeys) = ToriiUxTelemetry.DrainPending();
            Assert.That(secondEvents["ss.enter"], Is.EqualTo(3));
            Assert.That(secondEvents["ss.star_slider.max_lt_6"], Is.EqualTo(1));
            Assert.That(secondEvents.ContainsKey("mods.scroll_right"), Is.False);
            Assert.That(secondSessionKeys, Does.Not.Contain("ss.enter"));
            Assert.That(secondSessionKeys, Does.Contain("ss.star_slider.max_lt_6"));
        }

        [Test]
        public void TestOptOutStopsRecordingAndClearsPending()
        {
            ToriiUxTelemetry.Record("ss.enter");
            ToriiUxTelemetry.Enabled = false;
            ToriiUxTelemetry.Record("mods.open");

            var (events, sessionFirst) = ToriiUxTelemetry.DrainPending();
            Assert.That(events, Is.Empty);
            Assert.That(sessionFirst, Is.Empty);
        }

        [Test]
        public void TestSettingsSnapshotIncludesSongSelectFields()
        {
            using var storage = new TemporaryNativeStorage("torii-settings-telemetry-snap");
            using var config = new OsuConfigManager(storage);
            config.SetValue(OsuSetting.DisplayStarsMinimum, 3.5);
            config.SetValue(OsuSetting.DisplayStarsMaximum, 6.5);
            config.SetValue(OsuSetting.ShowConvertedBeatmaps, false);

            var snap = ToriiSettingsTelemetryCollector.BuildSnapshot(config, null, "2026.1202.2-torii");

            Assert.That(snap.InstallHash, Has.Length.EqualTo(64));
            Assert.That(snap.Stream, Is.EqualTo("torii"));
            Assert.That(snap.Settings["ss_stars_min"], Is.EqualTo(3.5));
            Assert.That(snap.Settings["ss_stars_max"], Is.EqualTo(6.5));
            Assert.That(snap.Settings["ss_show_converts"], Is.EqualTo(false));
            Assert.That(snap.Settings.ContainsKey("ss_sort_mode"), Is.True);
            Assert.That(snap.Settings.ContainsKey("ss_group_mode"), Is.True);
            Assert.That(snap.Settings.ContainsKey("auto_device_audio_offset"), Is.True);
        }
    }
}
