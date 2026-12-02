// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Platform;
using osu.Game.Audio;
using osu.Game.Configuration;

namespace osu.Game.Tests.NonVisual
{
    [TestFixture]
    public partial class ToriiAutoAudioOffsetTest
    {
        [TestCase(22.0, true, RuntimeInfo.Platform.Windows, -12.0)]
        [TestCase(10.0, true, RuntimeInfo.Platform.Windows, 0.0)]
        [TestCase(5.33, true, RuntimeInfo.Platform.Windows, 5.0)]
        [TestCase(3.0, true, RuntimeInfo.Platform.Windows, 7.0)]
        [TestCase(20.0, false, RuntimeInfo.Platform.Windows, -35.0)]
        [TestCase(5.0, true, RuntimeInfo.Platform.Linux, -5.0)]
        [TestCase(12.0, true, RuntimeInfo.Platform.macOS, -12.0)]
        public void TestFormulaAcrossDevicesAndModes(double latencyMs, bool wasapi, RuntimeInfo.Platform os, double expected)
        {
            Assert.That(ToriiAutoAudioOffsetController.TryComputeRecommendedOffset(latencyMs, wasapi, os, out double offset), Is.True);
            Assert.That(offset, Is.EqualTo(expected));
        }

        [Test]
        public void TestInvalidLatencyIsIgnored()
        {
            Assert.That(ToriiAutoAudioOffsetController.TryComputeRecommendedOffset(0, true, RuntimeInfo.Platform.Windows, out _), Is.False);
            Assert.That(ToriiAutoAudioOffsetController.TryComputeRecommendedOffset(-5, true, RuntimeInfo.Platform.Windows, out _), Is.False);
            Assert.That(ToriiAutoAudioOffsetController.TryComputeRecommendedOffset(double.NaN, true, RuntimeInfo.Platform.Windows, out _), Is.False);
        }

        [Test]
        public void TestToggleSavesAppliesTracksDeviceSwitchAndRestores()
        {
            using HeadlessGameHost host = new CleanRunHeadlessGameHost(callingMethodName: nameof(TestToggleSavesAppliesTracksDeviceSwitchAndRestores));
            host.Run(new TestGame());
        }

        private partial class TestGame : Framework.Game
        {
            private OsuConfigManager config = null!;
            private DependencyContainer dependencies = null!;
            private readonly Bindable<double> latency = new Bindable<double>(22.0);
            private readonly Bindable<bool> wasapi = new Bindable<bool>(true);
            private ToriiAutoAudioOffsetController controller = null!;

            protected override IReadOnlyDependencyContainer CreateChildDependencies(IReadOnlyDependencyContainer parent)
            {
                dependencies = new DependencyContainer(base.CreateChildDependencies(parent));
                config = new OsuConfigManager(Host.Storage);
                config.SetValue(OsuSetting.AudioOffset, -5.0);
                dependencies.CacheAs(config);
                return dependencies;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Add(controller = new ToriiAutoAudioOffsetController(latency, wasapi, RuntimeInfo.Platform.Windows));
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                controller.OnLoadComplete += _ =>
                {
                    // 1. Default off: leaves manual offset untouched.
                    Assert.That(config.Get<bool>(OsuSetting.ToriiAutoDeviceAudioOffset), Is.False);
                    Assert.That(config.Get<double>(OsuSetting.AudioOffset), Is.EqualTo(-5.0));

                    // 2. Enable auto-detect: snapshots -5 ms and applies -12 ms (22 ms WASAPI Shared).
                    config.SetValue(OsuSetting.ToriiAutoDeviceAudioOffset, true);
                    Assert.That(config.Get<double>(OsuSetting.ToriiSavedManualAudioOffset), Is.EqualTo(-5.0));
                    Assert.That(config.Get<double>(OsuSetting.AudioOffset), Is.EqualTo(-12.0));

                    // 3. Hot-swap to wired 5.33 ms DAC -> updates live on next update tick to +5 ms without clobbering saved -5 ms.
                    latency.Value = 5.33;
                    Schedule(() => Schedule(() =>
                    {
                        Assert.That(config.Get<double>(OsuSetting.AudioOffset), Is.EqualTo(5.0));
                        Assert.That(config.Get<double>(OsuSetting.ToriiSavedManualAudioOffset), Is.EqualTo(-5.0));

                        // 4. Disable auto-detect -> restores original -5 ms.
                        config.SetValue(OsuSetting.ToriiAutoDeviceAudioOffset, false);
                        Assert.That(config.Get<double>(OsuSetting.AudioOffset), Is.EqualTo(-5.0));

                        // 5. Re-enable auto-detect (+5 ms), then manually edit slider to -9 ms -> turns auto OFF and keeps -9 ms.
                        config.SetValue(OsuSetting.ToriiAutoDeviceAudioOffset, true);
                        Assert.That(config.Get<double>(OsuSetting.AudioOffset), Is.EqualTo(5.0));
                        config.SetValue(OsuSetting.AudioOffset, -9.0);
                        Assert.That(config.Get<bool>(OsuSetting.ToriiAutoDeviceAudioOffset), Is.False);
                        Assert.That(config.Get<double>(OsuSetting.AudioOffset), Is.EqualTo(-9.0));

                        Exit();
                    }));
                };
            }
        }
    }
}
