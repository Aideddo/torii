// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Linq;
using System.Text.RegularExpressions;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Sample;
using osu.Framework.Bindables;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Game.Configuration;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Input.Bindings;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Overlays.Notifications;
using osu.Game.Overlays.ToriiBriefing;
using osu.Game.Scoring;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays.ReplayRender
{
    /// <summary>
    /// Remote o!rdr (issou.best) replay render panel wired to Torii's server-side o!rdr proxy.
    /// Lives at game root so polling notifications survive leaving the results screen.
    /// </summary>
    public partial class OrdrReplayRenderOverlay : VisibilityContainer, IKeyBindingHandler<GlobalAction>
    {
        [Cached]
        private readonly OverlayColourProvider colourProvider = new OverlayColourProvider(OverlayColourScheme.Red);

        [Resolved]
        private IAPIProvider api { get; set; }

        [Resolved(canBeNull: true)]
        private INotificationOverlay notifications { get; set; }

        [Resolved(canBeNull: true)]
        private OsuGame game { get; set; }

        private Container panel;
        private Container panelScaleWrapper;
        private OsuTextFlowContainer bodyFlow;
        private FormDropdown<string> resolutionDropdown;
        private OrdrSkinSelector skinSelector;
        private FormCheckBox motionBlurCheckBox;
        private FormCheckBox shareCheckBox;
        private Container motionBlurRow;
        private RenderPillButton generateButton;
        private OsuSpriteText cooldownText;
        private FillFlowContainer recentSection;
        private FillFlowContainer recentFlow;
        private Sample samplePopIn;
        private Sample samplePopOut;

        private Bindable<string> configResolution;
        private Bindable<string> configSkin;
        private Bindable<bool> configMotionBlur;
        private Bindable<bool> configShare;

        private long scoreId;
        private string scoreTitle = "";
        private bool submitting;
        private int cooldownRemaining;

        private static readonly Regex progress_percent = new Regex(@"(\d{1,3})\s*%", RegexOptions.Compiled);

        private Container visualContent = null!;

        public OrdrReplayRenderOverlay()
        {
            RelativeSizeAxes = Axes.Both;
            AlwaysPresent = true;
        }

        public override bool ReceivePositionalInputAt(Vector2 screenSpacePos) => State.Value == Visibility.Visible;
        protected override bool OnClick(ClickEvent e) => State.Value == Visibility.Visible;
        protected override bool OnMouseDown(MouseDownEvent e) => State.Value == Visibility.Visible;

        protected override void Update()
        {
            base.Update();

            if (State.Value != Visibility.Visible || panelScaleWrapper == null)
                return;

            Vector2 natural = panelScaleWrapper.DrawSize;
            if (natural.X <= 0 || natural.Y <= 0 || DrawHeight <= 0 || DrawWidth <= 0)
                return;

            float fit = Math.Min(1f, Math.Min(DrawHeight * 0.95f / natural.Y, DrawWidth * 0.95f / natural.X));
            panelScaleWrapper.Scale = new Vector2(fit);
        }

        [BackgroundDependencyLoader]
        private void load(AudioManager audio, OsuConfigManager config)
        {
            samplePopIn = audio?.Samples.Get(@"UI/overlay-big-pop-in");
            samplePopOut = audio?.Samples.Get(@"UI/overlay-big-pop-out");

            configResolution = config.GetBindable<string>(OsuSetting.ToriiOrdrResolution);
            configSkin = config.GetBindable<string>(OsuSetting.ToriiOrdrSkin);
            configMotionBlur = config.GetBindable<bool>(OsuSetting.ToriiRenderMotionBlur);
            configShare = config.GetBindable<bool>(OsuSetting.ToriiRenderShare);

            FillFlowContainer content;

            InternalChild = visualContent = new Container
            {
                RelativeSizeAxes = Axes.Both,
                Alpha = 0,
            };

            visualContent.Children = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = Color4.Black,
                    Alpha = 0.6f,
                },
                panelScaleWrapper = new Container
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    AutoSizeAxes = Axes.Both,
                    Child = panel = new BriefingGlass
                    {
                        Width = 560,
                        AutoSizeAxes = Axes.Y,
                        CornerSize = BriefingTheme.CornerLg,
                        SpecularStrength = 0.18f,
                        SpecularHeight = 70,
                        ShadowOpacity = 0.4f,
                        ShadowRadius = 30,
                        RelativeContentSize = Axes.X,
                        Child = new Container
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Children = new Drawable[]
                            {
                                content = new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, BriefingTheme.SpacingMd),
                                    Padding = new MarginPadding(BriefingTheme.SpacingXl),
                                },
                                new CloseButton
                                {
                                    Anchor = Anchor.TopRight,
                                    Origin = Anchor.TopRight,
                                    Margin = new MarginPadding(BriefingTheme.SpacingMd),
                                    Action = Hide,
                                },
                            },
                        },
                    },
                },
            };

            content.AddRange(new Drawable[]
            {
                new FillFlowContainer
                {
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(BriefingTheme.SpacingSm, 0),
                    Children = new Drawable[]
                    {
                        new SpriteIcon
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Icon = FontAwesome.Solid.ToriiGate,
                            Size = new Vector2(BriefingTheme.TypeBody),
                            Colour = BriefingTheme.AccentPink,
                        },
                        new OsuSpriteText
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Text = "TORII × O!RDR (ISSOU)",
                            Font = OsuFont.GetFont(size: BriefingTheme.TypeCaption, weight: FontWeight.Bold),
                            Colour = BriefingTheme.AccentPink,
                        },
                    },
                },
                new OsuSpriteText
                {
                    Text = "Render replay via o!rdr",
                    Font = OsuFont.GetFont(size: BriefingTheme.TypeTitle, weight: FontWeight.SemiBold),
                },
                bodyFlow = new OsuTextFlowContainer(t => t.Font = OsuFont.GetFont(size: BriefingTheme.TypeBody))
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Colour = Color4.White.Opacity(BriefingTheme.InkSecondary),
                },
                new BriefingGlass
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    CornerSize = BriefingTheme.CornerMd,
                    SurfaceLift = 1.25f,
                    Child = new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, BriefingTheme.SpacingSm),
                        Padding = new MarginPadding(BriefingTheme.SpacingMd),
                        Children = new Drawable[]
                        {
                            resolutionDropdown = new FormDropdown<string>
                            {
                                Caption = "Resolution",
                                HintText = "720p for everyone. 1080p comes with supporter.",
                                Items = new[] { @"960x540", @"1280x720" },
                                NewFeatureId = NewFeatureRegistry.ReplayRender,
                            },
                            skinSelector = new OrdrSkinSelector(),
                            motionBlurRow = new Container
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Child = motionBlurCheckBox = new FormCheckBox
                                {
                                    Caption = "Motion blur",
                                    HintText = "Smooths fast motion (960fps). Supporter only.",
                                },
                            },
                            shareCheckBox = new FormCheckBox
                            {
                                Caption = "Also share it in Discord",
                                HintText = "Off keeps it to you (the link still lands here and in your recent renders). "
                                           + "On also drops it in the community renders channel.",
                            },
                        },
                    },
                },
                cooldownText = new OsuSpriteText
                {
                    Text = "",
                    Font = OsuFont.GetFont(size: BriefingTheme.TypeCaption, weight: FontWeight.SemiBold),
                    Colour = BriefingTheme.AccentAmber,
                    Alpha = 0,
                },
                generateButton = new RenderPillButton
                {
                    Anchor = Anchor.TopCentre,
                    Origin = Anchor.TopCentre,
                    Width = 340,
                    Height = 44,
                    LabelText = "Generate with issou",
                    Action = submit,
                },
                recentSection = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, BriefingTheme.SpacingSm),
                    Alpha = 0,
                    Children = new Drawable[]
                    {
                        new OsuSpriteText
                        {
                            Text = "YOUR RECENT O!RDR RENDERS",
                            Font = OsuFont.GetFont(size: BriefingTheme.TypeCaption, weight: FontWeight.Bold),
                            Colour = Color4.White.Opacity(BriefingTheme.InkTertiary),
                        },
                        recentFlow = new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Spacing = new Vector2(0, 2),
                        },
                    },
                },
            });

            bodyFlow.Text = "o!rdr (issou.best) renders your online replay remotely on volunteer machines, so it lands anywhere from "
                            + "a minute to a few depending on queue length.";

            string initialRes = configResolution.Value is @"960x540" or @"1280x720"
                ? configResolution.Value
                : @"1280x720";
            resolutionDropdown.Current.Value = initialRes;
            skinSelector.Current.Value = string.IsNullOrWhiteSpace(configSkin.Value) ? @"default" : configSkin.Value;
            motionBlurCheckBox.Current.Value = configMotionBlur.Value;
            shareCheckBox.Current.Value = configShare.Value;

            resolutionDropdown.Current.BindValueChanged(v => configResolution.Value = v.NewValue);
            skinSelector.Current.BindValueChanged(v => configSkin.Value = v.NewValue);
            motionBlurCheckBox.Current.BindValueChanged(v => configMotionBlur.Value = v.NewValue);
            shareCheckBox.Current.BindValueChanged(v => configShare.Value = v.NewValue);
        }

        public void ShowFor(ScoreInfo score)
        {
            if (score == null || score.OnlineID <= 0)
                return;

            scoreId = score.OnlineID;
            scoreTitle = score.BeatmapInfo?.ToString() ?? "your replay";

            bool supporter = api?.LocalUser?.Value?.IsSupporter == true;
            string[] resolutions = supporter
                ? new[] { @"960x540", @"1280x720", @"1920x1080" }
                : new[] { @"960x540", @"1280x720" };

            resolutionDropdown.Items = resolutions;
            string desired = configResolution.Value;
            if (!resolutions.Contains(desired))
                desired = @"1280x720";
            resolutionDropdown.Current.Value = desired;

            motionBlurRow.Alpha = supporter ? 1 : 0;
            motionBlurRow.AlwaysPresent = false;

            skinSelector.Prime();
            refreshCooldown();
            loadRecentRenders();
            Show();
        }

        private void loadRecentRenders()
        {
            recentSection.Alpha = 0;

            var req = new GetMyReplayRendersRequest();
            req.Success += resp => Schedule(() =>
            {
                if (IsDisposed) return;

                recentFlow.Clear();
                int shown = 0;
                foreach (var r in resp.Renders)
                {
                    if (string.IsNullOrEmpty(r.VideoUrl))
                        continue;

                    string url = r.VideoUrl;
                    string title = string.IsNullOrWhiteSpace(r.BeatmapTitle) ? "replay" : r.BeatmapTitle;
                    recentFlow.Add(new RecentRenderRow(title, () => game?.OpenUrlExternally(url)));

                    if (++shown >= 3)
                        break;
                }

                recentSection.Alpha = shown > 0 ? 1 : 0;
            });
            req.Failure += _ => { };
            api?.Queue(req);
        }

        private void refreshCooldown()
        {
            cooldownRemaining = 0;
            updateCooldownDisplay();

            var req = new GetReplayRenderCooldownRequest();
            req.Success += resp => Schedule(() =>
            {
                if (IsDisposed) return;

                cooldownRemaining = resp.SecondsRemaining;
                updateCooldownDisplay();
                if (cooldownRemaining > 0)
                    tickCooldown();
            });
            req.Failure += _ => { };
            api?.Queue(req);
        }

        private void tickCooldown()
        {
            Scheduler.AddDelayed(() =>
            {
                if (IsDisposed || State.Value != Visibility.Visible) return;

                cooldownRemaining = Math.Max(0, cooldownRemaining - 1);
                updateCooldownDisplay();
                if (cooldownRemaining > 0)
                    tickCooldown();
            }, 1000);
        }

        private void updateCooldownDisplay()
        {
            if (cooldownRemaining > 0)
            {
                cooldownText.Text = $"Next render available in {cooldownRemaining / 60}:{cooldownRemaining % 60:00}";
                cooldownText.FadeIn(120);
                generateButton.Enabled.Value = false;
            }
            else
            {
                cooldownText.FadeOut(120);
                generateButton.Enabled.Value = !submitting;
            }
        }

        private void submit()
        {
            if (submitting || scoreId <= 0)
                return;

            submitting = true;
            generateButton.Enabled.Value = false;

            string skinName = string.IsNullOrWhiteSpace(skinSelector.Current.Value) ? @"default" : skinSelector.Current.Value.Trim();
            bool supporter = api?.LocalUser?.Value?.IsSupporter == true;

            var req = new SubmitReplayRenderRequest(
                scoreId,
                resolutionDropdown.Current.Value,
                skinName,
                supporter && motionBlurCheckBox.Current.Value,
                shareCheckBox.Current.Value);

            req.Success += resp => Schedule(() =>
            {
                if (IsDisposed) return;

                submitting = false;
                Hide();
                beginTracking(resp.RenderId);
            });

            req.Failure += e => Schedule(() =>
            {
                if (IsDisposed) return;

                submitting = false;
                notifications?.Post(new SimpleErrorNotification
                {
                    Text = $"Couldn't start the o!rdr render: {e.Message}",
                });
                refreshCooldown();
            });

            api?.Queue(req);
        }

        private void beginTracking(long renderId)
        {
            var notification = new ProgressNotification
            {
                Text = $"In o!rdr's queue: {scoreTitle}",
                CompletionText = $"o!rdr video ready! Click to watch: {scoreTitle}",
                State = ProgressNotificationState.Queued,
            };

            notifications?.Post(notification);
            pollRender(renderId, notification);
        }

        private void pollRender(long renderId, ProgressNotification notification)
        {
            Scheduler.AddDelayed(() =>
            {
                if (IsDisposed) return;

                if (notification.State == ProgressNotificationState.Cancelled)
                    return;

                var req = new GetReplayRenderStatusRequest(renderId);

                req.Success += status => Schedule(() =>
                {
                    if (IsDisposed) return;

                    if (status.IsDone)
                    {
                        string url = status.VideoUrl;
                        notification.CompletionClickAction = () =>
                        {
                            game?.OpenUrlExternally(url);
                            return true;
                        };
                        notification.State = ProgressNotificationState.Completed;
                        return;
                    }

                    if (status.IsFailed)
                    {
                        notification.State = ProgressNotificationState.Cancelled;
                        notifications?.Post(new SimpleErrorNotification
                        {
                            Text = $"o!rdr render failed: {status.ErrorMessage ?? "the render service gave up on this replay."}",
                        });
                        return;
                    }

                    string progress = string.IsNullOrWhiteSpace(status.Progress) ? "Waiting in the queue" : status.Progress.Trim();
                    bool inQueue = progress.Contains("queue", StringComparison.OrdinalIgnoreCase);

                    string host = string.IsNullOrWhiteSpace(status.Renderer) ? null : status.Renderer.Trim();
                    string line = host != null && !inQueue ? $"{progress} · {host}" : progress;
                    notification.Text = $"{line}: {scoreTitle}";
                    notification.State = inQueue ? ProgressNotificationState.Queued : ProgressNotificationState.Active;

                    var match = progress_percent.Match(progress);
                    if (match.Success && float.TryParse(match.Groups[1].Value, out float pct))
                        notification.Progress = Math.Clamp(pct / 100f, 0f, 1f);

                    pollRender(renderId, notification);
                });

                req.Failure += _ => Schedule(() =>
                {
                    if (IsDisposed) return;
                    pollRender(renderId, notification);
                });

                api?.Queue(req);
            }, 5000);
        }

        public bool OnPressed(KeyBindingPressEvent<GlobalAction> e)
        {
            if (e.Repeat)
                return false;

            if (e.Action == GlobalAction.Back && State.Value == Visibility.Visible)
            {
                Hide();
                return true;
            }

            return false;
        }

        public void OnReleased(KeyBindingReleaseEvent<GlobalAction> e)
        {
        }

        protected override void PopIn()
        {
            samplePopIn?.Play();
            visualContent.Alpha = 1;

            this.FadeIn(BriefingTheme.HoverDuration, Easing.OutQuint);
            panel.MoveToY(20).MoveToY(0, BriefingTheme.EntranceDuration, Easing.OutQuint);
        }

        protected override void PopOut()
        {
            samplePopOut?.Play();

            this.FadeOut(BriefingTheme.DismissDuration, Easing.OutQuint);
            panel.MoveToY(10, BriefingTheme.DismissDuration, Easing.OutQuint);
            visualContent.Delay(BriefingTheme.DismissDuration).FadeOut();
        }

        private partial class CloseButton : OsuClickableContainer
        {
            private Box background;
            private SpriteIcon icon;

            public CloseButton()
            {
                Size = new Vector2(28);
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Masking = true;
                CornerRadius = 14;

                Children = new Drawable[]
                {
                    background = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.White.Opacity(0.08f),
                    },
                    icon = new SpriteIcon
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Icon = FontAwesome.Solid.Times,
                        Size = new Vector2(12),
                        Colour = Color4.White.Opacity(BriefingTheme.InkSecondary),
                    },
                };
            }

            protected override bool OnHover(HoverEvent e)
            {
                background.FadeColour(Color4.White.Opacity(0.16f), 120, Easing.OutQuint);
                icon.FadeColour(Color4.White, 120, Easing.OutQuint);
                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                background.FadeColour(Color4.White.Opacity(0.08f), 200, Easing.OutQuint);
                icon.FadeColour(Color4.White.Opacity(BriefingTheme.InkSecondary), 200, Easing.OutQuint);
                base.OnHoverLost(e);
            }
        }

        private partial class RecentRenderRow : OsuClickableContainer
        {
            private readonly string title;
            private Box hover;

            public RecentRenderRow(string title, Action action)
            {
                this.title = title;
                Action = action;
                RelativeSizeAxes = Axes.X;
                Height = 24;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Masking = true;
                CornerRadius = BriefingTheme.CornerSm;

                Children = new Drawable[]
                {
                    hover = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = Color4.White.Opacity(0.06f),
                        Alpha = 0,
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.Y,
                        AutoSizeAxes = Axes.X,
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(BriefingTheme.SpacingSm, 0),
                        Padding = new MarginPadding { Left = BriefingTheme.SpacingSm, Right = BriefingTheme.SpacingSm },
                        Children = new Drawable[]
                        {
                            new SpriteIcon
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Icon = FontAwesome.Solid.PlayCircle,
                                Size = new Vector2(11),
                                Colour = BriefingTheme.AccentPink,
                            },
                            new OsuSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Text = title,
                                Font = OsuFont.GetFont(size: BriefingTheme.TypeCaption),
                                Colour = Color4.White.Opacity(BriefingTheme.InkSecondary),
                            },
                        },
                    },
                };
            }

            protected override bool OnHover(HoverEvent e)
            {
                hover.FadeIn(80);
                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                hover.FadeOut(120);
                base.OnHoverLost(e);
            }
        }

        private partial class RenderPillButton : OsuClickableContainer
        {
            public string LabelText { private get; init; } = "Generate with issou";

            private Box background;

            [BackgroundDependencyLoader]
            private void load()
            {
                Masking = true;
                CornerRadius = 22;
                CornerExponent = BriefingTheme.SquircleExponent;

                Children = new Drawable[]
                {
                    background = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = new Color4(220, 68, 92, 255),
                    },
                    new OsuSpriteText
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Text = LabelText,
                        Font = OsuFont.GetFont(size: BriefingTheme.TypeBody, weight: FontWeight.SemiBold),
                    },
                };

                Enabled.BindValueChanged(e =>
                {
                    this.FadeTo(e.NewValue ? 1f : 0.4f, 120, Easing.OutQuint);
                }, true);
            }

            protected override bool OnHover(HoverEvent e)
            {
                if (Enabled.Value)
                    background.FadeColour(new Color4(240, 92, 116, 255), 120, Easing.OutQuint);
                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                background.FadeColour(new Color4(220, 68, 92, 255), 200, Easing.OutQuint);
                base.OnHoverLost(e);
            }
        }
    }
}
