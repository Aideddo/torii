// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using JetBrains.Annotations;

namespace osu.Game.Screens.Menu
{
    public partial class IntroLantern : IntroCircles
    {
        protected override string BeatmapHash => "e993d609f8c77c0a9ce7d787df764847e9c6227c0222be8360df7baa5557d3eb";

        protected override string BeatmapFile => "torii_theme_b.osz";

        protected override string? ExpectedToriiAudioFile => "torii_theme_b.ogg";

        public IntroLantern([CanBeNull] Func<MainMenu> createNextScreen = null)
            : base(createNextScreen)
        {
        }
    }
}
