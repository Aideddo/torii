// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Overlays.Notifications;

namespace osu.Game.Overlays.Cosmetics
{
    /// <summary>
    /// Calmly checks for pending server-driven Torii polls when the player is on the
    /// main menu or song select (never interrupting gameplay, editor, or loaders).
    /// Each poll auto-surfaces at most once per session; if dismissed with Later/X,
    /// a single deduplicated clickable reminder stays in the top-right notification tray.
    /// </summary>
    public partial class ToriiPollWatcher : Component
    {
        private static readonly TimeSpan min_check_interval = TimeSpan.FromMinutes(10);

        [Resolved(canBeNull: true)]
        private IAPIProvider api { get; set; }

        [Resolved(canBeNull: true)]
        private ToriiPollOverlay pollOverlay { get; set; }

        [Resolved(canBeNull: true)]
        private ToriiGiftOverlay giftOverlay { get; set; }

        [Resolved(canBeNull: true)]
        private INotificationOverlay notifications { get; set; }

        private IBindable<APIState> apiState;
        private readonly HashSet<int> surfacedThisSession = new HashSet<int>();
        private readonly HashSet<int> completedThisSession = new HashSet<int>();
        private readonly Dictionary<int, SimpleNotification> pendingReminders = new Dictionary<int, SimpleNotification>();

        private DateTimeOffset lastCheckUtc = DateTimeOffset.MinValue;
        private bool busy;
        private bool onCalmScreen;
        private bool playedSinceCheck;

        [BackgroundDependencyLoader]
        private void load()
        {
            apiState = api?.State.GetBoundCopy();
            apiState?.BindValueChanged(state =>
            {
                if (state.NewValue == APIState.Online)
                {
                    lastCheckUtc = DateTimeOffset.MinValue;
                    Schedule(() =>
                    {
                        if (onCalmScreen)
                            Scheduler.AddDelayed(() => checkPending(force: true), 2400);
                    });
                }
                else if (state.NewValue == APIState.Offline)
                {
                    surfacedThisSession.Clear();
                    completedThisSession.Clear();
                    clearAllReminders();
                    lastCheckUtc = DateTimeOffset.MinValue;
                }
            }, true);
        }

        public void SetCalmScreen(bool calm)
        {
            onCalmScreen = calm;
        }

        /// <summary>Player just finished a beatmap.</summary>
        public void MarkPlayed() => playedSinceCheck = true;

        /// <summary>Player reached a calm menu screen.</summary>
        public void OnMenu()
        {
            onCalmScreen = true;

            bool force = playedSinceCheck;
            playedSinceCheck = false;

            Scheduler.AddDelayed(() => checkPending(force), 2200);
        }

        private void checkPending(bool force)
        {
            if (busy || !onCalmScreen || api?.IsLoggedIn != true || pollOverlay == null)
                return;

            // Never stack on top of another active Torii popup (gift or existing poll).
            if (pollOverlay.State.Value == Visibility.Visible || giftOverlay?.State.Value == Visibility.Visible)
                return;

            var now = DateTimeOffset.UtcNow;
            if (!force && (now - lastCheckUtc) < min_check_interval)
                return;

            busy = true;
            lastCheckUtc = now;

            var req = new GetPendingPollsRequest();
            req.Success += res => Schedule(() =>
            {
                busy = false;

                if (!onCalmScreen || pollOverlay.State.Value == Visibility.Visible || giftOverlay?.State.Value == Visibility.Visible)
                    return;

                var candidate = (res?.Polls ?? Array.Empty<APIPoll>())
                    .FirstOrDefault(p => p != null && p.Id > 0 && p.Questions?.Length > 0 && !completedThisSession.Contains(p.Id));

                if (candidate == null)
                    return;

                if (!surfacedThisSession.Add(candidate.Id))
                {
                    // Already surfaced earlier this session; keep the quiet reminder if missing.
                    if (!pendingReminders.ContainsKey(candidate.Id))
                        postReminder(candidate);
                    return;
                }

                openPoll(candidate);
            });
            req.Failure += _ => Schedule(() => busy = false);
            api.Queue(req);
        }

        private void openPoll(APIPoll poll)
        {
            pollOverlay?.Display(
                poll,
                onDeferred: postReminder,
                onCompleted: onPollCompleted,
                preview: false);
        }

        private void onPollCompleted(APIPoll poll)
        {
            if (poll == null)
                return;

            completedThisSession.Add(poll.Id);
            closeReminder(poll.Id);
        }

        private void postReminder(APIPoll poll)
        {
            if (notifications == null || poll == null || completedThisSession.Contains(poll.Id))
                return;

            closeReminder(poll.Id);

            string pts = poll.RewardPoints > 0 ? $" (+{poll.RewardPoints:N0} Torii Points)" : string.Empty;
            var notif = new SimpleNotification
            {
                Text = $"Pending survey: {poll.Title}{pts} - Click to answer",
                Icon = ToriiPollOverlay.ResolveIcon(poll.Icon),
                Activated = () =>
                {
                    openPoll(poll);
                    return true;
                },
            };

            pendingReminders[poll.Id] = notif;
            notifications.Post(notif);
        }

        private void closeReminder(int pollId)
        {
            if (pendingReminders.TryGetValue(pollId, out var existing))
            {
                existing.Close(false);
                pendingReminders.Remove(pollId);
            }
        }

        private void clearAllReminders()
        {
            foreach (var notif in pendingReminders.Values)
                notif.Close(false);
            pendingReminders.Clear();
        }
    }
}
