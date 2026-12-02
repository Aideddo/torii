// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Game.Overlays.Dialog;

namespace osu.Game.Overlays.Settings.Sections.General
{
    /// <summary>
    /// Irreversible confirmation dialog for switching a Torii installation's Realm database
    /// from schema v52 to schema v53 (Tachyon compatibility and recovery).
    /// Uses <see cref="DangerousActionDialog"/> so the player must hold the confirmation button.
    /// </summary>
    public partial class SwitchRealmV53Dialog : DangerousActionDialog
    {
        public SwitchRealmV53Dialog(long? recoverableBackupBytes, Action onConfirm)
        {
            HeaderText = @"PLEASE READ CAREFULLY BEFORE CONTINUING";

            string backupLine = recoverableBackupBytes.HasValue
                ? $"A recoverable newer database backup was found in your folder ({recoverableBackupBytes.Value / (1024d * 1024d):0.0} MB). Switching will back up both files and restore your maps, skins, and scores on next launch."
                : "No newer database backup was detected right now. Switching will back up your current database and upgrade it from v52 to v53 on next launch.";

            BodyText =
                "THIS ACTION IS PERMANENT AND CANNOT BE REVERTED.\n\n"
                + "Only use this if you opened the other circle-clicking game's Tachyon release on the same data folder and lost your maps in Torii.\n\n"
                + "IMPORTANT: Once you switch to database v53, if you share this folder with the other circle-clicking game, you will ONLY be able to play it on its Tachyon release and NOT on its main release anymore.\n\n"
                + backupLine + "\n\n"
                + "Torii will close cleanly after you confirm. Reopen Torii to finish the switch automatically.";

            DangerousAction = onConfirm;

            Buttons = new PopupDialogButton[]
            {
                new PopupDialogDangerousButton
                {
                    Text = @"I read everything - switch to v53 & close Torii",
                    Action = () => DangerousAction?.Invoke()
                },
                new PopupDialogCancelButton
                {
                    Text = @"Cancel (stay on v52)",
                    Action = () => CancelAction?.Invoke()
                }
            };
        }
    }
}
