// Copyright (c) ppy Pty Ltd <contact@ppy.sh> & GooGuTeam. Licensed under the MIT Licence.
// See the LICENCE & LICENCE-OSU file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Localisation;
using osu.Framework.Platform;
using osu.Framework.Screens;
using osu.Game.Database;
using osu.Game.Localisation;
using osu.Game.Overlays.Settings.Sections.Maintenance;
using osu.Game.Overlays.Settings.Entries;

namespace osu.Game.Overlays.Settings.Sections.General
{
    public partial class InstallationSettings : SettingsSubsection
    {
        protected override LocalisableString Header => GeneralSettingsStrings.InstallationHeader;

        [Resolved]
        private OsuGame? game { get; set; }

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private IDialogOverlay? dialogOverlay { get; set; }

        [Resolved]
        private GameHost host { get; set; } = null!;

        [BackgroundDependencyLoader]
        private void load(Storage storage)
        {
            Add(CreateItem(new ButtonEntry
            {
                Caption = GeneralSettingsStrings.OpenOsuFolder,
                Keywords = new[] { @"logs", @"files", @"access", "directory" },
                Action = () => storage.PresentExternally(),
            }));

            Add(CreateItem(new ButtonEntry
            {
                Caption = GeneralSettingsStrings.ChangeFolderLocation,
                Action = () => game?.PerformFromScreen(menu => menu.Push(new MigrationSelectScreen())),
                Dangerous = true,
            }));

            // This is a temporary stand-in until we have a setup for `SettingsItemV2` which can handle buttons.
            Add(CreateItem(new NoteEntry
            {
                AttachedToPrevious = true,
                Note =
                {
                    Value = new SettingsNote.Data(GeneralSettingsStrings.ChangeFolderLocationTooltip, SettingsNote.Type.Informational)
                }
            }));

            if (realm.IsSchemaV53)
            {
                Add(CreateItem(new NoteEntry
                {
                    Note =
                    {
                        Value = new SettingsNote.Data(
                            @"Database schema: v53 (Tachyon-compatible, permanent). Pre-switch backups remain safely stored in your Torii folder.",
                            SettingsNote.Type.Informational)
                    }
                }));
            }
            else
            {
                bool hasBackup = realm.TryGetNewerVersionBackupSize(out long backupBytes);
                string backupHint = hasBackup
                    ? $" Recoverable backup detected ({backupBytes / (1024d * 1024d):0.0} MB). Permanent one-way switch."
                    : " Permanent one-way switch - DO NOT click unless you use Tachyon.";

                Add(CreateItem(new ButtonEntry
                {
                    Caption = @"Switch to database v53 (Tachyon recovery)",
                    Keywords = new[] { @"tachyon", @"realm", @"v53", @"53", @"maps", @"lost", @"missing", @"database", @"schema" },
                    Dangerous = true,
                    Action = () =>
                    {
                        long? bytes = realm.TryGetNewerVersionBackupSize(out long currentBytes) ? currentBytes : null;
                        dialogOverlay?.Push(new SwitchRealmV53Dialog(bytes, () =>
                        {
                            realm.EnableSchemaV53AndScheduleRecovery();
                            host.Exit();
                        }));
                    },
                }));

                Add(CreateItem(new NoteEntry
                {
                    AttachedToPrevious = true,
                    Note =
                    {
                        Value = new SettingsNote.Data(
                            "THIS BUTTON STANDS FOR: \"I SWITCHED TO TACHYON AND NOW I LOST ALL MY MAPS IN TORII AND WANT TO PLAY HERE WITH MY MAPS.\""
                            + backupHint,
                            SettingsNote.Type.Warning)
                    }
                }));
            }
        }
    }
}
