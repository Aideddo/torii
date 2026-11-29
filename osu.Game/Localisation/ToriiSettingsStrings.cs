// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Localisation;

namespace osu.Game.Localisation
{
    public static class ToriiSettingsStrings
    {
        private const string prefix = @"osu.Game.Resources.Localisation.ToriiSettings";

        public static LocalisableString DataSourceHeader => new TranslatableString(getKey(@"data_source_header"), @"Torii data source");

        public static LocalisableString FirstRunHeader => new TranslatableString(getKey(@"first_run_header"), @"Welcome to Torii");

        public static LocalisableString FirstRunDescription => new TranslatableString(getKey(@"first_run_description"), @"Choose where Torii stores your beatmaps, skins, scores, and collections. You can start fresh with Torii's own folder, or point Torii at an existing compatible data folder on your computer.");

        public static LocalisableString FirstRunSharedFolderNote => new TranslatableString(getKey(@"first_run_shared_folder_note"), @"Torii will read and save your data directly in the selected folder.");

        public static LocalisableString DetectedLazerFolder(string path) => new TranslatableString(getKey(@"detected_lazer_folder"), "Selected data folder:\n{0}", path);

        public static LocalisableString NoDetectedLazerFolder => new TranslatableString(getKey(@"no_detected_lazer_folder"), @"Choose where Torii stores your beatmaps, skins, scores, and collections. You can point Torii at an existing compatible data folder on your computer, or start fresh with Torii's own folder.");

        public static LocalisableString FolderSelectorLabel => new TranslatableString(getKey(@"folder_selector_label"), @"Existing data folder");

        public static LocalisableString FolderSelectorPlaceholder => new TranslatableString(getKey(@"folder_selector_placeholder"), @"Choose the folder that contains client.realm");

        public static LocalisableString UseDetectedLazerFolder => new TranslatableString(getKey(@"use_detected_lazer_folder"), @"Use selected data folder");

        public static LocalisableString UseSelectedLazerFolder => new TranslatableString(getKey(@"use_selected_lazer_folder"), @"Use this folder");

        public static LocalisableString KeepPortable => new TranslatableString(getKey(@"keep_portable"), @"Start fresh");

        public static LocalisableString StartFreshRecommended => new TranslatableString(getKey(@"start_fresh_recommended"), @"Start Fresh! (Recommended)");

        public static LocalisableString StartFreshNotice => new TranslatableString(getKey(@"start_fresh_notice"), @"Recommended: Start Fresh! Give Torii its own clean data folder so it won't interfere or conflict with another client. You can drag and drop beatmaps or skins anytime, or import later in Settings.");

        public static LocalisableString ExistingFolderWarningNotice => new TranslatableString(getKey(@"existing_folder_warning_notice"), @"Importing from another compatible client should normally work, though compatibility is not guaranteed and may occasionally cause issues. Starting fresh is strongly recommended.");

        public static LocalisableString ImportAnotherLazerFolder => new TranslatableString(getKey(@"import_another_lazer_folder"), @"Choose a different data folder");

        public static LocalisableString ChooseLazerFolderManually => new TranslatableString(getKey(@"choose_lazer_folder_manually"), @"Choose an existing data folder");

        public static LocalisableString StayFreshInstead => new TranslatableString(getKey(@"stay_fresh_instead"), @"Never mind, start fresh");

        public static LocalisableString SkipFirstRunSetup => new TranslatableString(getKey(@"skip_first_run_setup"), @"Skip for now");

        public static LocalisableString ChangeLaterInSettings => new TranslatableString(getKey(@"change_later_in_settings"), @"You can change this later from Settings > Torii.");

        public static LocalisableString InvalidLazerFolder => new TranslatableString(getKey(@"invalid_lazer_folder"), @"That folder does not look like a valid data folder. Choose the folder that contains client.realm.");

        public static LocalisableString CurrentModePortable => new TranslatableString(getKey(@"current_mode_portable"), @"Current mode: portable Torii data");

