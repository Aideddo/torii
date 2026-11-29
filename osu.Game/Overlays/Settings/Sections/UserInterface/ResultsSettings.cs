// Copyright (c) GooGuTeam. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Localisation;
using osu.Game.Overlays.Settings.Entries;

namespace osu.Game.Overlays.Settings.Sections.UserInterface
{
    public partial class ResultsSettings : SettingsSubsection
    {
        protected override LocalisableString Header => UserInterfaceStrings.ResultsHeader;

        private Bindable<bool> v2Results = null!;
        private readonly Bindable<ResultsScreenStyle> style = new Bindable<ResultsScreenStyle>();
        private bool syncingStyle;

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            v2Results = config.GetBindable<bool>(OsuSetting.UseV2ResultsScreen);

            Children = new Drawable[]
            {
                CreateItem(new EnumDropdownEntry<ResultsScreenStyle>
                {
                    Caption = UserInterfaceStrings.ResultsScreenStyle,
                    HintText = "Choose a results layout.",
                    Current = style,
                    Keywords = new[] { @"results", @"ranking", @"score", @"modern", @"layout" },
                }),
            };

            v2Results.BindValueChanged(_ => syncStyle(), true);
            style.BindValueChanged(e =>
            {
                if (syncingStyle)
                    return;

                syncingStyle = true;
                v2Results.Value = e.NewValue == ResultsScreenStyle.V2;
                syncingStyle = false;
            });
        }

        private void syncStyle()
        {
            if (syncingStyle)
                return;

            syncingStyle = true;
            style.Value = v2Results.Value ? ResultsScreenStyle.V2 : ResultsScreenStyle.Default;
            syncingStyle = false;
        }
    }
}
