// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Overlays.Settings.Entries;

namespace osu.Game.Overlays.Settings.Sections.DebugSettings
{
    public partial class TelemetrySettings : SettingsSubsection
    {
        protected override LocalisableString Header => @"Telemetry";

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            Children = new Drawable[]
            {
                CreateItem(new CheckboxEntry
                {
                    Caption = @"Share anonymous usage telemetry",
                    HintText = @"Helps improve Torii menus and features by sending anonymous UI button counts and settings snapshots outside gameplay. No user IDs, beatmap names, or personal data are collected.",
                    Current = config.GetBindable<bool>(OsuSetting.ToriiShareAnonymousTelemetry),
                    Keywords = new[] { @"telemetry", @"telemetria", @"analytics", @"privacy", @"privacidad", @"anonymous", @"anonima", @"usage" },
                }),
            };
        }
    }
}
