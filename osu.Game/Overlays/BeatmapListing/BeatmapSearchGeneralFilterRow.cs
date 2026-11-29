// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Extensions;
using osu.Game.Graphics;
using osu.Game.Localisation;
using osu.Game.Online.API;
using osu.Game.Overlays.Dialog;
using osu.Game.Resources.Localisation.Web;
using osu.Game.Rulesets;
using osu.Game.Utils;
using osuTK.Graphics;
using WebCommonStrings = osu.Game.Resources.Localisation.Web.CommonStrings;

namespace osu.Game.Overlays.BeatmapListing
{
    public partial class BeatmapSearchGeneralFilterRow : BeatmapSearchMultipleSelectionFilterRow<SearchGeneral>
    {
        public readonly IBindable<RulesetInfo> Ruleset = new Bindable<RulesetInfo>();

        public BeatmapSearchGeneralFilterRow()
            : base(BeatmapsStrings.ListingSearchFiltersGeneral)
        {
        }

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            // Torii: clear legacy Featured Artists filter preference once if still persisted.
            if (config.Get<bool>(OsuSetting.BeatmapListingFeaturedArtistFilter))
                config.SetValue(OsuSetting.BeatmapListingFeaturedArtistFilter, false);
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            Current.Remove(SearchGeneral.FeaturedArtists);
        }

        protected override MultipleSelectionFilter CreateMultipleSelectionFilter() => new GeneralFilter
        {
            Ruleset = { BindTarget = Ruleset }
        };

        private partial class GeneralFilter : MultipleSelectionFilter
        {
            public readonly IBindable<RulesetInfo> Ruleset = new Bindable<RulesetInfo>();

            // Torii: omit FeaturedArtists completely so the flow layout doesn't leave an empty gap.
            protected override IEnumerable<SearchGeneral> GetValues() =>
                base.GetValues().Where(v => v != SearchGeneral.FeaturedArtists);

            protected override MultipleSelectionFilterTabItem CreateTabItem(SearchGeneral value)
            {
                switch (value)
                {
                    case SearchGeneral.Recommended:
                        return new RecommendedDifficultyTabItem
                        {
                            Ruleset = { BindTarget = Ruleset }
                        };

                    case SearchGeneral.ToriiExclusive:
                        return new ToriiExclusiveTabItem();

                    case SearchGeneral.AiGenerated:
                        return new AiGeneratedTabItem();

                    default:
                        return new MultipleSelectionFilterTabItem(value);
                }
            }
        }

        private partial class RecommendedDifficultyTabItem : MultipleSelectionFilterTabItem
        {
            public readonly IBindable<RulesetInfo> Ruleset = new Bindable<RulesetInfo>();

            [Resolved]
            private DifficultyRecommender? recommender { get; set; }

            [Resolved]
            private IAPIProvider api { get; set; } = null!;

            [Resolved]
            private RulesetStore rulesets { get; set; } = null!;

            public RecommendedDifficultyTabItem()
                : base(SearchGeneral.Recommended)
            {
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                if (recommender != null)
                    recommender.StarRatingUpdated += updateText;

                Ruleset.BindValueChanged(_ => updateText(), true);
            }

            private void updateText()
            {
                // fallback to profile default game mode if beatmap listing mode filter is set to Any
                // TODO: find a way to update `PlayMode` when the profile default game mode has changed
                RulesetInfo? ruleset = Ruleset.Value.IsLegacyRuleset() ? Ruleset.Value : rulesets.GetRuleset(api.LocalUser.Value.PlayMode);

                if (ruleset == null) return;

                double? starRating = recommender?.GetRecommendedStarRatingFor(ruleset);

                if (starRating != null)
                    Text.Text = LocalisableString.Interpolate($"{Value.GetLocalisableDescription()} ({starRating.Value.FormatStarRating()})");
                else
                    Text.Text = Value.GetLocalisableDescription();
            }

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);

                if (recommender != null)
                    recommender.StarRatingUpdated -= updateText;
            }
        }

        /// <summary>torii: los mapas subidos aca. Prendido: apagalo para no verlos.</summary>
        private partial class ToriiExclusiveTabItem : MultipleSelectionFilterTabItem, IHasTooltip
        {
            [Resolved]
            private OsuColour colours { get; set; } = null!;

            [Resolved]
            private OsuConfigManager config { get; set; } = null!;

            public LocalisableString TooltipText => @"Maps uploaded directly to Torii. Turn this off to hide them from the listing.";

            public ToriiExclusiveTabItem()
                : base(SearchGeneral.ToriiExclusive)
            {
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                config.BindWith(OsuSetting.BeatmapListingToriiFilter, Active);
            }

            protected override Color4 ColourNormal => colours.Red1;
            protected override Color4 ColourActive => colours.Red2;
        }

        /// <summary>torii: los generados con Mapperatorinator, de aca o de bancho.</summary>
        private partial class AiGeneratedTabItem : MultipleSelectionFilterTabItem, IHasTooltip
        {
            [Resolved]
            private OsuColour colours { get; set; } = null!;

            [Resolved]
            private OsuConfigManager config { get; set; } = null!;

            public LocalisableString TooltipText => @"Maps generated with Mapperatorinator. Turn this off to hide them from the listing.";

            public AiGeneratedTabItem()
                : base(SearchGeneral.AiGenerated)
            {
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                config.BindWith(OsuSetting.BeatmapListingAiFilter, Active);
            }

            protected override Color4 ColourNormal => colours.Blue1;
            protected override Color4 ColourActive => colours.Blue2;
        }
    }
}
