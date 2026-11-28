// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Allocation;
using osu.Framework.Extensions.LocalisationExtensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Game.Configuration;
using osu.Game.Localisation;
using osu.Game.Overlays;
using osu.Game.Screens.Footer;
using osuTK.Graphics;

namespace osu.Game.Graphics.UserInterface
{
    // todo: remove this once all screens migrate to display the new game footer and back button.
    public partial class BackButton : VisibilityContainer
    {
        public Action? Action { get; init; }

        private readonly TwoLayerButton button;
        private IDisposable? customUiHueBinding;

        public BackButton(ScreenFooter.BackReceptor? receptor = null)
        {
            Size = TwoLayerButton.SIZE_EXTENDED;

            Child = button = new TwoLayerButton
            {
                Anchor = Anchor.TopLeft,
                Origin = Anchor.TopLeft,
                Text = CommonStrings.Back.ToLower(),
                Icon = OsuIcon.LeftCircle,
                Action = () => Action?.Invoke()
            };

            if (receptor == null)
            {
                // if a receptor wasn't provided, create our own locally.
                Add(receptor = new ScreenFooter.BackReceptor());
            }

            receptor.OnBackPressed = () => button.TriggerClick();
        }

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            customUiHueBinding = CustomUiHueHelper.BindHue(config, OverlayColourScheme.Red.GetHue(), CustomUiHueScope.Menu, hue =>
            {
                button.BackgroundColour = Color4.FromHsl(new osuTK.Vector4(hue / 360f, 0.72f, 0.56f, 1f));
                button.HoverColour = Color4.FromHsl(new osuTK.Vector4(hue / 360f, 0.72f, 0.44f, 1f));
            });
        }

        protected override void Dispose(bool isDisposing)
        {
            if (isDisposing)
            {
                customUiHueBinding?.Dispose();
                customUiHueBinding = null;
            }

            base.Dispose(isDisposing);
        }

        protected override void PopIn()
        {
            button.MoveToX(0, 400, Easing.OutQuint);
            button.FadeIn(150, Easing.OutQuint);
        }

        protected override void PopOut()
        {
            button.MoveToX(-TwoLayerButton.SIZE_EXTENDED.X / 2, 400, Easing.OutQuint);
            button.FadeOut(400, Easing.OutQuint);
        }
    }
}
