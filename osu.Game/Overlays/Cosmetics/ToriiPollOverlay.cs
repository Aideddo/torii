// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Sample;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Framework.Threading;
using osu.Game.Cosmetics;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Input.Bindings;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Overlays.Notifications;
using osu.Game.Overlays.ToriiBriefing;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays.Cosmetics
{
    /// <summary>
    /// Server-driven Torii community poll overlay built on the Torii Briefing LiquidGlass
    /// surface. Supports all 6 question types (single_choice, multi_choice, scale, stars,
    /// yes_no, text), single or multi-question flows, Torii Points reward celebration via
    /// ToriiPointsWatcher, anti-accidental-dismiss protection (clicks outside never close,
    /// 550ms pop-in input grace guard), and deferred top-right notification reminders.
    /// </summary>
    public partial class ToriiPollOverlay : OsuFocusedOverlayContainer
    {
        protected override string PopInSampleName => @"UI/overlay-big-pop-in";
        protected override string PopOutSampleName => @"UI/overlay-big-pop-out";
        public override bool BlockScreenWideMouse => true;

        private const double input_grace_ms = 550;

        [Resolved(canBeNull: true)]
        private IAPIProvider api { get; set; }

        [Resolved(canBeNull: true)]
        private ToriiPointsWatcher pointsWatcher { get; set; }

        [Resolved(canBeNull: true)]
        private ToriiCosmeticsManager cosmetics { get; set; }

        [Resolved(canBeNull: true)]
        private INotificationOverlay notifications { get; set; }

        private Sample hoverSample;
        private Sample selectSample;
        private Sample checkOnSample;
        private Sample checkOffSample;
        private Sample cancelSample;
        private Sample submitSample;
        private Sample errorSample;

        private Container panelWrapper;
        private BriefingGlass mainPanel;
        private Container bodyContainer;
        private InputBlocker graceBlocker;
        private ActionPillButton laterButton;
        private ActionPillButton backButton;
        private ActionPillButton primaryButton;
        private OsuSpriteText errorText;
        private Container progressContainer;
        private Box progressFill;
        private OsuSpriteText progressLabel;
        private Container headerIconHalo;
        private SpriteIcon headerIcon;
        private OsuSpriteText titleText;
        private OsuSpriteText subtitleText;
        private FillFlowContainer badgesFlow;
        private OsuScrollContainer questionScroll;
        private Container questionHost;
        private Container formRoot;
        private Container successRoot;

        private APIPoll currentPoll;
        private int currentQuestionIndex;
        private readonly Dictionary<string, object> answers = new Dictionary<string, object>();
        private Action<APIPoll> onDeferredCallback;
        private Action<APIPoll> onCompletedCallback;
        private bool submitting;
        private bool completed;
        private bool isPreviewPoll;
        private bool graceActive;
        private ScheduledDelegate graceTask;
        private ScheduledDelegate autoCloseTask;
        private Color4 currentAccent = BriefingTheme.AccentCyan;

#if DEBUG
        private int debugPreviewIndex = -1;
        private readonly Dictionary<int, SimpleNotification> previewNotifications = new Dictionary<int, SimpleNotification>();
#endif

        public bool IsShowingPoll => State.Value == Visibility.Visible && currentPoll != null;

        public ToriiPollOverlay()
        {
            RelativeSizeAxes = Axes.Both;
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load(AudioManager audio)
        {
            hoverSample = audio.Samples.Get(@"UI/default-hover");
            selectSample = audio.Samples.Get(@"UI/default-select");
            checkOnSample = audio.Samples.Get(@"UI/check-on");
            checkOffSample = audio.Samples.Get(@"UI/check-off");
            cancelSample = audio.Samples.Get(@"UI/dialog-cancel-select");
            submitSample = audio.Samples.Get(@"SongSelect/confirm-selection");
            errorSample = audio.Samples.Get(@"UI/generic-error");

            InternalChildren = new Drawable[]
            {
                new BackdropScrim(onOutsideClick)
                {
                    RelativeSizeAxes = Axes.Both,
                },
                panelWrapper = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Width = 640,
                    AutoSizeAxes = Axes.Y,
                    Children = new Drawable[]
                    {
                        mainPanel = new BriefingGlass
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            RelativeContentSize = Axes.X,
                            CornerSize = BriefingTheme.CornerLg,
                            SurfaceLift = 1.06f,
                            SpecularStrength = 0.11f,
                            SpecularHeight = 60f,
                            ShadowColor = Color4.Black,
                            ShadowOpacity = 0.34f,
                            ShadowRadius = 20f,
                            ShadowOffset = new Vector2(0, 8),
                            ShadowRoundness = 8f,
                            Child = bodyContainer = new Container
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                AutoSizeDuration = 360,
                                AutoSizeEasing = Easing.OutQuint,
                                Masking = true,
                                Padding = new MarginPadding(BriefingTheme.SpacingLg),
                                Children = new Drawable[]
                                {
                                    formRoot = buildFormShell(),
                                    successRoot = new Container
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        AutoSizeAxes = Axes.Y,
                                        BypassAutoSizeAxes = Axes.Y,
                                        Alpha = 0,
                                    },
                                },
                            },
                        },
                        new ToriiCloseButton
                        {
                            Anchor = Anchor.TopRight,
                            Origin = Anchor.TopRight,
                            Margin = new MarginPadding(14),
                            Action = DismissLater,
                        },
                    },
                },
                graceBlocker = new InputBlocker
                {
                    RelativeSizeAxes = Axes.Both,
                    Alpha = 0,
                },
            };
        }

        private Container buildFormShell()
        {
            return new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Child = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, BriefingTheme.SpacingMd),
                    Children = new Drawable[]
                    {
                        // Header row (icon halo + title/subtitle + pills)
                        new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(BriefingTheme.SpacingMd, 0),
                            Padding = new MarginPadding { Right = 40 },
                            Children = new Drawable[]
                            {
                                headerIconHalo = new Container
                                {
                                    Size = new Vector2(48),
                                    Anchor = Anchor.TopLeft,
                                    Origin = Anchor.TopLeft,
                                    Masking = true,
                                    CornerRadius = 24,
                                    BorderThickness = 1f,
                                    BorderColour = BriefingTheme.AccentCyan.Opacity(0.28f),
                                    Children = new Drawable[]
                                    {
                                        new Box
                                        {
                                            RelativeSizeAxes = Axes.Both,
                                            Colour = BriefingTheme.AccentCyan.Opacity(0.11f),
                                        },
                                        headerIcon = new SpriteIcon
                                        {
                                            Anchor = Anchor.Centre,
                                            Origin = Anchor.Centre,
                                            Size = new Vector2(20),
                                            Icon = FontAwesome.Solid.Poll,
                                            Colour = BriefingTheme.AccentCyan,
                                        },
                                    },
                                },
                                new FillFlowContainer
                                {
                                    Width = 480,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 4),
                                    Children = new Drawable[]
                                    {
                                        titleText = new TruncatingSpriteText
                                        {
                                            Font = OsuFont.TorusAlternate.With(size: 21, weight: FontWeight.Bold),
                                            Colour = Color4.White,
                                            MaxWidth = 480,
                                        },
                                        subtitleText = new TruncatingSpriteText
                                        {
                                            Font = OsuFont.Torus.With(size: 13.5f),
                                            Colour = Color4.White.Opacity(0.72f),
                                            MaxWidth = 480,
                                        },
                                        badgesFlow = new FillFlowContainer
                                        {
                                            RelativeSizeAxes = Axes.X,
                                            AutoSizeAxes = Axes.Y,
                                            Direction = FillDirection.Horizontal,
                                            Spacing = new Vector2(8, 6),
                                            Margin = new MarginPadding { Top = 6 },
                                        },
                                    },
                                },
                            },
                        },
                        // Multi-question progress bar
                        progressContainer = new Container
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            BypassAutoSizeAxes = Axes.Y,
                            Alpha = 0,
                            Child = new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Vertical,
                                Spacing = new Vector2(0, 6),
                                Children = new Drawable[]
                                {
                                    progressLabel = new OsuSpriteText
                                    {
                                        Font = OsuFont.Torus.With(size: 11.5f, weight: FontWeight.SemiBold),
                                        Colour = Color4.White.Opacity(0.65f),
                                    },
                                    new Container
                                    {
                                        RelativeSizeAxes = Axes.X,
                                        Height = 5,
                                        Masking = true,
                                        CornerRadius = 2.5f,
                                        Children = new Drawable[]
                                        {
                                            new Box
                                            {
                                                RelativeSizeAxes = Axes.Both,
                                                Colour = Color4.White.Opacity(0.10f),
                                            },
                                            progressFill = new Box
                                            {
                                                RelativeSizeAxes = Axes.Both,
                                                Width = 0.2f,
                                                Colour = ColourInfo.GradientHorizontal(BriefingTheme.AccentCyan, BriefingTheme.AccentPink),
                                            },
                                        },
                                    },
                                },
                            },
                        },
                        // Subtle hairline divider
                        new Box
                        {
                            RelativeSizeAxes = Axes.X,
                            Height = 1,
                            Colour = Color4.White.Opacity(0.09f),
                        },
                        // Dynamic question area (smoothly adapts height per question type, scrolls if tall)
                        questionScroll = new OsuScrollContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            Height = 220,
                            ClampExtension = 16,
                            ScrollbarVisible = true,
                            Child = questionHost = new Container
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Padding = new MarginPadding { Right = 8, Vertical = 4 },
                            },
                        },
                        // Validation / network error message
                        errorText = new OsuSpriteText
                        {
                            Font = OsuFont.Torus.With(size: 12.5f, weight: FontWeight.SemiBold),
                            Colour = BriefingTheme.AccentLoss,
                            Alpha = 0,
                        },
                        // Footer actions bar
                        new Container
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Margin = new MarginPadding { Top = 4 },
                            Children = new Drawable[]
                            {
                                new FillFlowContainer
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    AutoSizeAxes = Axes.Both,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(8, 0),
                                    Children = new Drawable[]
                                    {
                                        backButton = new ActionPillButton("Back", FontAwesome.Solid.ArrowLeft, false, onBackClicked, playHover, playSelect)
                                        {
                                            Alpha = 0,
                                        },
                                        laterButton = new ActionPillButton("Later", FontAwesome.Solid.Bell, false, DismissLater, playHover, playCancel),
                                    },
                                },
                                primaryButton = new ActionPillButton("Submit", FontAwesome.Solid.PaperPlane, true, onPrimaryClicked, playHover, playSelect)
                                {
                                    Anchor = Anchor.CentreRight,
                                    Origin = Anchor.CentreRight,
                                },
                            },
                        },
                    },
                },
            };
        }

        public static IconUsage ResolveIcon(string iconKey)
        {
            switch ((iconKey ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "server":
                    return FontAwesome.Solid.Server;

                case "bolt":
                    return FontAwesome.Solid.Bolt;

                case "heart":
                    return FontAwesome.Solid.Heart;

                case "star":
                    return FontAwesome.Solid.Star;

                case "chart":
                    return FontAwesome.Solid.ChartBar;

                case "sparkles":
                    return FontAwesome.Solid.Magic;

                case "chat":
                    return FontAwesome.Solid.CommentDots;

                default:
                    return FontAwesome.Solid.Poll;
            }
        }

        public static Color4 ResolveAccent(string iconKey)
        {
            switch ((iconKey ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "bolt":
                case "star":
                    return BriefingTheme.AccentAmber;

                case "heart":
                case "chat":
                case "sparkles":
                    return BriefingTheme.AccentPink;

                default:
                    return BriefingTheme.AccentCyan;
            }
        }

        public static Color4 ResolveOptionColor(string colorKey, Color4 fallback, out bool hasCustomColor)
        {
            string key = (colorKey ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(key) || key == "default")
            {
                hasCustomColor = false;
                return fallback;
            }

            hasCustomColor = true;
            switch (key)
            {
                case "gain":
                case "green":
                case "mint":
                    return BriefingTheme.AccentGain;

                case "cyan":
                case "teal":
                    return BriefingTheme.AccentCyan;

                case "sky":
                case "blue":
                    return BriefingTheme.AccentSky;

                case "amber":
                case "yellow":
                case "gold":
                    return BriefingTheme.AccentAmber;

                case "loss":
                case "red":
                case "coral":
                    return BriefingTheme.AccentLoss;

                case "pink":
                case "rose":
                    return BriefingTheme.AccentPink;

                case "purple":
                case "violet":
                    return Color4Extensions.FromHex(@"b88bff");

                default:
                    if (key.StartsWith('#') && (key.Length == 7 || key.Length == 4))
                    {
                        try
                        {
                            return Color4Extensions.FromHex(key);
                        }
                        catch
                        {
                            // Fall through to default
                        }
                    }

                    hasCustomColor = false;
                    return fallback;
            }
        }

        /// <summary>
        /// Opens the overlay with a poll. Passing <paramref name="preview"/> = true keeps
        /// submission local so offline Debug previews never touch the API.
        /// </summary>
        public void Display(APIPoll poll, Action<APIPoll> onDeferred = null, Action<APIPoll> onCompleted = null, bool preview = false, string previewTag = null)
        {
            if (poll == null || poll.Questions == null || poll.Questions.Length == 0 || !IsLoaded)
                return;

            autoCloseTask?.Cancel();
            autoCloseTask = null;

            currentPoll = poll;
            currentQuestionIndex = 0;
            answers.Clear();
            onDeferredCallback = onDeferred;
            onCompletedCallback = onCompleted;
            submitting = false;
            completed = false;
            isPreviewPoll = preview || poll.Id < 0;

            currentAccent = ResolveAccent(poll.Icon);

            headerIcon.Icon = ResolveIcon(poll.Icon);
            headerIcon.Colour = currentAccent;
            headerIconHalo.BorderColour = currentAccent.Opacity(0.28f);
            if (headerIconHalo.Children.FirstOrDefault() is Box haloBg)
                haloBg.Colour = currentAccent.Opacity(0.11f);

            titleText.Text = poll.Title ?? "Quick Survey";
            subtitleText.Text = string.IsNullOrWhiteSpace(poll.Subtitle)
                ? "Help shape Torii with your feedback"
                : poll.Subtitle;

            badgesFlow.Clear();
            int est = poll.EstimatedSeconds > 0 ? poll.EstimatedSeconds : 10;
            badgesFlow.Add(createMetaBadge(FontAwesome.Solid.Clock, $"~{est}s", BriefingTheme.AccentCyan));

            if (poll.RewardPoints > 0)
                badgesFlow.Add(createMetaBadge(FontAwesome.Solid.Coins, $"+{poll.RewardPoints:N0} Torii Points", BriefingTheme.AccentAmber));

            if (!string.IsNullOrEmpty(previewTag))
                badgesFlow.Add(createMetaBadge(FontAwesome.Solid.Magic, previewTag, BriefingTheme.AccentPink));

            successRoot.FinishTransforms();
            successRoot.Clear();
            successRoot.BypassAutoSizeAxes = Axes.Y;
            successRoot.Alpha = 0;

            formRoot.FinishTransforms();
            formRoot.BypassAutoSizeAxes = Axes.None;
            formRoot.ScaleTo(1f);
            formRoot.Alpha = 1;
            hideError();

            bool alreadyVisible = State.Value == Visibility.Visible;
            renderCurrentQuestion(animateSlide: alreadyVisible, animateHeight: alreadyVisible);

            if (alreadyVisible)
            {
                headerIcon.ScaleTo(0.85f).ScaleTo(1f, 280, Easing.OutQuint);
            }
            else
            {
                Show();
            }

            armInputGrace();
        }

        private void armInputGrace()
        {
            graceTask?.Cancel();
            graceActive = true;
            graceBlocker.Alpha = 1;
            graceBlocker.AlwaysPresent = true;
            graceTask = Scheduler.AddDelayed(() =>
            {
                graceActive = false;
                graceBlocker.Alpha = 0;
                graceBlocker.AlwaysPresent = false;
            }, input_grace_ms);
        }

        private void onOutsideClick()
        {
            if (graceActive || completed)
                return;

            // Never close on outside click so players mid-click cannot accidentally lose the poll.
            // Give a gentle visual nudge and highlight the explicit Later button instead.
            panelWrapper.FinishTransforms();
            panelWrapper.ScaleTo(1.015f, 90, Easing.OutQuad)
                        .Then()
                        .ScaleTo(1f, 180, Easing.OutQuad);
            laterButton.PulseHint();
        }

        /// <summary>
        /// Explicit close without submitting ("Later" or X button). Saves a clickable reminder
        /// in the top-right notification tray so the player can return whenever they want.
        /// </summary>
        public void DismissLater()
        {
            if (graceActive || submitting)
                return;

            var deferred = currentPoll;
            var cb = onDeferredCallback;
            bool wasCompleted = completed;
            bool wasPreview = isPreviewPoll;

            autoCloseTask?.Cancel();
            Hide();

            if (!wasCompleted && deferred != null)
            {
                if (cb != null)
                    cb.Invoke(deferred);
                else if (wasPreview)
                    postFallbackReminder(deferred);
            }
        }

        private void postFallbackReminder(APIPoll poll)
        {
            if (notifications == null || poll == null)
                return;

#if DEBUG
            if (previewNotifications.TryGetValue(poll.Id, out var existing))
                existing.Close(false);
#endif

            string pts = poll.RewardPoints > 0 ? $" (+{poll.RewardPoints:N0} Torii Points)" : string.Empty;
            var notif = new SimpleNotification
            {
                Text = $"Pending survey: {poll.Title}{pts} - Click to answer",
                Icon = ResolveIcon(poll.Icon),
                Activated = () =>
                {
                    Display(poll, onDeferredCallback, onCompletedCallback, preview: isPreviewPoll);
                    return true;
                },
            };

#if DEBUG
            previewNotifications[poll.Id] = notif;
#endif
            notifications.Post(notif);
        }

        private void renderCurrentQuestion(bool animateSlide, int direction = 1, bool animateHeight = true)
        {
            if (currentPoll == null || currentPoll.Questions == null || currentPoll.Questions.Length == 0)
                return;

            int total = currentPoll.Questions.Length;
            currentQuestionIndex = Math.Clamp(currentQuestionIndex, 0, total - 1);
            var question = currentPoll.Questions[currentQuestionIndex];

            if (total > 1)
            {
                progressContainer.BypassAutoSizeAxes = Axes.None;
                progressContainer.Alpha = 1;
                progressLabel.Text = $"Question {currentQuestionIndex + 1} of {total}";
                float frac = (float)(currentQuestionIndex + 1) / total;
                progressFill.ResizeWidthTo(frac, 260, Easing.OutQuint);
            }
            else
            {
                progressContainer.BypassAutoSizeAxes = Axes.Y;
                progressContainer.Alpha = 0;
            }

            backButton.Alpha = currentQuestionIndex > 0 ? 1 : 0;

            bool isLast = currentQuestionIndex >= total - 1;
            if (isLast)
            {
                string label = currentPoll.RewardPoints > 0
                    ? $"Submit & Claim +{currentPoll.RewardPoints:N0} pts"
                    : "Submit feedback";
                primaryButton.SetContent(label, FontAwesome.Solid.PaperPlane);
            }
            else
            {
                primaryButton.SetContent("Next", FontAwesome.Solid.ArrowRight);
            }

            hideError();

            float targetScrollHeight = computeQuestionScrollHeight(question);
            if (animateHeight)
                questionScroll.ResizeHeightTo(targetScrollHeight, 320, Easing.OutQuint);
            else
                questionScroll.Height = targetScrollHeight;

            Drawable view = buildQuestionView(question);
            questionHost.Clear();
            questionHost.Add(view);

            if (animateSlide)
            {
                view.Alpha = 0;
                view.X = direction * 20;
                view.FadeIn(220, Easing.OutQuint);
                view.MoveToX(0, 280, Easing.OutQuint);
            }

            refreshPrimaryEnabled();
        }

        private static float computeQuestionScrollHeight(APIPollQuestion q)
        {
            if (q == null)
                return 200;

            string qType = (q.Type ?? string.Empty).Trim().ToLowerInvariant();
            switch (qType)
            {
                case "single_choice":
                case "multi_choice":
                    int count = q.Options?.Length ?? 3;
                    return Math.Clamp(72f + count * 54f, 175f, 320f);

                case "yes_no":
                    return 210f;

                case "scale":
                    return 190f;

                case "stars":
                    return 175f;

                case "text":
                    return 145f;

                default:
                    return 200f;
            }
        }

        private Drawable buildQuestionView(APIPollQuestion q)
        {
            var container = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 12),
            };

            // Prompt + optional hint tag
            var promptHeader = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 4),
                Children = new Drawable[]
                {
                    new TextFlowContainer(t =>
                    {
                        t.Font = OsuFont.Torus.With(size: 16.5f, weight: FontWeight.SemiBold);
                        t.Colour = Color4.White;
                    })
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Text = q.Prompt ?? string.Empty,
                    },
                },
            };

            string subHint = buildQuestionSubHint(q);
            if (!string.IsNullOrEmpty(subHint))
            {
                promptHeader.Add(new OsuSpriteText
                {
                    Font = OsuFont.Torus.With(size: 12f),
                    Colour = Color4.White.Opacity(0.56f),
                    Text = subHint,
                });
            }

            container.Add(promptHeader);

            string qType = (q.Type ?? "single_choice").Trim().ToLowerInvariant();
            switch (qType)
            {
                case "single_choice":
                    container.Add(new SingleChoiceQuestionView(q, getAnswer<string>(q.Id), val =>
                    {
                        answers[q.Id] = val;
                        hideError();
                        refreshPrimaryEnabled();
                    }, currentAccent, playHover, playSelect));
                    break;

                case "multi_choice":
                    container.Add(new MultiChoiceQuestionView(q, getAnswer<List<string>>(q.Id), vals =>
                    {
                        answers[q.Id] = vals;
                        hideError();
                        refreshPrimaryEnabled();
                    }, currentAccent, playHover, playCheckOn, playCheckOff, playError));
                    break;

                case "scale":
                    container.Add(new ScaleQuestionView(q, getNullableInt(q.Id), val =>
                    {
                        answers[q.Id] = val;
                        hideError();
                        refreshPrimaryEnabled();
                    }, playHover, playSelect));
                    break;

                case "stars":
                    container.Add(new StarsQuestionView(q, getNullableInt(q.Id), val =>
                    {
                        answers[q.Id] = val;
                        hideError();
                        refreshPrimaryEnabled();
                    }, playHover, playSelect));
                    break;

                case "yes_no":
                    container.Add(new YesNoQuestionView(q, getNullableBool(q.Id), val =>
                    {
                        answers[q.Id] = val;
                        hideError();
                        refreshPrimaryEnabled();
                    }, playHover, playSelect));
                    break;

                case "text":
                    container.Add(new TextQuestionView(q, getAnswer<string>(q.Id), val =>
                    {
                        if (string.IsNullOrWhiteSpace(val))
                            answers.Remove(q.Id);
                        else
                            answers[q.Id] = val;
                        hideError();
                        refreshPrimaryEnabled();
                    }));
                    break;

                default:
                    container.Add(new OsuSpriteText
                    {
                        Text = $"Unsupported question type: {qType}",
                        Font = OsuFont.Torus.With(size: 13),
                        Colour = BriefingTheme.AccentLoss,
                    });
                    break;
            }

            return container;
        }

        private static string buildQuestionSubHint(APIPollQuestion q)
        {
            string qType = (q.Type ?? string.Empty).Trim().ToLowerInvariant();
            switch (qType)
            {
                case "multi_choice":
                    int minSel = Math.Max(0, q.MinSelect);
                    int maxSel = q.MaxSelect > 0 ? q.MaxSelect : (q.Options?.Length ?? 1);
                    if (minSel == maxSel)
                        return $"Select {minSel} option{(minSel == 1 ? string.Empty : "s")}";
                    return $"Select {minSel} to {maxSel} options";

                case "text":
                    return q.Required ? "Required short response" : "Optional - leave blank to skip";

                default:
                    return q.Required ? string.Empty : "Optional";
            }
        }

        private T getAnswer<T>(string qid) where T : class
        {
            return answers.TryGetValue(qid, out object raw) ? raw as T : null;
        }

        private int? getNullableInt(string qid)
        {
            return answers.TryGetValue(qid, out object raw) && raw is int i ? i : null;
        }

        private bool? getNullableBool(string qid)
        {
            return answers.TryGetValue(qid, out object raw) && raw is bool b ? b : null;
        }

        private bool isQuestionValid(APIPollQuestion q)
        {
            if (q == null)
                return true;

            string qType = (q.Type ?? string.Empty).Trim().ToLowerInvariant();
            bool hasVal = answers.TryGetValue(q.Id, out object raw) && raw != null;

            if (!hasVal)
                return !q.Required;

            switch (qType)
            {
                case "single_choice":
                    return raw is string s && !string.IsNullOrEmpty(s);

                case "multi_choice":
                    if (raw is not List<string> list)
                        return !q.Required;
                    if (list.Count == 0 && !q.Required)
                        return true;
                    int minSel = Math.Max(q.Required ? 1 : 0, q.MinSelect);
                    int maxSel = q.MaxSelect > 0 ? q.MaxSelect : (q.Options?.Length ?? 10);
                    return list.Count >= minSel && list.Count <= maxSel;

                case "scale":
                    return raw is int sv && sv >= q.Min && sv <= q.Max;

                case "stars":
                    int maxStars = q.Max > 0 ? q.Max : 5;
                    return raw is int st && st >= 1 && st <= maxStars;

                case "yes_no":
                    return raw is bool;

                case "text":
                    if (raw is not string txt)
                        return !q.Required;
                    string trimmed = txt.Trim();
                    int maxLen = q.MaxLength > 0 ? q.MaxLength : 400;
                    if (trimmed.Length == 0)
                        return !q.Required;
                    return trimmed.Length <= maxLen;

                default:
                    return true;
            }
        }

        private void refreshPrimaryEnabled()
        {
            if (currentPoll == null || currentPoll.Questions == null || currentPoll.Questions.Length == 0)
            {
                primaryButton.SetEnabled(false);
                return;
            }

            var q = currentPoll.Questions[currentQuestionIndex];
            primaryButton.SetEnabled(!submitting && isQuestionValid(q));
        }

        private void onBackClicked()
        {
            if (graceActive || submitting || currentQuestionIndex <= 0)
                return;

            currentQuestionIndex--;
            renderCurrentQuestion(animateSlide: true, direction: -1);
        }

        private void onPrimaryClicked()
        {
            if (graceActive || submitting || currentPoll == null)
                return;

            var q = currentPoll.Questions[currentQuestionIndex];
            if (!isQuestionValid(q))
            {
                showError("Please select an answer before continuing.");
                playError();
                return;
            }

            if (currentQuestionIndex < currentPoll.Questions.Length - 1)
            {
                currentQuestionIndex++;
                renderCurrentQuestion(animateSlide: true, direction: 1);
                return;
            }

            submitPoll();
        }

        private void submitPoll()
        {
            if (submitting || currentPoll == null)
                return;

            submitting = true;
            hideError();
            primaryButton.SetEnabled(false);
            primaryButton.SetContent("Sending...", FontAwesome.Solid.PaperPlane);

            // Build clean JSON-ready answer map matching backend validate_poll_answers
            var payload = new Dictionary<string, object>();
            foreach (var q in currentPoll.Questions)
            {
                if (!answers.TryGetValue(q.Id, out object raw) || raw == null)
                    continue;

                if (raw is string txt && string.Equals(q.Type, "text", StringComparison.OrdinalIgnoreCase))
                {
                    string trimmed = txt.Trim();
                    if (trimmed.Length > 0)
                        payload[q.Id] = trimmed;
                }
                else if (raw is List<string> list)
                {
                    if (list.Count > 0)
                        payload[q.Id] = list.ToArray();
                }
                else
                {
                    payload[q.Id] = raw;
                }
            }

            if (isPreviewPoll)
            {
                int mockReward = currentPoll.RewardPoints;
                int mockBalance = (cosmetics?.PointsBalance.Value ?? 1250) + mockReward;
                Scheduler.AddDelayed(() =>
                {
                    finishSubmission(mockReward, mockBalance, 0, alreadyAnswered: false, persistBalance: false);
                }, 180);
                return;
            }

            if (api?.IsLoggedIn != true)
            {
                submitting = false;
                showError("You need to be signed in to submit feedback.");
                playError();
                renderCurrentQuestion(animateSlide: false);
                return;
            }

            var req = new SubmitPollResponseRequest(currentPoll.Id, payload);
            req.Success += res => Schedule(() =>
            {
                int awarded = res?.PointsAwarded ?? 0;
                int balance = res?.Balance ?? (cosmetics?.PointsBalance.Value ?? 0);
                int ledgerId = res?.LedgerId ?? 0;
                bool already = res?.AlreadyAnswered == true;
                finishSubmission(awarded, balance, ledgerId, already, persistBalance: true);
            });
            req.Failure += ex => Schedule(() =>
            {
                submitting = false;
                showError("Could not send your response. Please try again.");
                playError();
                renderCurrentQuestion(animateSlide: false);
            });
            api.Queue(req);
        }

        private void finishSubmission(int pointsAwarded, int balance, int ledgerId, bool alreadyAnswered, bool persistBalance)
        {
            submitting = false;
            completed = true;

            var finishedPoll = currentPoll;
            var cb = onCompletedCallback;

#if DEBUG
            if (finishedPoll != null && previewNotifications.TryGetValue(finishedPoll.Id, out var prevNotif))
            {
                prevNotif.Close(false);
                previewNotifications.Remove(finishedPoll.Id);
            }
#endif

            cb?.Invoke(finishedPoll);

            submitSample?.Play();

            // Trigger the official Torii PointsEarnedCard celebration so points feel unified
            // across the entire client (and advance the feed cursor to avoid duplicates).
            if (pointsAwarded > 0)
                pointsWatcher?.CelebratePollReward(pointsAwarded, Math.Abs(finishedPoll?.Id ?? 0), balance, ledgerId, persistBalance);

            showSuccessView(pointsAwarded, alreadyAnswered);

            autoCloseTask?.Cancel();
            autoCloseTask = Scheduler.AddDelayed(() =>
            {
                if (State.Value == Visibility.Visible && completed)
                    Hide();
            }, 1900);
        }

        private void showSuccessView(int pointsAwarded, bool alreadyAnswered)
        {
            successRoot.Clear();

            var flow = new FillFlowContainer
            {
                Anchor = Anchor.TopCentre,
                Origin = Anchor.TopCentre,
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 14),
                Padding = new MarginPadding { Vertical = 32 },
                Children = new Drawable[]
                {
                    new Container
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                        Size = new Vector2(64),
                        Masking = true,
                        CornerRadius = 32,
                        BorderThickness = 1.5f,
                        BorderColour = BriefingTheme.AccentGain.Opacity(0.45f),
                        Children = new Drawable[]
                        {
                            new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = BriefingTheme.AccentGain.Opacity(0.12f),
                            },
                            new SpriteIcon
                            {
                                Anchor = Anchor.Centre,
                                Origin = Anchor.Centre,
                                Size = new Vector2(28),
                                Icon = FontAwesome.Solid.Check,
                                Colour = BriefingTheme.AccentGain,
                            },
                        },
                    },
                    new OsuSpriteText
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                        Font = OsuFont.TorusAlternate.With(size: 23, weight: FontWeight.Bold),
                        Colour = Color4.White,
                        Text = alreadyAnswered ? "Already answered!" : "Thank you for your feedback!",
                    },
                    new OsuSpriteText
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                        Font = OsuFont.Torus.With(size: 14f),
                        Colour = pointsAwarded > 0 ? BriefingTheme.AccentAmber : Color4.White.Opacity(0.7f),
                        Text = pointsAwarded > 0
                            ? $"+{pointsAwarded:N0} Torii Points added to your balance"
                            : "Your response helps us make Torii better.",
                    },
                    new Container
                    {
                        Anchor = Anchor.TopCentre,
                        Origin = Anchor.TopCentre,
                        AutoSizeAxes = Axes.Both,
                        Margin = new MarginPadding { Top = 6 },
                        Child = new ActionPillButton("Done", FontAwesome.Solid.Check, true, () =>
                        {
                            autoCloseTask?.Cancel();
                            Hide();
                        }, playHover, playSelect),
                    },
                },
            };

            // Flip auto-size ownership BEFORE fading so bodyContainer smoothly glides
            // to the compact success height over 360ms OutQuint with zero abrupt snap.
            formRoot.BypassAutoSizeAxes = Axes.Y;
            successRoot.BypassAutoSizeAxes = Axes.None;

            successRoot.Add(flow);
            formRoot.FadeOut(180, Easing.OutQuint)
                    .ScaleTo(0.97f, 180, Easing.OutQuint);

            successRoot.Alpha = 0;
            successRoot.ScaleTo(0.95f)
                       .Delay(90)
                       .FadeIn(260, Easing.OutQuint)
                       .ScaleTo(1f, 340, Easing.OutQuint);
        }

        private void showError(string message)
        {
            errorText.Text = message;
            errorText.FadeIn(140, Easing.OutQuad);
        }

        private void hideError()
        {
            errorText.Alpha = 0;
        }

        private static Drawable createMetaBadge(IconUsage icon, string label, Color4 tint) => new Container
        {
            AutoSizeAxes = Axes.Both,
            Masking = true,
            CornerRadius = 11f,
            BorderThickness = 1,
            BorderColour = tint.Opacity(0.36f),
            Children = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    BypassAutoSizeAxes = Axes.Both,
                    Colour = tint.Opacity(0.13f),
                },
                new FillFlowContainer
                {
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(6, 0),
                    Padding = new MarginPadding { Horizontal = 10, Vertical = 4 },
                    Children = new Drawable[]
                    {
                        new SpriteIcon
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Size = new Vector2(11),
                            Icon = icon,
                            Colour = tint,
                        },
                        new OsuSpriteText
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Font = OsuFont.Torus.With(size: 11.5f, weight: FontWeight.SemiBold),
                            Colour = tint,
                            Text = label,
                        },
                    },
                },
            },
        };

        private void playHover() => hoverSample?.Play();
        private void playSelect() => selectSample?.Play();
        private void playCheckOn() => checkOnSample?.Play();
        private void playCheckOff() => checkOffSample?.Play();
        private void playCancel() => cancelSample?.Play();
        private void playError() => errorSample?.Play();

        protected override bool OnClick(ClickEvent e) => true;
        protected override bool OnMouseDown(MouseDownEvent e) => true;

