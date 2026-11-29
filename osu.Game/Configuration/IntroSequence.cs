// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Localisation;
using osu.Game.Localisation;

namespace osu.Game.Configuration
{
    public enum IntroSequence
    {
        [LocalisableDescription(typeof(UserInterfaceStrings), nameof(UserInterfaceStrings.IntroShrineHorizon))]
        Circles,

        [LocalisableDescription(typeof(UserInterfaceStrings), nameof(UserInterfaceStrings.IntroNeonLantern))]
        NeonLantern,

        [LocalisableDescription(typeof(UserInterfaceStrings), nameof(UserInterfaceStrings.IntroSakuraDrift))]
        Welcome,

        [LocalisableDescription(typeof(UserInterfaceStrings), nameof(UserInterfaceStrings.IntroRandom))]
        Random
    }
}