        public static LocalisableString CurrentModeLinked(string path) => new TranslatableString(getKey(@"current_mode_linked"), @"Current mode: linked to {0}", path);

        public static LocalisableString OpenActiveDataFolder => new TranslatableString(getKey(@"open_active_data_folder"), @"Open active data folder");

        public static LocalisableString ConfigureLazerDataFolder => new TranslatableString(getKey(@"configure_lazer_data_folder"), @"Link to existing data folder");

        public static LocalisableString ManageDataSource => new TranslatableString(getKey(@"manage_data_source"), @"Manage Torii data source");

        public static LocalisableString SwitchToPortableMode => new TranslatableString(getKey(@"switch_to_portable_mode"), @"Switch back to portable Torii data");

        public static LocalisableString SwitchToPortableModeDescription => new TranslatableString(getKey(@"switch_to_portable_mode_description"), @"Torii will close and use its own portable data folder again on next launch.");

        public static LocalisableString LinkLazerDataFolderDescription => new TranslatableString(getKey(@"link_lazer_data_folder_description"), @"Pick an existing data folder. Torii will close and use it on next launch.");

        public static LocalisableString ContinueSetup => new TranslatableString(getKey(@"continue_setup"), @"Continue setup");

        public static LocalisableString PickLazerFolderHeader => new TranslatableString(getKey(@"pick_lazer_folder_header"), @"Select your data folder");

        public static LocalisableString PickLazerFolderDescription => new TranslatableString(getKey(@"pick_lazer_folder_description"), @"Browse to the data folder you want Torii to use (the folder that contains client.realm). Nothing is copied or moved: Torii reads and saves your data directly in that folder.");

        public static LocalisableString SkipBreaks => new TranslatableString(getKey(@"skip_breaks"), @"Skip breaks mid-map");

        public static LocalisableString SkipBreaksHint => new TranslatableString(getKey(@"skip_breaks_hint"), @"Show a SKIP button during a map's break periods so you can fast-forward past long breaks instead of waiting. The score is unaffected (breaks contain no notes).");

        public static LocalisableString SkipBreaksSingleConfirmation => new TranslatableString(getKey(@"skip_breaks_single_confirmation"), @"Skip breaks with a single confirmation");

        public static LocalisableString SkipBreaksSingleConfirmationHint => new TranslatableString(getKey(@"skip_breaks_single_confirmation_hint"), @"When on, the mid-map skip button activates on a single press. When off, it asks for a quick second press first so an accidental tap can't pull you out of a break.");

        public static LocalisableString ConstantHitsoundVolume => new TranslatableString(getKey(@"constant_hitsound_volume"), @"Constant hitsound volume");

        public static LocalisableString ConstantHitsoundVolumeHint => new TranslatableString(getKey(@"constant_hitsound_volume_hint"), @"Play click hitsounds (circles, slider and hold heads) at full volume, ignoring the beatmap's volume changes. Slider tails, repeats and ticks keep the map's volume, since silencing those is usually an intentional part of the map. Audio only, scoring is unaffected.");

        // ── First-time mid-map skip briefing popup ──
        public static LocalisableString SkipBreakBriefingTitle => new TranslatableString(getKey(@"skip_break_briefing_title"), @"You can skip breaks now");

        public static LocalisableString SkipBreakBriefingBody => new TranslatableString(getKey(@"skip_break_briefing_body"), "We added a button that skips long mid-map breaks. To make sure you don't accidentally skip one and end up in a rough spot, skipping takes a quick double press for now, and this is a one-time warning to let you know.\n\nPrefer a single press? Turn it on below (or later in Settings > Torii > Gameplay). You'll only see this once.");

        public static LocalisableString SkipBreakBriefingInlineTip => new TranslatableString(getKey(@"skip_break_briefing_inline_tip"), @"No need to open settings, flip it right here:");

        public static LocalisableString SkipBreakBriefingDismiss => new TranslatableString(getKey(@"skip_break_briefing_dismiss"), @"Got it, back to the map");

        private static string getKey(string key) => $@"{prefix}:{key}";
    }
}