#if DEBUG
        protected override bool OnKeyDown(KeyDownEvent e)
        {
            if (!e.Repeat && e.Key == osuTK.Input.Key.F7)
            {
                PreviewNextPoll();
                return true;
            }

            return base.OnKeyDown(e);
        }
#endif

        public override bool OnPressed(KeyBindingPressEvent<GlobalAction> e)
        {
            if (State.Value != Visibility.Visible)
                return base.OnPressed(e);

            if (graceActive)
                return true;

            if (!e.Repeat && e.Action == GlobalAction.Back)
            {
                // If the player is typing in a text question, Escape blurs the text box first
                // instead of dismissing the survey.
                if (GetContainingInputManager()?.FocusedDrawable is TextBox)
                {
                    GetContainingFocusManager()?.ChangeFocus(null);
                    return true;
                }

                DismissLater();
                return true;
            }

            return base.OnPressed(e);
        }

        protected override void PopIn()
        {
            this.FadeIn(220, Easing.OutQuint);
            panelWrapper.ScaleTo(0.94f).ScaleTo(1f, 380, Easing.OutQuint)
                        .MoveToY(14).MoveToY(0, 380, Easing.OutQuint);
        }

        protected override void PopOut()
        {
            graceTask?.Cancel();
            graceActive = false;
            graceBlocker.Alpha = 0;
            graceBlocker.AlwaysPresent = false;

            this.FadeOut(220, Easing.OutQuint);
            panelWrapper.ScaleTo(0.96f, 220, Easing.OutQuint)
                        .MoveToY(10, 220, Easing.OutQuint);
        }

