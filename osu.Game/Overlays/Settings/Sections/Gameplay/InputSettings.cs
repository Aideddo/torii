// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Localisation;
using osu.Game.Overlays.Settings.Entries;

namespace osu.Game.Overlays.Settings.Sections.Gameplay
{
    public partial class InputSettings : SettingsSubsection
    {
        protected override LocalisableString Header => GameplaySettingsStrings.InputHeader;

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            Children = new Drawable[]
            {
                CreateItem(new SliderEntry<float>
                {
                    Caption = SkinSettingsStrings.GameplayCursorSize,
                    Current = config.GetBindable<float>(OsuSetting.GameplayCursorSize),
                    KeyboardStep = 0.01f,
                    LabelFormat = v => $"{v:0.##}x"
                }),
                CreateItem(new CheckboxEntry
                {
                    Caption = SkinSettingsStrings.AutoCursorSize,
                    Current = config.GetBindable<bool>(OsuSetting.AutoCursorSize)
                }),
                CreateItem(new CheckboxEntry
                {
                    Caption = "Cursor motion blur",
                    HintText = "Adds real-time replay-renderer style optical motion blur to the cursor along its high-frequency path with zero added input delay.",
                    Current = config.GetBindable<bool>(OsuSetting.ToriiCursorMotionBlur),
                    Keywords = new[] { @"cursor", @"blur", @"motion", @"trail", @"danser", @"ordr", @"replay", @"smooth", @"torii" },
                }),
                CreateItem(new SliderEntry<float>
                {
                    Caption = "Cursor motion blur strength",
                    HintText = "Controls the virtual shutter exposure duration (100% ≈ 22ms, up to 400% / 88ms). Higher values create longer, smoother streaks on fast jumps with zero added input delay.",
                    Current = config.GetBindable<float>(OsuSetting.ToriiCursorMotionBlurStrength),
                    KeyboardStep = 0.05f,
                    LabelFormat = v => $"{v * 100f:0}% ({v * 22f:0.#}ms)",
                    Keywords = new[] { @"cursor", @"blur", @"motion", @"shutter", @"strength", @"danser", @"replay", @"torii" },
                }),
                CreateItem(new CheckboxEntry
                {
                    Caption = "Cursor motion blur in menus",
                    HintText = "Also apply real-time cursor motion blur to the menu cursor outside of gameplay.",
                    Current = config.GetBindable<bool>(OsuSetting.ToriiCursorMotionBlurInMenus),
                    Keywords = new[] { @"cursor", @"blur", @"motion", @"menu", @"menus", @"torii" },
                }),
                CreateItem(new CheckboxEntry
                {
                    Caption = SkinSettingsStrings.GameplayCursorDuringTouch,
                    Current = config.GetBindable<bool>(OsuSetting.GameplayCursorDuringTouch),
                    Keywords = new[] { @"touchscreen" },
                }),
            };

            if (RuntimeInfo.OS == RuntimeInfo.Platform.Windows)
            {
                Add(CreateItem(new CheckboxEntry
                {
                    Caption = GameplaySettingsStrings.DisableWinKey,
                    Current = config.GetBindable<bool>(OsuSetting.GameplayDisableWinKey)
                }));
            }
        }
    }
}
