// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Overlays.Settings.Entries;

namespace osu.Game.Overlays.Settings.Sections.Torii
{
    /// <summary>
    /// torii: opciones de performance / graphics. potato mode (preset agresivo, restart) y el rate de
    /// los threads input/audio (tambien espejado en Settings -> Graphics -> Renderer, mismo bindable).
    /// </summary>
    public partial class ToriiGraphicsSettings : SettingsSubsection
    {
        protected override LocalisableString Header => "Graphics";

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            Children = new Drawable[]
            {
                new PotatoModeToggleAndRestart(),
                new LightweightInterfaceToggleAndRestart(),
                CreateItem(new EnumDropdownEntry<ToriiInputAudioHzMode>
                {
                    Caption = "Input/audio thread rate",
                    HintText = "How fast the input, audio and update threads run. Higher rates suit high-polling-rate mice (e.g. 8000 Hz) but cost more CPU. 2000 Hz is a safe default. Applies instantly.",
                    Current = config.GetBindable<ToriiInputAudioHzMode>(OsuSetting.ToriiInputAudioHz),
                    Keywords = new[] { @"hz", @"polling", @"rate", @"input", @"audio", @"thread", @"latency", @"8000", @"performance" },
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
            };
        }
    }
}