#if DEBUG
        /// <summary>
        /// Cycles offline through 6 sample polls covering every supported question type,
        /// multi-question flows, mock reward celebration, and top-right reminder notifications.
        /// Triggered by F7 in Debug builds.
        /// </summary>
        public void PreviewNextPoll()
        {
            var samples = buildDebugSamplePolls();
            debugPreviewIndex = (debugPreviewIndex + 1) % samples.Length;
            var poll = samples[debugPreviewIndex];
            Display(poll, preview: true, previewTag: $"PREVIEW {debugPreviewIndex + 1}/{samples.Length} · F7 next");
        }

        private static APIPoll[] buildDebugSamplePolls() => new[]
        {
            new APIPoll
            {
                Id = -1,
                Title = "How do the new servers feel?",
                Subtitle = "Quick check after our EU server upgrade",
                Icon = "server",
                EstimatedSeconds = 10,
                RewardPoints = 50,
                Questions = new[]
                {
                    new APIPollQuestion
                    {
                        Id = "q1",
                        Type = "single_choice",
                        Prompt = "Compared to before, how fast do the servers feel right now?",
                        Required = true,
                        Options = new[]
                        {
                            new APIPollOption { Id = "much_faster", Label = "Much faster than before", Color = "gain" },
                            new APIPollOption { Id = "faster", Label = "Noticeably faster", Color = "cyan" },
                            new APIPollOption { Id = "same", Label = "About the same", Color = "amber" },
                            new APIPollOption { Id = "worse", Label = "Slower or having issues", Color = "loss" },
                        },
                    },
                },
            },
            new APIPoll
            {
                Id = -2,
                Title = "Client Performance & Smoothness",
                Subtitle = "2 quick questions about the latest optimization update",
                Icon = "bolt",
                EstimatedSeconds = 15,
                RewardPoints = 75,
                Questions = new[]
                {
                    new APIPollQuestion
                    {
                        Id = "q1",
                        Type = "scale",
                        Prompt = "From 1 to 10, how smooth does the client feel after this update?",
                        Required = true,
                        Min = 1,
                        Max = 10,
                        MinLabel = "Stuttery / worse",
                        MaxLabel = "Silky smooth",
                    },
                    new APIPollQuestion
                    {
                        Id = "q2",
                        Type = "text",
                        Prompt = "Is there any screen or moment that still feels heavy? (Optional)",
                        Required = false,
                        Placeholder = "e.g. Song Select scroll, Settings open, gameplay...",
                        MaxLength = 300,
                    },
                },
            },
            new APIPoll
            {
                Id = -3,
                Title = "Visual Clarity Check",
                Subtitle = "5-point quick check on readability and glass style",
                Icon = "sparkles",
                EstimatedSeconds = 10,
                RewardPoints = 40,
                Questions = new[]
                {
                    new APIPollQuestion
                    {
                        Id = "q1",
                        Type = "scale",
                        Prompt = "How clean and readable does the Torii interface look on your screen?",
                        Required = true,
                        Min = 1,
                        Max = 5,
                        MinLabel = "Hard to read",
                        MaxLabel = "Crystal clear",
                    },
                },
            },
            new APIPoll
            {
                Id = -4,
                Title = "Rate This Update",
                Subtitle = "One tap to let us know how this release landed",
                Icon = "star",
                EstimatedSeconds = 5,
                RewardPoints = 50,
                Questions = new[]
                {
                    new APIPollQuestion
                    {
                        Id = "q1",
                        Type = "stars",
                        Prompt = "Overall, how happy are you with the latest Torii update?",
                        Required = true,
                        Max = 5,
                        Labels = new[] { "Needs work", "Okay", "Good", "Great", "Love it!" },
                    },
                },
            },
            new APIPoll
            {
                Id = -5,
                Title = "Quick Audio Sync Check",
                Subtitle = "Takes 5 seconds - helps us verify our low-latency audio fix",
                Icon = "heart",
                EstimatedSeconds = 5,
                RewardPoints = 30,
                Questions = new[]
                {
                    new APIPollQuestion
                    {
                        Id = "q1",
                        Type = "yes_no",
                        Prompt = "Did audio timing and Half Time / rate mods stay perfectly in sync?",
                        Required = true,
                        YesLabel = "Yes, felt rock solid",
                        NoLabel = "No, noticed drift",
                    },
                },
            },
            new APIPoll
            {
                Id = -6,
                Title = "What Should We Prioritize Next?",
                Subtitle = "Pick up to 3 areas you care about most",
                Icon = "chart",
                EstimatedSeconds = 20,
                RewardPoints = 100,
                Questions = new[]
                {
                    new APIPollQuestion
                    {
                        Id = "q1",
                        Type = "multi_choice",
                        Prompt = "Which improvements would excite you the most?",
                        Required = true,
                        MinSelect = 1,
                        MaxSelect = 3,
                        Options = new[]
                        {
                            new APIPollOption { Id = "fps", Label = "Even lower frame times & input latency", Color = "gain" },
                            new APIPollOption { Id = "ranked", Label = "More seasonal events & matchmaking rewards", Color = "amber" },
                            new APIPollOption { Id = "cosmetics", Label = "New Torii Halo cosmetics & profile styles", Color = "pink" },
                            new APIPollOption { Id = "potato", Label = "Lighter potato mode for older laptops", Color = "cyan" },
                            new APIPollOption { Id = "social", Label = "Better multiplayer rooms & friends features", Color = "purple" },
                        },
                    },
                    new APIPollQuestion
                    {
                        Id = "q2",
                        Type = "text",
                        Prompt = "Anything else you want to tell the Torii team?",
                        Required = false,
                        Placeholder = "Write freely - we read every single response!",
                        MaxLength = 400,
                    },
                },
            },
        };
