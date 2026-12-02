// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Testing;
using osu.Game.Graphics;
using osu.Game.Graphics.Backgrounds;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Tests.Torii
{
    [TestFixture]
    public partial class ToriiBackgroundDimBypassTest
    {
        [Test]
        public void TestBackgroundDimAppliesWhenBlurReturnsToZeroAndBypassActivates()
        {
            using var host = new CleanRunHeadlessGameHost(callingMethodName: nameof(TestBackgroundDimAppliesWhenBlurReturnsToZeroAndBypassActivates));

            Color4 colourWhileBlurred = default;
            Color4 colourWhenBypassedBlack = default;
            Color4 colourWhenBypassedBreak = default;
            Color4 colourAfterReBlur = default;

            var game = new DimTestGame(
                onResults: (blurred, bypassedBlack, bypassedBreak, reBlurred) =>
                {
                    colourWhileBlurred = blurred;
                    colourWhenBypassedBlack = bypassedBlack;
                    colourWhenBypassedBreak = bypassedBreak;
                    colourAfterReBlur = reBlurred;
                });

            host.Run(game);

            Assert.That(colourWhileBlurred, Is.EqualTo(Color4.White),
                "While blurred (not bypassed), child Sprite must stay White so FBO blit applies dim once.");
            Assert.That(colourWhenBypassedBlack, Is.EqualTo(Color4.Black),
                "When blur drops to 0% and Bypass activates, Sprite must inherit ancestor 100% dim colour.");
            Color4 expectedBreak = OsuColour.Gray(0.3f);
            Assert.That(colourWhenBypassedBreak.R, Is.EqualTo(expectedBreak.R).Within(0.01f));
            Assert.That(colourWhenBypassedBreak.G, Is.EqualTo(expectedBreak.G).Within(0.01f));
            Assert.That(colourWhenBypassedBreak.B, Is.EqualTo(expectedBreak.B).Within(0.01f));
            Assert.That(colourAfterReBlur, Is.EqualTo(Color4.White),
                "When Bypass turns back off, Sprite must return to White to prevent double-dimming.");
        }

        private partial class DimTestGame : OsuGameBase
        {
            private readonly Action<Color4, Color4, Color4, Color4> onResults;

            public DimTestGame(Action<Color4, Color4, Color4, Color4> onResults)
            {
                this.onResults = onResults;
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                var dimContainer = new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black,
                };

                var background = new Background();
                dimContainer.Add(background);
                Add(dimContainer);

                int step = 0;
                Color4 blurred = default;
                Color4 bypassedBlack = default;
                Color4 bypassedBreak = default;

                Scheduler.AddDelayed(() =>
                {
                    switch (step++)
                    {
                        case 0:
                            // Song Select: blur > 0 creates internal BufferedContainer (Bypass = false).
                            background.BlurTo(new Vector2(20f));
                            break;

                        case 1:
                            blurred = background.Sprite.DrawColourInfo.Colour.TopLeft.SRGB;
                            // Gameplay with 0% blur: Bypass becomes true.
                            background.BlurTo(Vector2.Zero);
                            break;

                        case 2:
                            bypassedBlack = background.Sprite.DrawColourInfo.Colour.TopLeft.SRGB;
                            // Break lightening while Bypass is true.
                            dimContainer.Colour = OsuColour.Gray(0.3f);
                            break;

                        case 3:
                            bypassedBreak = background.Sprite.DrawColourInfo.Colour.TopLeft.SRGB;
                            // Return to Song Select: blur > 0 disables Bypass.
                            background.BlurTo(new Vector2(20f));
                            break;

                        case 4:
                            Color4 reBlurred = background.Sprite.DrawColourInfo.Colour.TopLeft.SRGB;
                            onResults(blurred, bypassedBlack, bypassedBreak, reBlurred);
                            Exit();
                            break;
                    }
                }, 20, repeat: true);
            }
        }
    }
}
