// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Effects;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.API;
using osu.Game.Overlays.ReplayRender;
using osu.Game.Scoring;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Screens.Ranking
{
    /// <summary>
    /// Boton Torii de la results screen: deja elegir entre render local (Torii.ReplayRenderer)
    /// o remoto via o!rdr (issou.best).
    /// </summary>
    public partial class RenderVideoButton : GrayButton, IHasPopover
    {
        public readonly Bindable<ScoreInfo?> Score = new Bindable<ScoreInfo?>();

        [Resolved(canBeNull: true)]
        private ReplayRenderOverlay renderOverlay { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private OrdrReplayRenderOverlay? ordrRenderOverlay { get; set; }

        [Resolved(canBeNull: true)]
        private ScoreManager? scoreManager { get; set; }

        [Resolved(canBeNull: true)]
        private IAPIProvider? api { get; set; }

        public RenderVideoButton(ScoreInfo? score = null)
            : base(FontAwesome.Solid.Video)
        {
            Score.Value = score;
            Size = new Vector2(50, 30);
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            TooltipText = "Render to video (local or issou)";

            Background.Colour = new Color4(88, 22, 32, 255);
            Icon.Colour = new Color4(255, 160, 175, 255);

            Masking = true;
            CornerRadius = 10;
            CornerExponent = 2.5f;
            BorderThickness = 1.5f;
            BorderColour = new Color4(235, 80, 104, 200);
            EdgeEffect = new EdgeEffectParameters
            {
                Type = EdgeEffectType.Glow,
                Colour = new Color4(235, 80, 104, 90),
                Radius = 8,
                Roundness = 10,
            };

            Action = () =>
            {
                if (isRenderable(Score.Value))
                    this.ShowPopover();
            };

            Score.BindValueChanged(_ => updateVisibility(), true);
        }

        public Popover GetPopover() => new RenderModePopover(Score.Value, isRenderable(Score.Value), renderOverlay, ordrRenderOverlay, api);

        private bool isRenderable(ScoreInfo? score) =>
            score != null && (score.OnlineID > 0 || score.HasOnlineReplay || score.Files.Count > 0 || (scoreManager != null && scoreManager.IsAvailableLocally(score)));

        private void updateVisibility()
        {
            bool renderable = isRenderable(Score.Value);
            this.FadeTo(renderable ? 1 : 0, 150, Easing.OutQuint);
        }

        private partial class RenderModePopover : OsuPopover
        {
            public RenderModePopover(
                ScoreInfo? score,
                bool isLocalRenderable,
                ReplayRenderOverlay? renderOverlay,
                OrdrReplayRenderOverlay? ordrRenderOverlay,
                IAPIProvider? api)
            {
                bool isIssouRenderable = score?.OnlineID > 0 && api?.IsLoggedIn == true;

                Content.Padding = new MarginPadding(6);

                Child = new FillFlowContainer
                {
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(4),
                    Children = new Drawable[]
                    {
                        new V2ResultsFooter.ReplayOptionButton("Render locally", FontAwesome.Solid.Video, Color4Extensions.FromHex("#EB5068"))
                        {
                            Action = () =>
                            {
                                this.HidePopover();
                                if (isLocalRenderable && score != null)
                                    renderOverlay?.ShowFor(score);
                            },
                            Enabled = { Value = isLocalRenderable },
                            TooltipText = isLocalRenderable ? "Save replay & render to video locally" : "Replay unavailable",
                        },
                        new V2ResultsFooter.ReplayOptionButton("Render with issou", FontAwesome.Solid.CloudUploadAlt, Color4Extensions.FromHex("#E85A9B"))
                        {
                            Action = () =>
                            {
                                this.HidePopover();
                                if (isIssouRenderable && score != null)
                                    ordrRenderOverlay?.ShowFor(score);
                            },
                            Enabled = { Value = isIssouRenderable },
                            TooltipText = isIssouRenderable
                                ? "Render replay remotely via o!rdr (issou.best)"
                                : (score?.OnlineID > 0 ? "Sign in to render with issou" : "Replay must be submitted online to render with issou"),
                        },
                    },
                };
            }
        }
    }
}