#endif

        // ─── Helper Primitives ─────────────────────────────────────────

        private partial class BackdropScrim : CompositeDrawable
        {
            private readonly Action onClickOutside;

            public BackdropScrim(Action onClickOutside)
            {
                this.onClickOutside = onClickOutside;
                InternalChild = new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = ColourInfo.GradientVertical(Color4.Black.Opacity(0.45f), Color4.Black.Opacity(0.64f)),
                };
            }

            protected override bool OnMouseDown(MouseDownEvent e) => true;

            protected override bool OnClick(ClickEvent e)
            {
                onClickOutside?.Invoke();
                return true;
            }

            protected override bool OnScroll(ScrollEvent e) => true;
        }

        private partial class InputBlocker : CompositeDrawable
        {
            protected override bool OnMouseDown(MouseDownEvent e) => true;
            protected override bool OnClick(ClickEvent e) => true;
            protected override bool OnScroll(ScrollEvent e) => true;
        }

        private partial class ActionPillButton : OsuClickableContainer
        {
            private readonly bool primary;
            private readonly Action onHover;
            private readonly Action onClickSound;
            private Box bg;
            private SpriteIcon iconSprite;
            private OsuSpriteText labelText;
            private bool isEnabled = true;

            public ActionPillButton(string text, IconUsage icon, bool primary, Action action, Action onHover, Action onClickSound)
            {
                this.primary = primary;
                this.onHover = onHover;
                this.onClickSound = onClickSound;
                Action = () =>
                {
                    if (!isEnabled)
                        return;
                    this.onClickSound?.Invoke();
                    action?.Invoke();
                };

                AutoSizeAxes = Axes.Both;
                Masking = true;
                CornerRadius = BriefingTheme.CornerSm;
                BorderThickness = primary ? 1.5f : 1f;
                BorderColour = primary ? BriefingTheme.AccentPink.Opacity(0.85f) : Color4.White.Opacity(0.18f);

                Children = new Drawable[]
                {
                    bg = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = primary
                            ? ColourInfo.GradientHorizontal(BriefingTheme.AccentPink.Opacity(0.85f), BriefingTheme.AccentCyan.Opacity(0.85f))
                            : Color4.White.Opacity(0.08f),
                    },
                    new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(8, 0),
                        Padding = new MarginPadding { Horizontal = 16, Vertical = 10 },
                        Children = new Drawable[]
                        {
                            iconSprite = new SpriteIcon
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Size = new Vector2(13),
                                Icon = icon,
                                Colour = Color4.White,
                            },
                            labelText = new OsuSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Font = OsuFont.Torus.With(size: 13.5f, weight: FontWeight.SemiBold),
                                Colour = Color4.White,
                                Text = text,
                            },
                        },
                    },
                };
            }

            public void SetContent(string text, IconUsage icon)
            {
                labelText.Text = text;
                iconSprite.Icon = icon;
            }

            public void SetEnabled(bool enabled)
            {
                isEnabled = enabled;
                this.FadeTo(enabled ? 1f : 0.42f, 150, Easing.OutQuad);
            }

            public void PulseHint()
            {
                BorderColour = BriefingTheme.AccentCyan;
                this.FadeColour(BriefingTheme.AccentCyan, 100, Easing.OutQuad)
                    .Then()
                    .FadeColour(Color4.White, 380, Easing.OutQuad);
                Scheduler.AddDelayed(() =>
                {
                    BorderColour = primary ? BriefingTheme.AccentPink.Opacity(0.85f) : Color4.White.Opacity(0.18f);
                }, 480);
            }

            protected override bool OnHover(HoverEvent e)
            {
                if (!isEnabled)
                    return false;

                onHover?.Invoke();
                bg.FadeTo(primary ? 1f : 0.16f, 120, Easing.OutQuad);
                this.ScaleTo(1.03f, 140, Easing.OutQuint);
                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                bg.FadeTo(primary ? 0.92f : 1f, 160, Easing.OutQuad);
                this.ScaleTo(1f, 160, Easing.OutQuint);
                base.OnHoverLost(e);
            }
        }

        // ─── Question Views (All 6 Types) ──────────────────────────────

        private partial class SingleChoiceQuestionView : FillFlowContainer
        {
            private readonly List<ChoiceCard> cards = new List<ChoiceCard>();

            public SingleChoiceQuestionView(APIPollQuestion q, string initialValue, Action<string> onChanged, Color4 accent, Action playHover, Action playSelect)
            {
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
                Direction = FillDirection.Vertical;
                Spacing = new Vector2(0, 8);

                foreach (var opt in q.Options ?? Array.Empty<APIPollOption>())
                {
                    Color4 optAccent = ResolveOptionColor(opt.Color, accent, out bool hasCustomColor);
                    var card = new ChoiceCard(opt.Label, multi: false, optAccent, hasCustomColor, playHover, () =>
                    {
                        playSelect?.Invoke();
                        foreach (var c in cards)
                            c.SetSelected(c.OptionId == opt.Id);
                        onChanged?.Invoke(opt.Id);
                    })
                    {
                        OptionId = opt.Id,
                    };
                    card.SetSelected(string.Equals(opt.Id, initialValue, StringComparison.Ordinal));
                    cards.Add(card);
                    Add(card);
                }
            }
        }

        private partial class MultiChoiceQuestionView : FillFlowContainer
        {
            private readonly HashSet<string> selected;
            private readonly int maxSelect;
            private readonly List<ChoiceCard> cards = new List<ChoiceCard>();

            public MultiChoiceQuestionView(APIPollQuestion q, List<string> initialValues, Action<List<string>> onChanged, Color4 accent, Action playHover, Action playCheckOn, Action playCheckOff, Action playError)
            {
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
                Direction = FillDirection.Vertical;
                Spacing = new Vector2(0, 8);

                selected = new HashSet<string>(initialValues ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
                maxSelect = q.MaxSelect > 0 ? q.MaxSelect : (q.Options?.Length ?? 10);

                foreach (var opt in q.Options ?? Array.Empty<APIPollOption>())
                {
                    Color4 optAccent = ResolveOptionColor(opt.Color, accent, out bool hasCustomColor);
                    ChoiceCard card = null;
                    card = new ChoiceCard(opt.Label, multi: true, optAccent, hasCustomColor, playHover, () =>
                    {
                        if (selected.Contains(opt.Id))
                        {
                            selected.Remove(opt.Id);
                            card.SetSelected(false);
                            playCheckOff?.Invoke();
                        }
                        else
                        {
                            if (selected.Count >= maxSelect)
                            {
                                playError?.Invoke();
                                card.ShakeLimit();
                                return;
                            }

                            selected.Add(opt.Id);
                            card.SetSelected(true);
                            playCheckOn?.Invoke();
                        }

                        onChanged?.Invoke(selected.ToList());
                    })
                    {
                        OptionId = opt.Id,
                    };
                    card.SetSelected(selected.Contains(opt.Id));
                    cards.Add(card);
                    Add(card);
                }
            }
        }

        private partial class ChoiceCard : OsuClickableContainer
        {
            public string OptionId { get; set; }

            private readonly bool multi;
            private readonly Color4 accent;
            private readonly bool hasCustomColor;
            private readonly Action playHover;
            private readonly Box fillBg;
            private readonly Container indicatorBox;
            private readonly Drawable indicatorMark;
            private readonly OsuSpriteText labelText;
            private bool isSelected;

            public ChoiceCard(string label, bool multi, Color4 accent, bool hasCustomColor, Action playHover, Action onClick)
            {
                this.multi = multi;
                this.accent = accent;
                this.hasCustomColor = hasCustomColor;
                this.playHover = playHover;
                Action = onClick;

                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
                Masking = true;
                CornerRadius = BriefingTheme.CornerSm;
                BorderThickness = 1.5f;
                BorderColour = idleBorderColour();

                indicatorMark = multi
                    ? new SpriteIcon
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Size = new Vector2(11),
                        Icon = FontAwesome.Solid.Check,
                        Colour = Color4.White,
                        Alpha = 0,
                    }
                    : new Circle
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Size = new Vector2(9),
                        Colour = accent,
                        Alpha = 0,
                    };

                Children = new Drawable[]
                {
                    fillBg = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = idleFillColour(),
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(12, 0),
                        Padding = new MarginPadding { Horizontal = 14, Vertical = 12 },
                        Children = new Drawable[]
                        {
                            indicatorBox = new Container
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Size = new Vector2(20),
                                Masking = true,
                                CornerRadius = multi ? 5 : 10,
                                BorderThickness = 1.8f,
                                BorderColour = idleIndicatorBorderColour(),
                                Children = new Drawable[]
                                {
                                    new Box
                                    {
                                        RelativeSizeAxes = Axes.Both,
                                        Colour = Color4.Transparent,
                                    },
                                    indicatorMark,
                                },
                            },
                            labelText = new TruncatingSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Font = OsuFont.Torus.With(size: 14.5f, weight: FontWeight.Medium),
                                Colour = Color4.White.Opacity(0.9f),
                                Text = label ?? string.Empty,
                                MaxWidth = 510,
                            },
                        },
                    },
                };
            }

            private Color4 idleBorderColour() => hasCustomColor ? accent.Opacity(0.24f) : Color4.White.Opacity(0.14f);
            private Color4 idleFillColour() => hasCustomColor ? accent.Opacity(0.055f) : Color4.White.Opacity(0.05f);
            private Color4 idleIndicatorBorderColour() => hasCustomColor ? accent.Opacity(0.62f) : Color4.White.Opacity(0.45f);

            public void SetSelected(bool selected)
            {
                isSelected = selected;
                BorderColour = selected ? accent : idleBorderColour();
                fillBg.FadeColour(selected ? accent.Opacity(0.20f) : idleFillColour(), 150, Easing.OutQuad);
                indicatorBox.BorderColour = selected ? accent : idleIndicatorBorderColour();
                if (multi && indicatorBox.Children[0] is Box innerBg)
                    innerBg.FadeColour(selected ? accent : Color4.Transparent, 150, Easing.OutQuad);
                indicatorMark.FadeTo(selected ? 1f : 0f, 140, Easing.OutQuint);
                if (selected)
                    indicatorMark.ScaleTo(0.6f).ScaleTo(1f, 220, Easing.OutBack);
                labelText.Colour = selected ? Color4.White : Color4.White.Opacity(0.88f);
            }

            public void ShakeLimit()
            {
                this.MoveToX(-6, 45, Easing.OutQuad)
                    .Then().MoveToX(6, 45, Easing.OutQuad)
                    .Then().MoveToX(0, 60, Easing.OutQuad);
            }

            protected override bool OnHover(HoverEvent e)
            {
                playHover?.Invoke();
                if (!isSelected)
                {
                    fillBg.FadeColour(hasCustomColor ? accent.Opacity(0.12f) : Color4.White.Opacity(0.10f), 120, Easing.OutQuad);
                    BorderColour = hasCustomColor ? accent.Opacity(0.55f) : Color4.White.Opacity(0.28f);
                }

                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                if (!isSelected)
                {
                    fillBg.FadeColour(idleFillColour(), 150, Easing.OutQuad);
                    BorderColour = idleBorderColour();
                }

                base.OnHoverLost(e);
            }
        }

        private partial class ScaleQuestionView : FillFlowContainer
        {
            private readonly List<ScalePill> pills = new List<ScalePill>();
            private readonly OsuSpriteText valueCaption;

            public ScaleQuestionView(APIPollQuestion q, int? initialValue, Action<int> onChanged, Action playHover, Action playSelect)
            {
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
                Direction = FillDirection.Vertical;
                Spacing = new Vector2(0, 12);

                int min = q.Min;
                int max = q.Max > min ? q.Max : min + 4;
                int count = max - min + 1;
                float pillWidth = count <= 5 ? 96f : 48f;

                var strip = new FillFlowContainer
                {
                    Anchor = Anchor.TopCentre,
                    Origin = Anchor.TopCentre,
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(count <= 5 ? 10 : 7, 0),
                    Margin = new MarginPadding { Top = 10 },
                };

                for (int v = min; v <= max; v++)
                {
                    int captured = v;
                    float t = count > 1 ? (float)(v - min) / (count - 1) : 1f;
                    Color4 tint = lerpScaleColor(t);

                    var pill = new ScalePill(captured, pillWidth, tint, playHover, () =>
                    {
                        playSelect?.Invoke();
                        foreach (var p in pills)
                            p.SetSelected(p.Value == captured);
                        valueCaption.Text = $"Selected: {captured} / {max}";
                        valueCaption.FadeColour(tint, 150);
                        onChanged?.Invoke(captured);
                    });
                    pill.SetSelected(initialValue == captured);
                    pills.Add(pill);
                    strip.Add(pill);
                }

                Add(strip);

                if (!string.IsNullOrEmpty(q.MinLabel) || !string.IsNullOrEmpty(q.MaxLabel))
                {
                    Add(new Container
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Padding = new MarginPadding { Horizontal = 8 },
                        Children = new Drawable[]
                        {
                            new OsuSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Font = OsuFont.Torus.With(size: 12.5f),
                                Colour = BriefingTheme.AccentLoss.Opacity(0.9f),
                                Text = q.MinLabel ?? string.Empty,
                            },
                            new OsuSpriteText
                            {
                                Anchor = Anchor.CentreRight,
                                Origin = Anchor.CentreRight,
                                Font = OsuFont.Torus.With(size: 12.5f),
                                Colour = BriefingTheme.AccentGain.Opacity(0.9f),
                                Text = q.MaxLabel ?? string.Empty,
                            },
                        },
                    });
                }

                Add(valueCaption = new OsuSpriteText
                {
                    Anchor = Anchor.TopCentre,
                    Origin = Anchor.TopCentre,
                    Font = OsuFont.Torus.With(size: 13.5f, weight: FontWeight.SemiBold),
                    Colour = Color4.White.Opacity(0.6f),
                    Text = initialValue.HasValue ? $"Selected: {initialValue.Value} / {max}" : "Pick a number above",
                    Margin = new MarginPadding { Top = 6 },
                });
            }

            private static Color4 lerpScaleColor(float t)
            {
                if (t < 0.5f)
                    return interpolate(BriefingTheme.AccentLoss, BriefingTheme.AccentAmber, t * 2f);
                return interpolate(BriefingTheme.AccentAmber, BriefingTheme.AccentGain, (t - 0.5f) * 2f);
            }

            private static Color4 interpolate(Color4 a, Color4 b, float t) => new Color4(
                a.R + (b.R - a.R) * t,
                a.G + (b.G - a.G) * t,
                a.B + (b.B - a.B) * t,
                1f);
        }

        private partial class ScalePill : OsuClickableContainer
        {
            public int Value { get; }
            private readonly Color4 tint;
            private readonly Action playHover;
            private readonly Box fill;
            private readonly OsuSpriteText numText;
            private bool isSelected;

            public ScalePill(int value, float width, Color4 tint, Action playHover, Action onClick)
            {
                Value = value;
                this.tint = tint;
                this.playHover = playHover;
                Action = onClick;

                Size = new Vector2(width, 50);
                Masking = true;
                CornerRadius = BriefingTheme.CornerSm;
                BorderThickness = 1.5f;
                BorderColour = Color4.White.Opacity(0.16f);

                Children = new Drawable[]
                {
                    fill = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.White.Opacity(0.06f),
                    },
                    numText = new OsuSpriteText
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Font = OsuFont.TorusAlternate.With(size: 18, weight: FontWeight.Bold),
                        Colour = Color4.White.Opacity(0.88f),
                        Text = value.ToString(),
                    },
                };
            }

            public void SetSelected(bool selected)
            {
                isSelected = selected;
                BorderColour = selected ? tint : Color4.White.Opacity(0.16f);
                fill.FadeColour(selected ? tint.Opacity(0.26f) : Color4.White.Opacity(0.06f), 150, Easing.OutQuad);
                numText.Colour = selected ? Color4.White : Color4.White.Opacity(0.88f);
                this.ScaleTo(selected ? 1.08f : 1f, 200, Easing.OutBack);
            }

            protected override bool OnHover(HoverEvent e)
            {
                playHover?.Invoke();
                if (!isSelected)
                {
                    BorderColour = tint.Opacity(0.75f);
                    fill.FadeColour(tint.Opacity(0.14f), 120, Easing.OutQuad);
                    this.ScaleTo(1.06f, 150, Easing.OutQuint);
                }

                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                if (!isSelected)
                {
                    BorderColour = Color4.White.Opacity(0.16f);
                    fill.FadeColour(Color4.White.Opacity(0.06f), 150, Easing.OutQuad);
                    this.ScaleTo(1f, 150, Easing.OutQuint);
                }

                base.OnHoverLost(e);
            }
        }

        private partial class StarsQuestionView : FillFlowContainer
        {
            private static readonly string[] default_labels = { "Poor", "Fair", "Good", "Great", "Amazing" };
            private readonly List<StarButton> stars = new List<StarButton>();
            private readonly string[] labels;
            private readonly OsuSpriteText ratingLabel;
            private int selectedValue;
            private int hoveredValue;

            public StarsQuestionView(APIPollQuestion q, int? initialValue, Action<int> onChanged, Action playHover, Action playSelect)
            {
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
                Direction = FillDirection.Vertical;
                Spacing = new Vector2(0, 14);

                int maxStars = Math.Clamp(q.Max > 0 ? q.Max : 5, 3, 5);
                labels = (q.Labels != null && q.Labels.Length > 0) ? q.Labels : default_labels;
                selectedValue = initialValue ?? 0;

                var row = new FillFlowContainer
                {
                    Anchor = Anchor.TopCentre,
                    Origin = Anchor.TopCentre,
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(12, 0),
                    Margin = new MarginPadding { Top = 22 },
                };

                for (int i = 1; i <= maxStars; i++)
                {
                    int val = i;
                    var btn = new StarButton(
                        onHoverIn: () =>
                        {
                            playHover?.Invoke();
                            hoveredValue = val;
                            refreshVisuals();
                        },
                        onHoverOut: () =>
                        {
                            if (hoveredValue == val)
                                hoveredValue = 0;
                            refreshVisuals();
                        },
                        onClick: () =>
                        {
                            playSelect?.Invoke();
                            selectedValue = val;
                            refreshVisuals();
                            onChanged?.Invoke(val);
                        });
                    stars.Add(btn);
                    row.Add(btn);
                }

                Add(row);

                Add(ratingLabel = new OsuSpriteText
                {
                    Anchor = Anchor.TopCentre,
                    Origin = Anchor.TopCentre,
                    Font = OsuFont.Torus.With(size: 15, weight: FontWeight.SemiBold),
                    Colour = Color4.White.Opacity(0.65f),
                    Text = "Tap a star to rate",
                });

                refreshVisuals();
            }

            private void refreshVisuals()
            {
                int active = hoveredValue > 0 ? hoveredValue : selectedValue;
                for (int i = 0; i < stars.Count; i++)
                    stars[i].SetLit(i + 1 <= active, i + 1 == active);

                if (active > 0)
                {
                    string lbl = active - 1 < labels.Length ? labels[active - 1] : $"{active} / {stars.Count}";
                    ratingLabel.Text = $"{active} / {stars.Count} - {lbl}";
                    ratingLabel.FadeColour(BriefingTheme.AccentAmber, 120);
                }
                else
                {
                    ratingLabel.Text = "Tap a star to rate";
                    ratingLabel.FadeColour(Color4.White.Opacity(0.6f), 120);
                }
            }
        }

        private partial class StarButton : OsuClickableContainer
        {
            private readonly Action onHoverIn;
            private readonly Action onHoverOut;
            private readonly SpriteIcon starIcon;

            public StarButton(Action onHoverIn, Action onHoverOut, Action onClick)
            {
                this.onHoverIn = onHoverIn;
                this.onHoverOut = onHoverOut;
                Action = () =>
                {
                    starIcon.ScaleTo(1.28f, 110, Easing.OutQuad).Then().ScaleTo(1f, 220, Easing.OutBack);
                    onClick?.Invoke();
                };

                Size = new Vector2(56);
                Child = starIcon = new SpriteIcon
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Size = new Vector2(40),
                    Icon = FontAwesome.Solid.Star,
                    Colour = Color4.White.Opacity(0.18f),
                };
            }

            public void SetLit(bool lit, bool peak)
            {
                starIcon.FadeColour(lit ? BriefingTheme.AccentAmber : Color4.White.Opacity(0.18f), 120, Easing.OutQuad);
                if (peak)
                    this.ScaleTo(1.12f, 140, Easing.OutQuint);
                else
                    this.ScaleTo(1f, 160, Easing.OutQuint);
            }

            protected override bool OnHover(HoverEvent e)
            {
                onHoverIn?.Invoke();
                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                onHoverOut?.Invoke();
                base.OnHoverLost(e);
            }
        }

        private partial class YesNoQuestionView : GridContainer
        {
            private readonly YesNoCard yesCard;
            private readonly YesNoCard noCard;

            public YesNoQuestionView(APIPollQuestion q, bool? initialValue, Action<bool> onChanged, Action playHover, Action playSelect)
            {
                RelativeSizeAxes = Axes.X;
                Height = 140;
                Margin = new MarginPadding { Top = 14 };

                string yesLbl = string.IsNullOrWhiteSpace(q.YesLabel) ? "Yes" : q.YesLabel;
                string noLbl = string.IsNullOrWhiteSpace(q.NoLabel) ? "No" : q.NoLabel;

                yesCard = new YesNoCard(yesLbl, FontAwesome.Solid.CheckCircle, BriefingTheme.AccentGain, playHover, () =>
                {
                    playSelect?.Invoke();
                    yesCard.SetSelected(true);
                    noCard.SetSelected(false);
                    onChanged?.Invoke(true);
                });

                noCard = new YesNoCard(noLbl, FontAwesome.Solid.TimesCircle, BriefingTheme.AccentLoss, playHover, () =>
                {
                    playSelect?.Invoke();
                    yesCard.SetSelected(false);
                    noCard.SetSelected(true);
                    onChanged?.Invoke(false);
                });

                yesCard.SetSelected(initialValue == true);
                noCard.SetSelected(initialValue == false);

                ColumnDimensions = new[]
                {
                    new Dimension(),
                    new Dimension(GridSizeMode.Absolute, 14),
                    new Dimension(),
                };
                RowDimensions = new[] { new Dimension() };
                Content = new[]
                {
                    new Drawable[] { yesCard, Empty(), noCard },
                };
            }
        }

        private partial class YesNoCard : OsuClickableContainer
        {
            private readonly Color4 tint;
            private readonly Action playHover;
            private readonly Box fill;
            private readonly SpriteIcon icon;
            private bool isSelected;

            public YesNoCard(string label, IconUsage iconUsage, Color4 tint, Action playHover, Action onClick)
            {
                this.tint = tint;
                this.playHover = playHover;
                Action = onClick;

                RelativeSizeAxes = Axes.Both;
                Masking = true;
                CornerRadius = BriefingTheme.CornerMd;
                BorderThickness = 1.8f;
                BorderColour = Color4.White.Opacity(0.16f);

                Children = new Drawable[]
                {
                    fill = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.White.Opacity(0.05f),
                    },
                    new FillFlowContainer
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 10),
                        Padding = new MarginPadding { Horizontal = 16 },
                        Children = new Drawable[]
                        {
                            icon = new SpriteIcon
                            {
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Size = new Vector2(34),
                                Icon = iconUsage,
                                Colour = tint.Opacity(0.8f),
                            },
                            new TruncatingSpriteText
                            {
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Font = OsuFont.Torus.With(size: 15.5f, weight: FontWeight.SemiBold),
                                Colour = Color4.White,
                                Text = label,
                                MaxWidth = 240,
                            },
                        },
                    },
                };
            }

            public void SetSelected(bool selected)
            {
                isSelected = selected;
                BorderColour = selected ? tint : Color4.White.Opacity(0.16f);
                fill.FadeColour(selected ? tint.Opacity(0.22f) : Color4.White.Opacity(0.05f), 150, Easing.OutQuad);
                icon.FadeColour(selected ? tint : tint.Opacity(0.75f), 150, Easing.OutQuad);
                if (selected)
                    icon.ScaleTo(1.18f, 140, Easing.OutQuad).Then().ScaleTo(1f, 220, Easing.OutBack);
            }

            protected override bool OnHover(HoverEvent e)
            {
                playHover?.Invoke();
                if (!isSelected)
                {
                    BorderColour = tint.Opacity(0.6f);
                    fill.FadeColour(tint.Opacity(0.11f), 120, Easing.OutQuad);
                }

                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                if (!isSelected)
                {
                    BorderColour = Color4.White.Opacity(0.16f);
                    fill.FadeColour(Color4.White.Opacity(0.05f), 150, Easing.OutQuad);
                }

                base.OnHoverLost(e);
            }
        }

        private partial class TextQuestionView : FillFlowContainer
        {
            private readonly OsuSpriteText counterText;

            public TextQuestionView(APIPollQuestion q, string initialValue, Action<string> onChanged)
            {
                RelativeSizeAxes = Axes.X;
                AutoSizeAxes = Axes.Y;
                Direction = FillDirection.Vertical;
                Spacing = new Vector2(0, 8);
                Margin = new MarginPadding { Top = 6 };

                int maxLen = q.MaxLength > 0 ? q.MaxLength : 400;

                var textBox = new OsuTextBox
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 46,
                    PlaceholderText = string.IsNullOrWhiteSpace(q.Placeholder) ? "Type your thoughts here..." : q.Placeholder,
                    LengthLimit = maxLen,
                    Text = initialValue ?? string.Empty,
                };

                counterText = new OsuSpriteText
                {
                    Anchor = Anchor.TopRight,
                    Origin = Anchor.TopRight,
                    Font = OsuFont.Torus.With(size: 11.5f),
                    Colour = Color4.White.Opacity(0.5f),
                    Text = $"{(initialValue ?? string.Empty).Length} / {maxLen}",
                };

                textBox.Current.BindValueChanged(ev =>
                {
                    string val = ev.NewValue ?? string.Empty;
                    counterText.Text = $"{val.Length} / {maxLen}";
                    counterText.Colour = val.Length >= maxLen ? BriefingTheme.AccentAmber : Color4.White.Opacity(0.5f);
                    onChanged?.Invoke(val);
                });

                Add(textBox);
                Add(counterText);
            }
        }
    }
}
