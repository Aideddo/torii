// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Newtonsoft.Json.Serialization;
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
using osu.Framework.Localisation;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Cosmetics;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserEffects;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Input.Bindings;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.Leaderboards;
using osu.Game.Overlays.Cosmetics;
using osu.Game.Overlays.Notifications;
using osu.Game.Overlays.ToriiBriefing;
using osu.Game.Scoring;
using osu.Game.Scoring.Legacy;
using osu.Game.Screens.Play.Leaderboards;
using osu.Game.Skinning;
using osu.Game.Users;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays.ReplayRender
{
    /// <summary>
    /// Torii built-in MP4 replay renderer panel: renders replays directly into Storage/renders/ as .mp4
    /// using Torii's embedded offscreen engine + FFmpeg.
    /// Supports every Torii mod as well as local and online scores.
    /// </summary>
    public partial class ReplayRenderOverlay : VisibilityContainer, IKeyBindingHandler<GlobalAction>
    {
        [Cached]
        private readonly OverlayColourProvider colourProvider = new OverlayColourProvider(OverlayColourScheme.Red);

        [Resolved]
        private IAPIProvider api { get; set; }

        [Resolved(canBeNull: true)]
        private INotificationOverlay notifications { get; set; }

        [Resolved(canBeNull: true)]
        private OsuGame game { get; set; }

        [Resolved]
        private GameHost host { get; set; }

        [Resolved]
        private Storage storage { get; set; }

        [Resolved]
        private ScoreManager scoreManager { get; set; }

        [Resolved]
        private BeatmapManager beatmapManager { get; set; }

        [Resolved]
        private SkinManager skinManager { get; set; }

        [Resolved]
        private RealmAccess realm { get; set; }

        [Resolved]
        private OsuConfigManager config { get; set; }

        [Resolved(canBeNull: true)]
        private LeaderboardManager leaderboardManager { get; set; }

        [Resolved(canBeNull: true)]
        private ToriiCosmeticsManager cosmetics { get; set; }

        private Container panel;
        private Container panelScaleWrapper;
        private OsuTextFlowContainer bodyFlow;
        private FormDropdown<string> resolutionDropdown;
        private FormDropdown<int> fpsDropdown;
        private LocalSkinSelector skinSelector;
        private FormCheckBox motionBlurCheckBox;
        private FormCheckBox showHudCheckBox;
        private FormCheckBox shareCheckBox;
        private FormCheckBox showCosmeticsCheckBox;
        private InventoryOptionDropdown auraDropdown;
        private InventoryOptionDropdown nameColourDropdown;
        private InventoryOptionDropdown cursorTrailDropdown;
        private FillFlowContainer cosmeticInventorySection;
        private RenderPillButton generateButton;
        private OsuSpriteText statusHintText;
        private FillFlowContainer recentSection;
        private FillFlowContainer recentFlow;
        private Sample samplePopIn;
        private Sample samplePopOut;

        private Bindable<string> configResolution;
        private Bindable<string> configSkin;
        private Bindable<bool> configMotionBlur;
        private Bindable<int> configFps;
        private Bindable<bool> configShowHud;
        private Bindable<bool> configShare;
        private Bindable<bool> configShowCosmetics;
        private Bindable<string> configAura;
        private Bindable<string> configNameColour;
        private Bindable<string> configCursorTrail;

        private APIAuraCatalog cachedAuraCatalog;
        private static readonly HttpClient avatar_http_client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        private static readonly HttpClient catbox_upload_http_client = createCatboxUploadClient();

        private static HttpClient createCatboxUploadClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(@"Torii/1.0");
            return client;
        }

        private ScoreInfo currentScore;
        private string scoreTitle = string.Empty;
        private bool submitting;
        private bool dynamicBindingsWired;
        private bool updatingShareAvailability;
        private Container visualContent = null!;

        public ReplayRenderOverlay()
        {
            RelativeSizeAxes = Axes.Both;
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

            configResolution = config.GetBindable<string>(OsuSetting.ToriiRenderResolution);
            configSkin = config.GetBindable<string>(OsuSetting.ToriiRenderSkin);
            configMotionBlur = config.GetBindable<bool>(OsuSetting.ToriiRenderMotionBlur);
            configFps = config.GetBindable<int>(OsuSetting.ToriiRenderFps);
            configShowHud = config.GetBindable<bool>(OsuSetting.ToriiRenderShowHud);
            configShare = config.GetBindable<bool>(OsuSetting.ToriiRenderShare);
            configShowCosmetics = config.GetBindable<bool>(OsuSetting.ToriiRenderShowCosmetics);
            configAura = config.GetBindable<string>(OsuSetting.ToriiRenderAura);
            configNameColour = config.GetBindable<string>(OsuSetting.ToriiRenderNameColour);
            configCursorTrail = config.GetBindable<string>(OsuSetting.ToriiRenderCursorTrail);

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
                            Text = "TORII LOCAL RENDERER",
                            Font = OsuFont.GetFont(size: BriefingTheme.TypeCaption, weight: FontWeight.Bold),
                            Colour = BriefingTheme.AccentPink,
                        },
                    },
                },
                new OsuSpriteText
                {
                    Text = "Render replay to video",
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
                                HintText = "Video output size rendered offscreen via Torii's engine.",
                                Items = new[] { @"960x540", @"1280x720", @"1920x1080", @"2560x1440" },
                                NewFeatureId = NewFeatureRegistry.ReplayRender,
                            },
                            fpsDropdown = new FormDropdown<int>
                            {
                                Caption = "Frame rate (FPS)",
                                HintText = "30 FPS (fastest), 60 FPS, or 120 FPS output video.",
                                Items = new[] { 30, 60, 120 },
                            },
                            skinSelector = new LocalSkinSelector(),
                            motionBlurCheckBox = new FormCheckBox
                            {
                                Caption = "Motion blur",
                                HintText = "Accumulates 480Hz subframes for smooth high-speed cursor motion.",
                            },
                            showHudCheckBox = new FormCheckBox
                            {
                                Caption = "Show gameplay HUD",
                                HintText = "Include score, combo, HP bar, online leaderboard, and key overlay.",
                            },
                            shareCheckBox = new FormCheckBox
                            {
                                Caption = "Also share it in Discord",
                                HintText = "Uploads the rendered MP4 to Catbox (<200 MB) and posts live status + preview via Torii Bot (720p/1080p at 30/60 FPS, online scores only).",
                            },
                            showCosmeticsCheckBox = new FormCheckBox
                            {
                                Caption = "Show Torii auras & cosmetics",
                                HintText = "Show online leaderboard auras and apply your selected inventory cosmetics.",
                            },
                            cosmeticInventorySection = new FillFlowContainer
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Direction = FillDirection.Vertical,
                                Spacing = new Vector2(0, BriefingTheme.SpacingSm),
                                Children = new Drawable[]
                                {
                                    auraDropdown = new InventoryOptionDropdown
                                    {
                                        Caption = "Aura (inventory)",
                                        HintText = "Pick an aura from your cosmetic inventory.",
                                    },
                                    nameColourDropdown = new InventoryOptionDropdown
                                    {
                                        Caption = "Name colour (inventory)",
                                        HintText = "Pick a username colour from your cosmetic inventory.",
                                    },
                                    cursorTrailDropdown = new InventoryOptionDropdown
                                    {
                                        Caption = "Cursor trail (inventory)",
                                        HintText = "Keep skin default or equip an owned Torii cursor trail.",
                                    },
                                },
                            },
                        },
                    },
                },
                statusHintText = new OsuSpriteText
                {
                    Text = string.Empty,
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
                    LabelText = "Render MP4 video",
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
                            Text = "LOCAL RENDERS",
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

            bodyFlow.Text = "Renders an MP4 video directly using Torii's full engine — "
                            + "100% compatible with every Torii mod (Amplify, Hit Sounder, Pitch Adjust, "
                            + "Adaptive Speed, Difficulty Adjust, and all rulesets).";

            if (!new[] { @"960x540", @"1280x720", @"1920x1080", @"2560x1440" }.Contains(configResolution.Value))
                configResolution.Value = @"1280x720";

            if (configFps.Value != 30 && configFps.Value != 60 && configFps.Value != 120)
                configFps.Value = 60;

            resolutionDropdown.Current.Value = configResolution.Value;
            fpsDropdown.Current.Value = configFps.Value;
            motionBlurCheckBox.Current.Value = configMotionBlur.Value;
            showHudCheckBox.Current.Value = configShowHud.Value;
            shareCheckBox.Current.Value = configShare.Value;
            showCosmeticsCheckBox.Current.Value = configShowCosmetics.Value;
            cosmeticInventorySection.FadeTo(configShowCosmetics.Value ? 1f : 0.4f);

            resolutionDropdown.Current.BindValueChanged(v =>
            {
                configResolution.Value = v.NewValue;
                updateShareAvailability();
                checkRendererStatusHint();
            });
            fpsDropdown.Current.BindValueChanged(v =>
            {
                configFps.Value = v.NewValue;
                updateShareAvailability();
                checkRendererStatusHint();
            });
            motionBlurCheckBox.Current.BindValueChanged(v => configMotionBlur.Value = v.NewValue);
            showHudCheckBox.Current.BindValueChanged(v => configShowHud.Value = v.NewValue);
            shareCheckBox.Current.BindValueChanged(v =>
            {
                if (!updatingShareAvailability && !shareCheckBox.Current.Disabled)
                    configShare.Value = v.NewValue;
            });
            updateShareAvailability();
            showCosmeticsCheckBox.Current.BindValueChanged(v =>
            {
                configShowCosmetics.Value = v.NewValue;
                cosmeticInventorySection.FadeTo(v.NewValue ? 1f : 0.4f, 120, Easing.OutQuint);
            });
        }

        public void ShowFor(ScoreInfo score)
        {
            if (score == null)
                return;

            currentScore = score;
            scoreTitle = score.BeatmapInfo?.ToString() ?? "replay";

            skinSelector.Prime();
            if (!dynamicBindingsWired)
            {
                string savedSkin = string.IsNullOrWhiteSpace(configSkin.Value) ? "current" : configSkin.Value;
                skinSelector.Current.Value = skinSelector.Items.Contains(savedSkin, StringComparer.OrdinalIgnoreCase)
                    ? skinSelector.Items.First(k => string.Equals(k, savedSkin, StringComparison.OrdinalIgnoreCase))
                    : "current";
            }

            primeCosmeticInventory();

            if (!dynamicBindingsWired)
            {
                dynamicBindingsWired = true;
                skinSelector.Current.BindValueChanged(v =>
                {
                    if (!string.IsNullOrWhiteSpace(v.NewValue))
                        configSkin.Value = v.NewValue;
                });
                auraDropdown.Current.BindValueChanged(v =>
                {
                    if (v.NewValue != null) configAura.Value = v.NewValue;
                });
                nameColourDropdown.Current.BindValueChanged(v =>
                {
                    if (v.NewValue != null) configNameColour.Value = v.NewValue;
                });
                cursorTrailDropdown.Current.BindValueChanged(v =>
                {
                    if (v.NewValue != null) configCursorTrail.Value = v.NewValue;
                });
            }

            fetchAuraCatalogForInventory();
            loadRecentLocalRenders();
            updateShareAvailability();
            checkRendererStatusHint();
            Show();
        }

        private void updateShareAvailability()
        {
            if (shareCheckBox == null || resolutionDropdown == null || fpsDropdown == null || configShare == null)
                return;

            bool formatAllowed = LocalReplayRenderShareHelper.IsShareAllowedFormat(resolutionDropdown.Current.Value, fpsDropdown.Current.Value);
            bool onlineEligible = currentScore == null
                                  || (currentScore.OnlineID > 0 && api != null && api.IsLoggedIn);
            bool canShare = formatAllowed && onlineEligible;

            updatingShareAvailability = true;
            try
            {
                shareCheckBox.Current.Disabled = false;
                shareCheckBox.Current.Value = canShare && configShare.Value;
                shareCheckBox.Current.Disabled = !canShare;
            }
            finally
            {
                updatingShareAvailability = false;
            }
        }

        private void scheduleOnGame(Action action)
        {
            if (host?.UpdateThread?.Scheduler != null)
                host.UpdateThread.Scheduler.Add(action);
            else
                Schedule(action);
        }

        private void fetchAuraCatalogForInventory()
        {
            if (cachedAuraCatalog != null || api == null || !api.IsLoggedIn)
                return;

            var req = new GetAuraCatalogRequest();
            req.Success += catalog => scheduleOnGame(() =>
            {
                if (IsDisposed)
                    return;

                cachedAuraCatalog = catalog;
                primeCosmeticInventory();
            });
            api.Queue(req);
        }

        private void primeCosmeticInventory()
        {
            if (auraDropdown == null || nameColourDropdown == null || cursorTrailDropdown == null)
                return;

            APIUser localUser = api?.LocalUser.Value;

            // 1. Auras from inventory (bought + entitled role auras)
            var auraLabels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["profile"] = "Profile default",
                ["none"] = "None",
            };
            var auraKeys = new List<string> { "profile", "none" };

            foreach (var entry in BuyableAuraCatalog.All)
            {
                if (entry.Preset != null && (cosmetics?.IsOwned(entry.Id) ?? false) && !auraLabels.ContainsKey(entry.Id))
                {
                    auraLabels[entry.Id] = AuraCard.DisplayNameFor(entry.Id);
                    auraKeys.Add(entry.Id);
                }
            }

            if (cachedAuraCatalog?.Available != null)
            {
                foreach (var entry in cachedAuraCatalog.Available)
                {
                    if (BuyableAuraCatalog.GetById(entry.Id) != null)
                        continue;

                    if (AuraRegistry.GetById(entry.Id) != null && !auraLabels.ContainsKey(entry.Id))
                    {
                        auraLabels[entry.Id] = string.IsNullOrWhiteSpace(entry.DisplayName) ? AuraCard.DisplayNameFor(entry.Id) : entry.DisplayName;
                        auraKeys.Add(entry.Id);
                    }
                }
            }
            else if (localUser != null)
            {
                foreach (var preset in AuraRegistry.GetEntitledAuras(localUser))
                {
                    if (BuyableAuraCatalog.GetById(preset.AuraId) != null)
                        continue;

                    if (!auraLabels.ContainsKey(preset.AuraId))
                    {
                        auraLabels[preset.AuraId] = AuraCard.DisplayNameFor(preset.AuraId);
                        auraKeys.Add(preset.AuraId);
                    }
                }
            }

            auraDropdown.SetOptions(auraKeys, auraLabels);
            string savedAura = string.IsNullOrWhiteSpace(configAura?.Value) ? "profile" : configAura.Value;
            auraDropdown.Current.Value = auraLabels.ContainsKey(savedAura) ? savedAura : "profile";

            // 2. Name colours from inventory (bought + entitled role colours)
            var colourLabels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["profile"] = "Profile default",
                ["none"] = "None",
            };
            var colourKeys = new List<string> { "profile", "none" };

            foreach (var nc in CosmeticNameColourCatalog.Buyable)
            {
                if ((cosmetics?.IsOwned(nc.Id) ?? false) && !colourLabels.ContainsKey(nc.Id))
                {
                    colourLabels[nc.Id] = nc.Name;
                    colourKeys.Add(nc.Id);
                }
            }

            foreach (var nc in CosmeticNameColourCatalog.GetEntitledEarned(localUser))
            {
                if (!colourLabels.ContainsKey(nc.Id))
                {
                    colourLabels[nc.Id] = $"{nc.Name} (Role)";
                    colourKeys.Add(nc.Id);
                }
            }

            nameColourDropdown.SetOptions(colourKeys, colourLabels);
            string savedColour = string.IsNullOrWhiteSpace(configNameColour?.Value) ? "profile" : configNameColour.Value;
            nameColourDropdown.Current.Value = colourLabels.ContainsKey(savedColour) ? savedColour : "profile";

            // 3. Cursor trails from inventory (default keeps the selected skin's exact trail)
            var trailLabels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [string.Empty] = "Skin default (keep skin trail)",
            };
            var trailKeys = new List<string> { string.Empty };

            foreach (var trail in CosmeticCatalog.Trails)
            {
                if ((cosmetics?.IsOwned(trail.Id) ?? false) && !trailLabels.ContainsKey(trail.Id))
                {
                    trailLabels[trail.Id] = trail.Name;
                    trailKeys.Add(trail.Id);
                }
            }

            cursorTrailDropdown.SetOptions(trailKeys, trailLabels);
            string savedTrail = configCursorTrail?.Value ?? string.Empty;
            cursorTrailDropdown.Current.Value = trailLabels.ContainsKey(savedTrail) ? savedTrail : string.Empty;
        }

        private async Task<APIScoresCollection> fetchOnlineLeaderboardAsync(BeatmapInfo localBeatmapInfo, Rulesets.RulesetInfo ruleset, CancellationToken cancellationToken)
        {
            if (localBeatmapInfo == null || ruleset == null)
                return null;

            BeatmapInfo lookupBeatmap = localBeatmapInfo.IsManaged ? localBeatmapInfo.Detach() : localBeatmapInfo;

            // Fast path: reuse global/friends scores already loaded in LeaderboardManager (0 ms, zero extra API wait)
            var currentCriteria = leaderboardManager?.CurrentCriteria;
            var cachedScores = leaderboardManager?.Scores.Value;
            if (cachedScores?.TopScores != null &&
                cachedScores.TopScores.Count > 0 &&
                currentCriteria?.Scope != BeatmapLeaderboardScope.Local &&
                (currentCriteria?.Ruleset == null || string.Equals(currentCriteria.Ruleset.ShortName, ruleset.ShortName, StringComparison.OrdinalIgnoreCase)) &&
                ((lookupBeatmap.OnlineID > 0 && currentCriteria?.Beatmap?.OnlineID == lookupBeatmap.OnlineID) ||
                 (!string.IsNullOrEmpty(lookupBeatmap.MD5Hash) && currentCriteria?.Beatmap?.MD5Hash == lookupBeatmap.MD5Hash)))
            {
                var converted = cachedScores.TopScores
                    .Select(s => toSnapshotSoloScoreInfo(s, lookupBeatmap.OnlineID > 0 ? lookupBeatmap.OnlineID : (currentCriteria?.Beatmap?.OnlineID ?? 0)))
                    .ToList();
                return new APIScoresCollection
                {
                    Scores = converted,
                    ScoresCount = cachedScores.TotalScores,
                };
            }

            if (api != null && api.IsLoggedIn && lookupBeatmap.OnlineID <= 0)
            {
                try
                {
                    BeatmapOnlineInfoRecovery.RefreshFromRealm(lookupBeatmap, realm);
                }
                catch
                {
                }
            }

            if (api != null && api.IsLoggedIn && lookupBeatmap.OnlineID <= 0 && !string.IsNullOrEmpty(lookupBeatmap.MD5Hash))
            {
                try
                {
                    var bTcs = new TaskCompletionSource<APIBeatmap>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var bReq = new GetBeatmapRequest(md5Hash: lookupBeatmap.MD5Hash, filename: lookupBeatmap.Path);
                    bReq.Success += b => bTcs.TrySetResult(b);
                    bReq.Failure += _ => bTcs.TrySetResult(null);

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
                    using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
                    {
                        bReq.Cancel();
                        bTcs.TrySetResult(null);
                    });

                    api.Queue(bReq);
                    APIBeatmap recovered = await bTcs.Task.ConfigureAwait(false);
                    if (recovered != null && recovered.OnlineID > 0)
                        lookupBeatmap.OnlineID = recovered.OnlineID;
                }
                catch
                {
                }
            }

            if (api != null && api.IsLoggedIn && lookupBeatmap.OnlineID > 0)
            {
                try
                {
                    var tcs = new TaskCompletionSource<APIScoresCollection>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var req = new GetScoresRequest(lookupBeatmap, ruleset, BeatmapLeaderboardScope.Global);
                    req.Success += res => tcs.TrySetResult(res);
                    req.Failure += _ => tcs.TrySetResult(null);

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
                    using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
                    {
                        req.Cancel();
                        tcs.TrySetResult(null);
                    });

                    api.Queue(req);
                    APIScoresCollection result = await tcs.Task.ConfigureAwait(false);
                    if (result?.Scores != null && result.Scores.Count > 0)
                        return result;
                }
                catch
                {
                }
            }

            return null;
        }

        private static SoloScoreInfo toSnapshotSoloScoreInfo(ScoreInfo s, int fallbackBeatmapOnlineId)
        {
            SoloScoreInfo solo = SoloScoreInfo.ForSubmission(s);
            solo.ID = s.OnlineID > 0 ? (ulong)s.OnlineID : null;
            solo.UserID = s.User?.OnlineID ?? 0;
            solo.BeatmapID = s.BeatmapInfo?.OnlineID > 0 ? s.BeatmapInfo.OnlineID : fallbackBeatmapOnlineId;
            solo.EndedAt = s.Date;
            solo.LegacyScoreId = s.LegacyOnlineID > 0 ? (ulong)s.LegacyOnlineID : null;
            solo.LegacyTotalScore = (int?)s.LegacyTotalScore;
            solo.HasReplay = s.HasOnlineReplay;
            solo.User = s.User as APIUser ?? (s.User != null
                ? new APIUser
                {
                    Id = s.User.OnlineID,
                    Username = s.User.Username ?? string.Empty,
                    CountryCode = s.User.CountryCode,
                }
                : null);
            return solo;
        }

        private async Task<APIUser> resolveReplayApiUserAsync(ScoreInfo scoreInfo, APIScoresCollection leaderboard, CancellationToken cancellationToken)
        {
            int userId = scoreInfo.User?.OnlineID ?? 0;
            string username = scoreInfo.User?.Username;

            if (api?.LocalUser.Value != null &&
                ((userId > 1 && api.LocalUser.Value.Id == userId) ||
                 (!string.IsNullOrWhiteSpace(username) && string.Equals(api.LocalUser.Value.Username, username, StringComparison.OrdinalIgnoreCase))))
                return api.LocalUser.Value;

            if (leaderboard?.Scores != null)
            {
                var match = leaderboard.Scores.Select(s => s.User).FirstOrDefault(u => u != null &&
                    ((userId > 1 && u.Id == userId) ||
                     (!string.IsNullOrWhiteSpace(username) && string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase))));
                if (match != null)
                    return match;
            }

            if (api != null && api.IsLoggedIn && (userId > 1 || !string.IsNullOrWhiteSpace(username)))
            {
                try
                {
                    var tcs = new TaskCompletionSource<APIUser>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var req = userId > 1
                        ? new GetUserRequest(userId, scoreInfo.Ruleset)
                        : new GetUserRequest(username, scoreInfo.Ruleset);
                    req.Success += u => tcs.TrySetResult(u);
                    req.Failure += _ => tcs.TrySetResult(null);

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
                    using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
                    {
                        req.Cancel();
                        tcs.TrySetResult(null);
                    });

                    api.Queue(req);
                    APIUser fetched = await tcs.Task.ConfigureAwait(false);
                    if (fetched != null)
                        return fetched;
                }
                catch
                {
                }
            }

            return null;
        }

        private async Task enrichUsersMetadataAsync(APIScoresCollection leaderboard, APIUser replayUser, CancellationToken cancellationToken)
        {
            if (api == null || !api.IsLoggedIn || leaderboard?.Scores == null)
                return;

            var idsMissingDetails = leaderboard.Scores
                .Concat(leaderboard.UserScore?.Score != null ? new[] { leaderboard.UserScore.Score } : Array.Empty<SoloScoreInfo>())
                .Where(s => s.UserID > 1 && (s.User == null || string.IsNullOrWhiteSpace(s.User.Username) || string.IsNullOrEmpty(s.User.AvatarUrl)))
                .Select(s => s.UserID)
                .Distinct()
                .ToArray();

            if (idsMissingDetails.Length == 0)
                return;

            var hydratedUsers = new Dictionary<int, APIUser>();

            foreach (int[] chunk in idsMissingDetails.Chunk(GetUsersRequest.MAX_IDS_PER_REQUEST))
            {
                try
                {
                    var tcs = new TaskCompletionSource<GetUsersResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var req = new GetUsersRequest(chunk);
                    req.Success += resp => tcs.TrySetResult(resp);
                    req.Failure += _ => tcs.TrySetResult(null);

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
                    using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
                    {
                        req.Cancel();
                        tcs.TrySetResult(null);
                    });

                    api.Queue(req);
                    GetUsersResponse resp = await tcs.Task.ConfigureAwait(false);
                    if (resp?.Users != null)
                    {
                        foreach (var u in resp.Users)
                        {
                            if (u != null && u.Id > 1)
                                hydratedUsers[u.Id] = u;
                        }
                    }
                }
                catch
                {
                }
            }

            if (hydratedUsers.Count == 0)
                return;

            foreach (var s in leaderboard.Scores)
            {
                if (hydratedUsers.TryGetValue(s.UserID, out APIUser full))
                    s.User = full;
            }

            if (leaderboard.UserScore?.Score != null && hydratedUsers.TryGetValue(leaderboard.UserScore.Score.UserID, out APIUser fullUserScore))
                leaderboard.UserScore.Score.User = fullUserScore;
        }

        private void normalizeAvatarUrls(APIScoresCollection leaderboard, APIUser replayUser, APIUser localUser)
        {
            string baseWebUrl = (api?.Endpoints?.WebsiteUrl ?? api?.Endpoints?.APIUrl ?? string.Empty).TrimEnd('/');
            string baseApiUrl = (api?.Endpoints?.APIUrl ?? baseWebUrl).TrimEnd('/');

            void normalize(APIUser u)
            {
                if (u == null || string.IsNullOrWhiteSpace(u.AvatarUrl))
                    return;

                string raw = u.AvatarUrl.Trim();
                if (raw.StartsWith("//", StringComparison.Ordinal))
                    u.AvatarUrl = "https:" + raw;
                else if (raw.StartsWith('/') && !string.IsNullOrEmpty(baseWebUrl))
                    u.AvatarUrl = (raw.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(baseApiUrl) ? baseApiUrl : baseWebUrl) + raw;
            }

            normalize(replayUser);
            normalize(localUser);

            if (leaderboard?.Scores != null)
            {
                foreach (var s in leaderboard.Scores)
                    normalize(s.User);
            }

            if (leaderboard?.UserScore?.Score?.User != null)
                normalize(leaderboard.UserScore.Score.User);
        }

        private async Task<string> predownloadAvatarsAsync(
            APIScoresCollection leaderboard,
            APIUser replayUser,
            APIUser localUser,
            string avatarsDir,
            CancellationToken cancellationToken)
        {
            var uniqueUsers = new List<APIUser>();
            void addUser(APIUser u)
            {
                if (u != null && !string.IsNullOrWhiteSpace(u.AvatarUrl))
                    uniqueUsers.Add(u);
            }

            addUser(replayUser);
            addUser(localUser);
            if (leaderboard?.Scores != null)
            {
                foreach (var s in leaderboard.Scores)
                    addUser(s.User);
            }
            if (leaderboard?.UserScore?.Score?.User != null)
                addUser(leaderboard.UserScore.Score.User);

            string[] uniqueUrls = uniqueUsers
                .Select(u => u.AvatarUrl.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToArray();

            if (uniqueUrls.Length == 0)
                return null;

            Directory.CreateDirectory(avatarsDir);
            var manifest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string apiRoot = (api?.Endpoints?.APIUrl ?? string.Empty).TrimEnd('/');
            string token = api?.AccessToken;

            using var avatarCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            avatarCts.CancelAfter(TimeSpan.FromMilliseconds(3500));
            CancellationToken avatarToken = avatarCts.Token;

            using var throttler = new SemaphoreSlim(12);
            var tasks = uniqueUrls.Select(async (url, idx) =>
            {
                await throttler.WaitAsync(avatarToken).ConfigureAwait(false);
                try
                {
                    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                        return;

                    using var msg = new HttpRequestMessage(HttpMethod.Get, uri);
                    if (!string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(apiRoot) &&
                        Uri.TryCreate(apiRoot, UriKind.Absolute, out Uri apiUri) &&
                        string.Equals(uri.Host, apiUri.Host, StringComparison.OrdinalIgnoreCase))
                    {
                        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    }

                    using HttpResponseMessage resp = await avatar_http_client.SendAsync(msg, avatarToken).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                        return;

                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync(avatarToken).ConfigureAwait(false);
                    if (bytes.Length == 0)
                        return;

                    string filePath = Path.Combine(avatarsDir, $"avatar_{idx}.img");
                    await File.WriteAllBytesAsync(filePath, bytes, avatarToken).ConfigureAwait(false);

                    lock (manifest)
                        manifest[url] = filePath;
                }
                catch
                {
                }
                finally
                {
                    throttler.Release();
                }
            });

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
            }

            if (manifest.Count == 0)
                return null;

            string manifestPath = Path.Combine(avatarsDir, "manifest.json");
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest), cancellationToken).ConfigureAwait(false);
            return manifestPath;
        }

        private string getRendersDirectory()
        {
            Storage rendersStorage = storage.GetStorageForDirectory("renders");
            return rendersStorage.GetFullPath(string.Empty);
        }

        private void checkRendererStatusHint()
        {
            statusHintText.FadeOut(120);

            string ffmpeg = RenderJobOptions.ResolveFfmpegExecutable(storage.GetFullPath(string.Empty));
            if (!string.IsNullOrEmpty(ffmpeg))
            {
                bool formatAllowed = resolutionDropdown == null || fpsDropdown == null
                    || LocalReplayRenderShareHelper.IsShareAllowedFormat(resolutionDropdown.Current.Value, fpsDropdown.Current.Value);

                if (!formatAllowed)
                {
                    statusHintText.Text = "Built-in MP4 renderer ready — Discord posting only allows 720p or 1080p at 30/60 FPS";
                    statusHintText.Colour = BriefingTheme.AccentAmber;
                }
                else
                {
                    statusHintText.Text = "Built-in MP4 renderer ready";
                    statusHintText.Colour = Color4Extensions.FromHex("#7EE787");
                }
            }
            else
            {
                string ffmpegName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
                statusHintText.Text = $"FFmpeg not found — place {ffmpegName} in Torii folder or install on PATH";
                statusHintText.Colour = BriefingTheme.AccentAmber;
            }

            statusHintText.FadeIn(120);
        }

        private void loadRecentLocalRenders()
        {
            recentSection.Alpha = 0;
            recentFlow.Clear();

            try
            {
                string rendersDir = getRendersDirectory();
                if (!Directory.Exists(rendersDir))
                    return;

                var mp4Files = new DirectoryInfo(rendersDir)
                    .GetFiles("*.mp4", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(4)
                    .ToArray();

                foreach (var file in mp4Files)
                {
                    string path = file.FullName;
                    string label = Path.GetFileNameWithoutExtension(file.Name);
                    recentFlow.Add(new RecentRenderRow(label, () => host?.PresentFileExternally(path)));
                }

                recentSection.Alpha = mp4Files.Length > 0 ? 1 : 0;
            }
            catch
            {
            }
        }

        private void submit()
        {
            if (submitting || currentScore == null)
                return;

            submitting = true;
            generateButton.Enabled.Value = false;

            ScoreInfo targetScore = currentScore;
            string resolution = resolutionDropdown.Current.Value;
            int fps = fpsDropdown.Current.Value;
            bool motionBlur = motionBlurCheckBox.Current.Value;
            bool showHud = showHudCheckBox.Current.Value;
            bool shareToDiscord = shareCheckBox.Current.Value;
            bool showCosmetics = showCosmeticsCheckBox.Current.Value;
            string selectedAura = auraDropdown.Current.Value ?? "profile";
            string selectedNameColour = nameColourDropdown.Current.Value ?? "profile";
            string selectedCursorTrail = cursorTrailDropdown.Current.Value ?? string.Empty;
            LocalSkinSelector.SkinEntry selectedSkin = skinSelector.ResolveSelectedEntry();

            Hide();

            var notification = new ProgressNotification
            {
                Text = $"Preparing MP4 render: {scoreTitle}",
                CompletionText = $"MP4 ready! Click to open: {scoreTitle}",
                State = ProgressNotificationState.Queued,
            };
            notifications?.Post(notification);

            _ = Task.Run(async () =>
            {
                await runLocalRenderPipelineAsync(
                    targetScore,
                    resolution,
                    fps,
                    motionBlur,
                    showHud,
                    shareToDiscord,
                    showCosmetics,
                    selectedAura,
                    selectedNameColour,
                    selectedCursorTrail,
                    selectedSkin,
                    notification).ConfigureAwait(false);
                Schedule(() =>
                {
                    if (!IsDisposed)
                    {
                        submitting = false;
                        generateButton.Enabled.Value = true;
                    }
                });
            });
        }

        private async Task runLocalRenderPipelineAsync(
            ScoreInfo scoreInfo,
            string resolution,
            int fps,
            bool motionBlur,
            bool showHud,
            bool shareToDiscord,
            bool showCosmetics,
            string selectedAura,
            string selectedNameColour,
            string selectedCursorTrail,
            LocalSkinSelector.SkinEntry selectedSkin,
            ProgressNotification notification)
        {
            string rendersDir = getRendersDirectory();
            string jobTempDir = Path.Combine(Path.GetTempPath(), "ToriiReplayRenderTmp", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rendersDir);
            Directory.CreateDirectory(jobTempDir);

            string safeBase = scoreInfo.GetDisplayString().GetValidFilename();
            if (safeBase.Length > 110)
                safeBase = safeBase[..110];
            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            string finalVideoPath = Path.Combine(rendersDir, $"{safeBase} ({stamp}).mp4");
            string tempReplayPath = Path.Combine(jobTempDir, "replay.osr");
            string tempBeatmapDir = Path.Combine(jobTempDir, "beatmap");
            string tempSkinDir = Path.Combine(jobTempDir, "skin");
            string tempLeaderboardPath = Path.Combine(jobTempDir, "leaderboard.json");
            string tempAvatarsDir = Path.Combine(jobTempDir, "avatars");
            string jobJsonPath = Path.Combine(jobTempDir, "job.json");

            long? activeShareRenderId = null;

            try
            {
                string ffmpegPath = RenderJobOptions.ResolveFfmpegExecutable(storage.GetFullPath(string.Empty));
                if (string.IsNullOrEmpty(ffmpegPath))
                {
                    string ffmpegName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
                    throw new InvalidOperationException($"FFmpeg was not found. Install FFmpeg or place {ffmpegName} in Torii's folder.");
                }

                BeatmapInfo localBeatmapInfo = resolveLocalBeatmapInfo(scoreInfo);
                Live<BeatmapSetInfo> liveBeatmapSet = resolveLocalBeatmapSet(scoreInfo, localBeatmapInfo)
                    ?? throw new InvalidOperationException("Beatmap data for this score is not imported locally in Torii.");

                // 1. Resolve replay bytes, stage beatmapset/skin on disk, and hydrate leaderboard/PFPs in parallel
                scheduleOnGame(() =>
                {
                    notification.Text = $"Staging beatmap & leaderboard for {scoreTitle}...";
                    notification.State = ProgressNotificationState.Active;
                });

                Task<byte[]> replayTask = resolveReplayBytesAsync(scoreInfo, localBeatmapInfo, notification.CancellationToken);
                Task stageBeatmapTask = Task.Run(() => stageBeatmapDirectory(liveBeatmapSet, tempBeatmapDir, showVideo: false, notification.CancellationToken), notification.CancellationToken);
                Task<string> resolveSkinTask = Task.Run(() => resolveSkinArg(selectedSkin, tempSkinDir, notification.CancellationToken), notification.CancellationToken);

                Task<(APIScoresCollection leaderboard, APIUser replayUser, APIUser localUser, string avatarsManifest)> onlineTask = Task.Run(async () =>
                {
                    APIScoresCollection lb = await fetchOnlineLeaderboardAsync(localBeatmapInfo, scoreInfo.Ruleset, notification.CancellationToken).ConfigureAwait(false);
                    APIUser ru = await resolveReplayApiUserAsync(scoreInfo, lb, notification.CancellationToken).ConfigureAwait(false);
                    APIUser lu = api?.LocalUser.Value;

                    await enrichUsersMetadataAsync(lb, ru, notification.CancellationToken).ConfigureAwait(false);
                    normalizeAvatarUrls(lb, ru, lu);

                    string manifest = await predownloadAvatarsAsync(lb, ru, lu, tempAvatarsDir, notification.CancellationToken).ConfigureAwait(false);
                    return (lb, ru, lu, manifest);
                }, notification.CancellationToken);

                await Task.WhenAll(replayTask, stageBeatmapTask, resolveSkinTask, onlineTask).ConfigureAwait(false);

                await File.WriteAllBytesAsync(tempReplayPath, await replayTask.ConfigureAwait(false), notification.CancellationToken).ConfigureAwait(false);
                string skinArg = await resolveSkinTask.ConfigureAwait(false);
                (APIScoresCollection onlineLeaderboard, APIUser replayApiUser, APIUser localApiUser, string avatarsManifestPath) = await onlineTask.ConfigureAwait(false);

                string leaderboardPathArg = null;
                if (onlineLeaderboard?.Scores != null && onlineLeaderboard.Scores.Count > 0)
                {
                    await File.WriteAllTextAsync(tempLeaderboardPath, SerializeLeaderboardSnapshot(onlineLeaderboard), notification.CancellationToken).ConfigureAwait(false);
                    leaderboardPathArg = tempLeaderboardPath;
                }

                scheduleOnGame(() =>
                {
                    notification.Text = $"Starting GPU render engine: {scoreTitle}...";
                });

                string resolvedEquippedNameColour = !showCosmetics ? string.Empty
                    : selectedNameColour == "profile" ? config.Get<string>(OsuSetting.EquippedNameColour)
                    : selectedNameColour == "none" ? "none"
                    : selectedNameColour;

                string resolvedEquippedAura = !showCosmetics ? "none" : selectedAura;

                string resolvedCursorTrail = !showCosmetics ? string.Empty
                    : string.IsNullOrEmpty(selectedCursorTrail) ? string.Empty
                    : selectedCursorTrail;

                // 5. Write job options JSON and launch Torii's built-in offscreen render worker
                var jobOptions = new RenderJobOptions
                {
                    ReplayPath = tempReplayPath,
                    BeatmapPath = tempBeatmapDir,
                    OutputPath = finalVideoPath,
                    SavedReplayPath = null,
                    Skin = skinArg,
                    Width = parseResolutionWidth(resolution),
                    Height = parseResolutionHeight(resolution),
                    Fps = fps,
                    MotionBlur = motionBlur,
                    ShowHud = showHud,
                    ShowStoryboard = false,
                    ShowVideo = false,
                    DisableVisualEffects = true,
                    BackgroundDim = 0.8,
                    FfmpegPath = ffmpegPath,
                    DataDir = Path.Combine(jobTempDir, "data"),
                    ApiUrl = api?.Endpoints?.APIUrl,
                    WebsiteUrl = api?.Endpoints?.WebsiteUrl,
                    LeaderboardPath = leaderboardPathArg,
                    AvatarsManifestPath = avatarsManifestPath,
                    ReplayUserJson = replayApiUser != null ? Newtonsoft.Json.JsonConvert.SerializeObject(replayApiUser) : null,
                    LocalUserJson = localApiUser != null ? Newtonsoft.Json.JsonConvert.SerializeObject(localApiUser) : null,
                    ToriiAuraEnabled = showCosmetics,
                    ToriiCosmeticsHidden = !showCosmetics,
                    ToriiCosmeticsReducedMotion = config.Get<bool>(OsuSetting.CosmeticsReducedMotion),
                    ToriiEquippedAura = resolvedEquippedAura,
                    ToriiEquippedNameColour = resolvedEquippedNameColour,
                    ToriiEquippedCursorTrail = resolvedCursorTrail,
                    ToriiOwnedCursorTrails = showCosmetics ? config.Get<string>(OsuSetting.OwnedCursorTrails) : string.Empty,
                    ToriiCursorTrailCustomisations = showCosmetics ? config.Get<string>(OsuSetting.CursorTrailCustomisations) : string.Empty,
                    ToriiCursorTrailAdjustUnlocked = showCosmetics && config.Get<bool>(OsuSetting.CursorTrailAdjustUnlocked),
                };

                await File.WriteAllTextAsync(jobJsonPath, JsonSerializer.Serialize(jobOptions), notification.CancellationToken).ConfigureAwait(false);

                bool shareFormatAllowed = LocalReplayRenderShareHelper.IsShareAllowedFormat(jobOptions.Width, jobOptions.Height, fps);
                bool canShareOnline = scoreInfo.OnlineID > 0 && api != null && api.IsLoggedIn;
                if (shareToDiscord && shareFormatAllowed && canShareOnline)
                {
                    long shareScoreId = scoreInfo.OnlineID;
                    string shareResolution = $"{jobOptions.Height}p{fps}";
                    string shareSkinName = selectedSkin?.Name ?? selectedSkin?.Key ?? "default";
                    activeShareRenderId = await startLocalDiscordShareAsync(
                        shareScoreId,
                        shareResolution,
                        shareSkinName,
                        motionBlur,
                        fps,
                        notification.CancellationToken).ConfigureAwait(false);
                }

                ProcessStartInfo psi = createBuiltInWorkerStartInfo(jobJsonPath);
                using Process proc = Process.Start(psi)
                    ?? throw new InvalidOperationException("Failed to launch Torii's built-in render worker.");

                using CancellationTokenRegistration cancelReg = notification.CancellationToken.Register(() =>
                {
                    try
                    {
                        if (!proc.HasExited)
                            proc.Kill(true);
                    }
                    catch
                    {
                    }
                });

                var stderrHead = new List<string>();
                var stderrTail = new List<string>();
                string errorSummary = null;
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null)
                    {
                        lock (stderrTail)
                        {
                            if (e.Data.StartsWith("[ERROR_SUMMARY] ", StringComparison.Ordinal))
                                errorSummary = e.Data["[ERROR_SUMMARY] ".Length..];

                            if (stderrHead.Count < 40)
                                stderrHead.Add(e.Data);
                            else
                            {
                                stderrTail.Add(e.Data);
                                if (stderrTail.Count > 25) stderrTail.RemoveAt(0);
                            }
                        }
                    }
                };
                proc.BeginErrorReadLine();

                Task inFlightProgressTask = Task.CompletedTask;
                int lastReportedPct = -10;
                bool muxProgressSent = false;
                DateTime lastProgressSentUtc = DateTime.MinValue;

                while (await proc.StandardOutput.ReadLineAsync(notification.CancellationToken).ConfigureAwait(false) is string line)
                {
                    if (line.StartsWith("[PROGRESS] ", StringComparison.Ordinal))
                    {
                        string payload = line["[PROGRESS] ".Length..];
                        int sep = payload.IndexOf('|');
                        if (sep > 0)
                        {
                            double pctVal = 0;
                            double.TryParse(payload[..sep], NumberStyles.Float, CultureInfo.InvariantCulture, out pctVal);
                            string msg = payload[(sep + 1)..];
                            double scale = activeShareRenderId.HasValue ? 0.85 : 1.0;

                            scheduleOnGame(() =>
                            {
                                notification.Text = $"{msg}: {scoreTitle}";
                                notification.Progress = (float)Math.Clamp((pctVal / 100.0) * scale, 0.0, 1.0);
                            });

                            if (activeShareRenderId.HasValue && inFlightProgressTask.IsCompleted)
                            {
                                bool isMuxStep = pctVal >= 97.0 && !muxProgressSent;
                                int clampedPct = Math.Clamp((int)Math.Round(pctVal), 0, isMuxStep ? 97 : 95);
                                DateTime nowUtc = DateTime.UtcNow;
                                if (isMuxStep || clampedPct - lastReportedPct >= 10 || (nowUtc - lastProgressSentUtc).TotalSeconds >= 3.0)
                                {
                                    if (isMuxStep)
                                        muxProgressSent = true;
                                    lastReportedPct = clampedPct;
                                    lastProgressSentUtc = nowUtc;
                                    inFlightProgressTask = sendLocalShareProgressAsync(
                                        activeShareRenderId.Value,
                                        clampedPct,
                                        @"rendering",
                                        msg,
                                        notification.CancellationToken);
                                }
                            }
                        }
                    }
                }

                try { await inFlightProgressTask.ConfigureAwait(false); } catch { }

                await proc.WaitForExitAsync(notification.CancellationToken).ConfigureAwait(false);

                if (proc.ExitCode != 0 || !File.Exists(finalVideoPath))
                {
                    string err;
                    string fullErr;
                    lock (stderrTail)
                    {
                        var combined = new List<string>(stderrHead);
                        if (stderrTail.Count > 0)
                        {
                            combined.Add("... (middle lines omitted) ...");
                            combined.AddRange(stderrTail);
                        }
                        fullErr = string.Join("\n", combined);
                        err = !string.IsNullOrWhiteSpace(errorSummary) ? errorSummary : fullErr;
                    }

                    if (!string.IsNullOrWhiteSpace(fullErr))
                        Logger.Log($"[Torii] Built-in render worker stderr (exit {proc.ExitCode}):\n{fullErr}", LoggingTarget.Runtime, LogLevel.Error);

                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                        ? $"Built-in render worker exited with code {proc.ExitCode}."
                        : err);
                }

                string finalCatboxUrl = null;
                if (shareToDiscord && activeShareRenderId.HasValue)
                {
                    try
                    {
                        long fileSizeBytes = new FileInfo(finalVideoPath).Length;
                        if (fileSizeBytes > LocalReplayRenderShareHelper.MAX_SHARE_VIDEO_BYTES)
                            throw new InvalidOperationException($"Rendered MP4 ({fileSizeBytes / 1048576.0:F1} MB) exceeds the 200 MB Discord/Catbox limit.");

                        scheduleOnGame(() =>
                        {
                            notification.Text = $"Uploading MP4 to Catbox ({fileSizeBytes / 1048576.0:F1} MB): {scoreTitle}...";
                            notification.Progress = 0.88f;
                        });

                        await sendLocalShareProgressAsync(
                            activeShareRenderId.Value,
                            90,
                            @"uploading",
                            $"Uploading {fileSizeBytes / 1048576.0:F1} MB MP4 to Catbox...",
                            notification.CancellationToken).ConfigureAwait(false);

                        string uploadedUrl = await uploadMp4ToCatboxAsync(
                            finalVideoPath,
                            notification.CancellationToken,
                            async (retry, maxRetries, _) =>
                            {
                                scheduleOnGame(() =>
                                {
                                    notification.Text = $"Catbox upload error, retrying ({retry}/{maxRetries}): {scoreTitle}...";
                                });

                                await sendLocalShareProgressAsync(
                                    activeShareRenderId.Value,
                                    90,
                                    @"uploading",
                                    $"Catbox upload error — retrying ({retry}/{maxRetries})...",
                                    notification.CancellationToken).ConfigureAwait(false);
                            }).ConfigureAwait(false);

                        scheduleOnGame(() =>
                        {
                            notification.Text = $"Sharing replay in Discord: {scoreTitle}...";
                            notification.Progress = 0.96f;
                        });

                        string sha256 = await computeFileSha256HexAsync(finalVideoPath, notification.CancellationToken).ConfigureAwait(false);
                        await completeLocalDiscordShareAsync(
                            activeShareRenderId.Value,
                            uploadedUrl,
                            fileSizeBytes,
                            sha256,
                            notification.CancellationToken).ConfigureAwait(false);

                        finalCatboxUrl = uploadedUrl;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception shareEx)
                    {
                        Logger.Error(shareEx, "[Torii] Catbox/Discord share failed after local render completed");
                        await failLocalDiscordShareAsync(activeShareRenderId, shareEx.Message).ConfigureAwait(false);
                        scheduleOnGame(() => notifications?.Post(new SimpleErrorNotification
                        {
                            Text = $"MP4 saved locally, but Discord share failed: {shareEx.Message}",
                        }));
                    }
                }

                scheduleOnGame(() =>
                {
                    notification.Progress = 1f;
                    notification.CompletionText = !string.IsNullOrEmpty(finalCatboxUrl)
                        ? $"MP4 ready & shared in Discord! Click to open: {Path.GetFileName(finalVideoPath)}"
                        : $"MP4 ready! Click to open: {Path.GetFileName(finalVideoPath)}";
                    notification.CompletionClickAction = () =>
                    {
                        host?.PresentFileExternally(finalVideoPath);
                        return true;
                    };
                    notification.State = ProgressNotificationState.Completed;
                    loadRecentLocalRenders();
                });
            }
            catch (OperationCanceledException)
            {
                await failLocalDiscordShareAsync(activeShareRenderId, "Render cancelled by user.").ConfigureAwait(false);
                scheduleOnGame(() => notification.State = ProgressNotificationState.Cancelled);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[Torii] Built-in replay render failed");
                await failLocalDiscordShareAsync(activeShareRenderId, ex.Message).ConfigureAwait(false);
                scheduleOnGame(() =>
                {
                    notification.State = ProgressNotificationState.Cancelled;
                    notifications?.Post(new SimpleErrorNotification
                    {
                        Text = $"Replay render failed: {ex.Message}",
                    });
                });
            }
            finally
            {
                scheduleOnGame(() =>
                {
                    submitting = false;
                    if (generateButton != null)
                        generateButton.Enabled.Value = true;
                });

                try { if (Directory.Exists(jobTempDir)) Directory.Delete(jobTempDir, true); } catch { }
            }
        }

        private BeatmapInfo resolveLocalBeatmapInfo(ScoreInfo scoreInfo)
        {
            var src = scoreInfo.BeatmapInfo;
            if (src == null)
                return null;

            if (!string.IsNullOrEmpty(src.MD5Hash))
            {
                var byHash = beatmapManager.QueryBeatmap(b => b.MD5Hash == src.MD5Hash);
                if (byHash != null)
                    return byHash;
            }

            if (src.OnlineID > 0)
            {
                var byOnline = beatmapManager.QueryBeatmap(b => b.OnlineID == src.OnlineID);
                if (byOnline != null)
                    return byOnline;
            }

            return src;
        }

        private Live<BeatmapSetInfo> resolveLocalBeatmapSet(ScoreInfo scoreInfo, BeatmapInfo localBeatmapInfo)
        {
            var srcSet = scoreInfo.BeatmapInfo?.BeatmapSet;

            if (srcSet != null && srcSet.ID != Guid.Empty)
            {
                var byId = beatmapManager.QueryBeatmapSet(s => s.ID == srcSet.ID);
                if (byId != null)
                    return byId;
            }

            if (localBeatmapInfo?.BeatmapSet != null && localBeatmapInfo.BeatmapSet.ID != Guid.Empty)
            {
                var byResolvedId = beatmapManager.QueryBeatmapSet(s => s.ID == localBeatmapInfo.BeatmapSet.ID);
                if (byResolvedId != null)
                    return byResolvedId;
            }

            if (srcSet != null && srcSet.OnlineID > 0)
            {
                var byOnline = beatmapManager.QueryBeatmapSet(s => s.OnlineID == srcSet.OnlineID);
                if (byOnline != null)
                    return byOnline;
            }

            if (srcSet != null && srcSet.Files.Any())
                return srcSet.ToLive(realm);

            return null;
        }

        private async Task<byte[]> resolveReplayBytesAsync(ScoreInfo scoreInfo, BeatmapInfo localBeatmapInfo, CancellationToken cancellationToken)
        {
            // Case 1: Score already has a local .osr file in Torii storage
            Live<ScoreInfo> dbScore = null;
            if (!string.IsNullOrEmpty(scoreInfo.Hash))
                dbScore = scoreManager.Query(s => s.Hash == scoreInfo.Hash)?.ToLive(realm);
            if (dbScore == null && scoreInfo.OnlineID > 0)
                dbScore = scoreManager.Query(s => s.OnlineID == scoreInfo.OnlineID)?.ToLive(realm);
            if (dbScore == null && scoreInfo.LegacyOnlineID > 0)
                dbScore = scoreManager.Query(s => s.LegacyOnlineID == scoreInfo.LegacyOnlineID)?.ToLive(realm);

            if (dbScore != null)
            {
                using var ms = new MemoryStream();
                var exporter = new LegacyScoreExporter(storage);
                dbScore.PerformRead(s =>
                {
                    if (s.Files.Any())
                        exporter.ExportToStream(s, ms, null);
                });
                if (ms.Length > 0)
                    return ms.ToArray();
            }

            // Case 2: Score object already loaded locally with replay frames
            Score localScore = scoreManager.GetScore(scoreInfo);
            if (localScore?.Replay != null && localScore.Replay.Frames.Count > 0)
            {
                IBeatmap beatmap = null;
                BeatmapInfo encodeBeatmapInfo = localBeatmapInfo ?? scoreInfo.BeatmapInfo;
                if (encodeBeatmapInfo != null)
                {
                    var working = beatmapManager.GetWorkingBeatmap(encodeBeatmapInfo);
                    beatmap = working.GetPlayableBeatmap(scoreInfo.Ruleset, scoreInfo.Mods);
                }

                using var ms = new MemoryStream();
                new LegacyScoreEncoder(localScore, beatmap).Encode(ms);
                return ms.ToArray();
            }

            // Case 3: Online score -> download .osr from Torii server
            if (scoreInfo.OnlineID > 0 && api != null)
            {
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var req = new DownloadReplayRequest(scoreInfo);
                req.Success += filename => tcs.TrySetResult(filename);
                req.Failure += err => tcs.TrySetException(err);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
                {
                    req.Cancel();
                    tcs.TrySetCanceled(timeoutCts.Token);
                });

                api.Queue(req);
                string downloadedPath = await tcs.Task.ConfigureAwait(false);
                try
                {
                    return await File.ReadAllBytesAsync(downloadedPath, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    try { if (File.Exists(downloadedPath)) File.Delete(downloadedPath); } catch { }
                }
            }

            throw new InvalidOperationException("No local or online replay data is available for this score.");
        }

        private static readonly HashSet<string> video_extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".avi", ".mkv", ".webm", ".flv", ".wmv", ".mov", ".m4v", ".mpeg", ".mpg"
        };

        private void stageBeatmapDirectory(Live<BeatmapSetInfo> liveBeatmapSet, string destDir, bool showVideo, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(destDir);
            Storage filesStorage = storage.GetStorageForDirectory("files");

            liveBeatmapSet.PerformRead(set =>
            {
                foreach (var file in set.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!showVideo && video_extensions.Contains(Path.GetExtension(file.Filename)))
                        continue;

                    string relativeName = file.Filename.Replace('/', Path.DirectorySeparatorChar);
                    string targetPath = Path.Combine(destDir, relativeName);
                    string targetFolder = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(targetFolder))
                        Directory.CreateDirectory(targetFolder);

                    using Stream src = filesStorage.GetStream(file.File.GetStoragePath());
                    if (src == null)
                        continue;

                    using FileStream dst = File.Create(targetPath);
                    src.CopyTo(dst);
                }
            });
        }

        private string resolveSkinArg(LocalSkinSelector.SkinEntry selectedSkin, string tempSkinDir, CancellationToken cancellationToken)
        {
            Live<SkinInfo> targetLive = null;

            if (selectedSkin == null || selectedSkin.Key == "current")
                targetLive = skinManager.CurrentSkinInfo.Value;
            else if (selectedSkin.SkinInfo != null)
                targetLive = selectedSkin.SkinInfo;

            if (targetLive == null)
                return selectedSkin?.Key ?? "default";

            Guid id = targetLive.PerformRead(s => s.ID);
            if (id == SkinInfo.RANDOM_SKIN) return "default";
            if (id == SkinInfo.ARGON_SKIN) return "default";
            if (id == SkinInfo.ARGON_PRO_SKIN) return "argon-pro";
            if (id == SkinInfo.TRIANGLES_SKIN) return "triangles";
            if (id == SkinInfo.CLASSIC_SKIN) return "classic";

            // Copy custom user skin files directly into a staging directory (preserving skininfo.json for layout/base skin)
            bool copied = false;
            string instInfo = string.Empty;
            string skinName = string.Empty;
            string skinCreator = string.Empty;
            Storage filesStorage = storage.GetStorageForDirectory("files");

            targetLive.PerformRead(s =>
            {
                instInfo = s.InstantiationInfo;
                skinName = s.Name;
                skinCreator = s.Creator;

                if (!s.Files.Any())
                    return;

                Directory.CreateDirectory(tempSkinDir);

                foreach (var file in s.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string relativeName = file.Filename.Replace('/', Path.DirectorySeparatorChar);
                    string targetPath = Path.Combine(tempSkinDir, relativeName);
                    string targetFolder = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(targetFolder))
                        Directory.CreateDirectory(targetFolder);

                    using Stream src = filesStorage.GetStream(file.File.GetStoragePath());
                    if (src == null)
                        continue;

                    using FileStream dst = File.Create(targetPath);
                    src.CopyTo(dst);
                    copied = true;
                }
            });

            if (copied)
            {
                string skinInfoPath = Path.Combine(tempSkinDir, "skininfo.json");
                if (!File.Exists(skinInfoPath) && !string.IsNullOrEmpty(instInfo))
                {
                    File.WriteAllText(skinInfoPath, JsonSerializer.Serialize(new
                    {
                        Name = skinName,
                        Creator = skinCreator,
                        InstantiationInfo = instInfo,
                    }));
                }

                return tempSkinDir;
            }

            if (!string.IsNullOrEmpty(instInfo))
            {
                if (instInfo.Contains("ArgonPro", StringComparison.OrdinalIgnoreCase)) return "argon-pro";
                if (instInfo.Contains("Triangles", StringComparison.OrdinalIgnoreCase)) return "triangles";
                if (instInfo.Contains("Legacy", StringComparison.OrdinalIgnoreCase)) return "classic";
            }

            return "default";
        }

        private static int parseResolutionWidth(string resolution)
        {
            string[] parts = (resolution ?? string.Empty).Split('x', 'X');
            return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w >= 128 ? w : 1280;
        }

        private static int parseResolutionHeight(string resolution)
        {
            string[] parts = (resolution ?? string.Empty).Split('x', 'X');
            return parts.Length == 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) && h >= 128 ? h : 720;
        }

        private static ProcessStartInfo createBuiltInWorkerStartInfo(string jobJsonPath)
        {
            string processPath = Environment.ProcessPath;
            string baseDir = AppContext.BaseDirectory;

            if (!string.IsNullOrEmpty(processPath) && File.Exists(processPath))
            {
                string procName = Path.GetFileNameWithoutExtension(processPath);
                if (procName.StartsWith("torii", StringComparison.OrdinalIgnoreCase))
                {
                    return new ProcessStartInfo
                    {
                        FileName = processPath,
                        Arguments = $"--render-job \"{jobJsonPath}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    };
                }

                if (procName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    string toriiDll = Path.Combine(baseDir, "torii.dll");
                    if (File.Exists(toriiDll))
                    {
                        return new ProcessStartInfo
                        {
                            FileName = processPath,
                            Arguments = $"\"{toriiDll}\" --render-job \"{jobJsonPath}\"",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true,
                        };
                    }
                }
            }

            string exeName = OperatingSystem.IsWindows() ? "torii.exe" : "torii";
            string bundledExe = Path.Combine(baseDir, exeName);
            if (File.Exists(bundledExe))
            {
                return new ProcessStartInfo
                {
                    FileName = bundledExe,
                    Arguments = $"--render-job \"{jobJsonPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
            }

            string bundledDll = Path.Combine(baseDir, "torii.dll");
            if (File.Exists(bundledDll))
            {
                return new ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"\"{bundledDll}\" --render-job \"{jobJsonPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
            }

            throw new InvalidOperationException("Torii executable was not found to run the built-in render worker.");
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
            visualContent.ClearTransforms();
            panel.ClearTransforms();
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
            public string LabelText { private get; init; } = "Save replay & render video";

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

        private partial class InventoryOptionDropdown : FormDropdown<string>
        {
            private readonly Dictionary<string, string> labels = new Dictionary<string, string>(StringComparer.Ordinal);

            public void SetOptions(IEnumerable<string> keys, IDictionary<string, string> optionLabels)
            {
                labels.Clear();
                foreach (var kvp in optionLabels)
                    labels[kvp.Key] = kvp.Value;

                Items = keys.ToArray();
            }

            protected override LocalisableString GenerateItemText(string item) =>
                item != null && labels.TryGetValue(item, out string label) ? label : (item ?? string.Empty);
        }

        private async Task<long?> startLocalDiscordShareAsync(
            long scoreId,
            string resolution,
            string skin,
            bool motionBlur,
            int fps,
            CancellationToken cancellationToken)
        {
            if (api == null || !api.IsLoggedIn || scoreId <= 0)
                return null;

            try
            {
                var req = new StartLocalReplayRenderRequest(scoreId, new LocalReplayRenderStartPayload
                {
                    Resolution = resolution,
                    Skin = skin,
                    MotionBlur = motionBlur,
                    Fps = fps,
                });

                await api.PerformAsync(req).WaitAsync(cancellationToken).ConfigureAwait(false);
                long? id = req.Response?.RenderId > 0 ? req.Response.RenderId : null;
                if (id == null)
                    Logger.Log("[Torii] Local replay share session did not return a render_id; continuing with local render only.");
                return id;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Log($"[Torii] Could not start Discord replay share session (continuing locally): {ex.Message}");
                return null;
            }
        }

        private async Task sendLocalShareProgressAsync(
            long renderId,
            int progress,
            string status,
            string message,
            CancellationToken cancellationToken)
        {
            if (api == null || !api.IsLoggedIn || renderId <= 0)
                return;

            try
            {
                var req = new UpdateLocalReplayRenderProgressRequest(renderId, new LocalReplayRenderProgressPayload
                {
                    Progress = Math.Clamp(progress, 0, 100),
                    Status = status,
                    Message = string.IsNullOrWhiteSpace(message) ? null : (message.Length > 180 ? message[..180] : message),
                });

                await api.PerformAsync(req).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task completeLocalDiscordShareAsync(
            long renderId,
            string catboxUrl,
            long fileSizeBytes,
            string sha256Hex,
            CancellationToken cancellationToken)
        {
            if (api == null || !api.IsLoggedIn || renderId <= 0)
                throw new InvalidOperationException("Not signed in to Torii API.");

            var req = new CompleteLocalReplayRenderRequest(renderId, new LocalReplayRenderCompletePayload
            {
                VideoUrl = catboxUrl,
                FileSizeBytes = fileSizeBytes,
                Sha256 = sha256Hex,
            });

            await api.PerformAsync(req).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task failLocalDiscordShareAsync(long? renderId, string errorMessage)
        {
            if (!renderId.HasValue || renderId.Value <= 0 || api == null || !api.IsLoggedIn)
                return;

            try
            {
                string trimmed = string.IsNullOrWhiteSpace(errorMessage)
                    ? "Local render failed."
                    : (errorMessage.Length > 300 ? errorMessage[..300] : errorMessage);

                var req = new FailLocalReplayRenderRequest(renderId.Value, new LocalReplayRenderFailPayload
                {
                    ErrorMessage = trimmed,
                });

                await api.PerformAsync(req).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private const int max_catbox_upload_retries = 3;

        private static async Task<string> uploadMp4ToCatboxAsync(
            string filePath,
            CancellationToken cancellationToken,
            Func<int, int, Exception, Task> onRetry = null)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var form = new MultipartFormDataContent();
                    form.Add(new StringContent(@"fileupload"), @"reqtype");

                    using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
                    using var streamContent = new StreamContent(fileStream);
                    streamContent.Headers.ContentType = new MediaTypeHeaderValue(@"video/mp4");
                    // Intentionally use a generic filename so Catbox receives zero local username/path metadata.
                    form.Add(streamContent, @"fileToUpload", @"replay.mp4");

                    using HttpResponseMessage response = await catbox_upload_http_client
                        .PostAsync(LocalReplayRenderShareHelper.CATBOX_UPLOAD_ENDPOINT, form, cancellationToken)
                        .ConfigureAwait(false);

                    string body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException($"Catbox returned HTTP {(int)response.StatusCode}: {body}");

                    if (!LocalReplayRenderShareHelper.TryNormalizeCatboxMp4Url(body, out string normalizedUrl) || string.IsNullOrEmpty(normalizedUrl))
                        throw new InvalidOperationException($"Unexpected Catbox upload response: '{body}'");

                    return normalizedUrl;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < max_catbox_upload_retries)
                {
                    int retryNumber = attempt + 1;
                    Logger.Log($"[Torii] Catbox upload failed (retry {retryNumber}/{max_catbox_upload_retries} pending): {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);

                    if (onRetry != null)
                    {
                        try
                        {
                            await onRetry(retryNumber, max_catbox_upload_retries, ex).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                        }
                    }

                    await Task.Delay(TimeSpan.FromSeconds(2 * retryNumber), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Catbox upload failed after {max_catbox_upload_retries} retries: {ex.Message}", ex);
                }
            }
        }

        private static async Task<string> computeFileSha256HexAsync(string filePath, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
            byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static readonly Newtonsoft.Json.JsonSerializerSettings leaderboard_snapshot_json_settings = new Newtonsoft.Json.JsonSerializerSettings
        {
            ContractResolver = new LeaderboardSnapshotContractResolver(),
        };

        /// <summary>
        /// Serializes an <see cref="APIScoresCollection"/> for the offscreen render worker while
        /// bypassing <see cref="SoloScoreInfo"/>'s submission <c>ShouldSerialize*</c> filters that
        /// otherwise strip <see cref="SoloScoreInfo.User"/>, IDs, and PP.
        /// </summary>
        public static string SerializeLeaderboardSnapshot(APIScoresCollection leaderboard) =>
            Newtonsoft.Json.JsonConvert.SerializeObject(leaderboard, leaderboard_snapshot_json_settings);

        private sealed class LeaderboardSnapshotContractResolver : DefaultContractResolver
        {
            protected override Newtonsoft.Json.Serialization.JsonProperty CreateProperty(MemberInfo member, Newtonsoft.Json.MemberSerialization memberSerialization)
            {
                Newtonsoft.Json.Serialization.JsonProperty prop = base.CreateProperty(member, memberSerialization);
                if (prop.DeclaringType == typeof(SoloScoreInfo))
                {
                    if (prop.PropertyName == "beatmap" || prop.PropertyName == "beatmapset")
                        prop.Ignored = true;
                    else
                        prop.ShouldSerialize = null;
                }

                return prop;
            }
        }
    }
}
