#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Input;
using osu.Framework.IO.Stores;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Framework.Testing;
using osu.Framework.Timing;
using osu.Game;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Online;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.Leaderboards;
using osu.Game.Overlays.ReplayRender;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Configuration;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Configuration;
using osu.Game.Rulesets.Osu.Skinning.Legacy;
using osu.Game.Rulesets.Osu.UI.Cursor;
using osu.Game.Scoring;
using osu.Game.Scoring.Legacy;
using osu.Game.Screens;
using osu.Game.Screens.Play;
using osu.Game.Screens.Play.Leaderboards;
using osu.Game.Skinning;
using osu.Game.Users.Drawables;
using osuTK;
using osuTK.Graphics;

namespace osu.Desktop.ReplayRender
{
    /// <summary>
    /// Offscreen OsuGameBase host built directly into Torii that runs the full ruleset, mod, skin,
    /// storyboard, and audio engine, and drives ReplayPlayer deterministically to produce MP4 videos.
    /// </summary>
    public partial class ReplayRenderGame : OsuGameBase
    {
        private readonly RenderJobOptions options;
        private readonly RenderGameHost renderHost;
        private readonly Action<double, string>? onProgress;

        private OsuScreenStack? screenStack;
        private readonly Dictionary<int, APIUser> cachedApiUsers = new Dictionary<int, APIUser>();
        private APIScoresCollection? preloadedLeaderboard;
        private APIUser? preloadedReplayUser;

        public Exception? RenderException { get; private set; }

        public ReplayRenderGame(RenderJobOptions options, RenderGameHost renderHost, Action<double, string>? onProgress = null)
        {
            AudioManager.SuppressHardwareOutput = true;
            AudioManager.KeepSampleRawBytes = true;
            this.options = options;
            this.renderHost = renderHost;
            this.onProgress = onProgress;

            var renderApi = new DummyAPIAccess();

            if (!string.IsNullOrWhiteSpace(options.ApiUrl))
                renderApi.Endpoints.APIUrl = options.ApiUrl;
            if (!string.IsNullOrWhiteSpace(options.WebsiteUrl))
                renderApi.Endpoints.WebsiteUrl = options.WebsiteUrl;

            loadPreloadedOnlineData(renderApi);
            API = renderApi;
        }

        private void loadPreloadedOnlineData(DummyAPIAccess renderApi)
        {
            if (!string.IsNullOrWhiteSpace(options.LocalUserJson))
            {
                try
                {
                    var local = JsonConvert.DeserializeObject<APIUser>(options.LocalUserJson);
                    if (local != null)
                    {
                        applyUserCosmeticOverrides(local);
                        renderApi.LocalUser.Value = local;
                        if (local.Id > 1)
                            cachedApiUsers[local.Id] = local;
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(options.ReplayUserJson))
            {
                try
                {
                    preloadedReplayUser = JsonConvert.DeserializeObject<APIUser>(options.ReplayUserJson);
                    if (preloadedReplayUser != null)
                    {
                        if (preloadedReplayUser.Id == renderApi.LocalUser.Value.Id || preloadedReplayUser.Id <= 1)
                            applyUserCosmeticOverrides(preloadedReplayUser);

                        if (preloadedReplayUser.Id > 1)
                            cachedApiUsers[preloadedReplayUser.Id] = preloadedReplayUser;
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(options.LeaderboardPath) && File.Exists(options.LeaderboardPath))
            {
                try
                {
                    string json = File.ReadAllText(options.LeaderboardPath);
                    preloadedLeaderboard = JsonConvert.DeserializeObject<APIScoresCollection>(json);
                    if (preloadedLeaderboard?.Scores != null)
                    {
                        foreach (var s in preloadedLeaderboard.Scores)
                        {
                            if (s.User != null && s.User.Id > 1)
                                cachedApiUsers.TryAdd(s.User.Id, s.User);
                        }

                        if (preloadedLeaderboard.UserScore?.Score?.User != null && preloadedLeaderboard.UserScore.Score.User.Id > 1)
                            cachedApiUsers.TryAdd(preloadedLeaderboard.UserScore.Score.User.Id, preloadedLeaderboard.UserScore.Score.User);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "[ReplayRenderer] Failed to load preloaded leaderboard snapshot");
                }
            }

            renderApi.HandleRequest = req =>
            {
                if (req is GetUserRequest getUser && int.TryParse(getUser.Lookup, out int uid) && cachedApiUsers.TryGetValue(uid, out APIUser? foundUser))
                {
                    triggerApiSuccess(getUser, foundUser);
                    return true;
                }

                if (req is GetUsersRequest getUsers)
                {
                    var matches = getUsers.UserIds
                        .Select(id => cachedApiUsers.TryGetValue(id, out var u) ? u : null)
                        .Where(u => u != null)
                        .Cast<APIUser>()
                        .ToList();
                    triggerApiSuccess(getUsers, new GetUsersResponse { Users = matches });
                    return true;
                }

                return false;
            };
        }

        private static void triggerApiSuccess<T>(APIRequest<T> request, T result) where T : class
        {
            typeof(APIRequest<T>)
                .GetMethod("TriggerSuccess", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(T) }, null)
                ?.Invoke(request, new object[] { result });
        }

        private void applyUserCosmeticOverrides(APIUser user)
        {
            if (options.ToriiCosmeticsHidden)
            {
                user.EquippedAura = null;
                user.EquippedNameColour = null;
                return;
            }

            if (string.Equals(options.ToriiEquippedAura, "none", StringComparison.OrdinalIgnoreCase))
                user.EquippedAura = null;
            else if (!string.IsNullOrWhiteSpace(options.ToriiEquippedAura) &&
                     !string.Equals(options.ToriiEquippedAura, "profile", StringComparison.OrdinalIgnoreCase))
                user.EquippedAura = options.ToriiEquippedAura;

            if (string.Equals(options.ToriiEquippedNameColour, "none", StringComparison.OrdinalIgnoreCase))
                user.EquippedNameColour = null;
            else if (!string.IsNullOrWhiteSpace(options.ToriiEquippedNameColour) &&
                     !string.Equals(options.ToriiEquippedNameColour, "profile", StringComparison.OrdinalIgnoreCase))
                user.EquippedNameColour = options.ToriiEquippedNameColour;
        }

        protected override OnlineStore CreateOnlineStore() => new PreloadedOnlineStore(options.AvatarsManifestPath, options.ApiUrl, options.WebsiteUrl);

        protected override UserInputManager CreateUserInputManager() => new RenderRootInputManager(new Vector2(options.Width, options.Height));

        protected override Container CreateScalingContainer() => new Container { RelativeSizeAxes = Axes.Both };

        protected override void LoadComplete()
        {
            base.LoadComplete();

            renderHost.EnsureOfflineAudio(Audio);
            applyRenderSettings();

            screenStack = new OsuScreenStack
            {
                RelativeSizeAxes = Axes.Both,
            };

            Add(new RenderCaptureContainer(screenStack, renderHost)
            {
                Size = new Vector2(options.Width, options.Height),
            });

            _ = Task.Run(prepareAndStartAsync);
        }

        private void applyRenderSettings()
        {
            LocalConfig.SetValue(OsuSetting.DimLevel, Math.Clamp(options.BackgroundDim, 0.0, 1.0));
            LocalConfig.SetValue(OsuSetting.BlurLevel, 0.0);
            LocalConfig.SetValue(OsuSetting.ShowStoryboard, options.ShowStoryboard);
            LocalConfig.SetValue(OsuSetting.PreferNoVideo, !options.ShowVideo);
            LocalConfig.SetValue(OsuSetting.GameplayCursorSize, (float)Math.Clamp(options.CursorSize, 0.1, 2.0));
            LocalConfig.SetValue(OsuSetting.HUDVisibilityMode, options.ShowHud ? HUDVisibilityMode.Always : HUDVisibilityMode.Never);
            LocalConfig.SetValue(OsuSetting.GameplayLeaderboard, options.ShowHud);
            LocalConfig.SetValue(OsuSetting.BeatmapHitsounds, true);
            LocalConfig.SetValue(OsuSetting.ToriiAutoHideToolbar, true);

            bool allowCosmetics = !options.ToriiCosmeticsHidden;
            LocalConfig.SetValue(OsuSetting.UserAuraEnabled, allowCosmetics && options.ToriiAuraEnabled);
            LocalConfig.SetValue(OsuSetting.CosmeticsHidden, !allowCosmetics);
            LocalConfig.SetValue(OsuSetting.CosmeticsReducedMotion, options.ToriiCosmeticsReducedMotion);

            if (!allowCosmetics)
            {
                LocalConfig.SetValue(OsuSetting.EquippedNameColour, string.Empty);
                LocalConfig.SetValue(OsuSetting.EquippedCursorTrail, string.Empty);
                LocalConfig.SetValue(OsuSetting.OwnedCursorTrails, string.Empty);
                LocalConfig.SetValue(OsuSetting.CursorTrailCustomisations, string.Empty);
                LocalConfig.SetValue(OsuSetting.CursorTrailAdjustUnlocked, false);
            }
            else
            {
                if (string.Equals(options.ToriiEquippedNameColour, "none", StringComparison.OrdinalIgnoreCase))
                    LocalConfig.SetValue(OsuSetting.EquippedNameColour, string.Empty);
                else if (!string.IsNullOrEmpty(options.ToriiEquippedNameColour) &&
                         !string.Equals(options.ToriiEquippedNameColour, "profile", StringComparison.OrdinalIgnoreCase))
                    LocalConfig.SetValue(OsuSetting.EquippedNameColour, options.ToriiEquippedNameColour);

                LocalConfig.SetValue(OsuSetting.EquippedCursorTrail, options.ToriiEquippedCursorTrail ?? string.Empty);
                if (!string.IsNullOrEmpty(options.ToriiOwnedCursorTrails))
                    LocalConfig.SetValue(OsuSetting.OwnedCursorTrails, options.ToriiOwnedCursorTrails);
                if (!string.IsNullOrEmpty(options.ToriiCursorTrailCustomisations))
                    LocalConfig.SetValue(OsuSetting.CursorTrailCustomisations, options.ToriiCursorTrailCustomisations);
                LocalConfig.SetValue(OsuSetting.CursorTrailAdjustUnlocked, options.ToriiCursorTrailAdjustUnlocked);
            }

            if (options.DisableVisualEffects)
            {
                LocalConfig.SetValue(OsuSetting.HitLighting, false);
                LocalConfig.SetValue(OsuSetting.StarFountains, false);
                LocalConfig.SetValue(OsuSetting.LightenDuringBreaks, false);
                LocalConfig.SetValue(OsuSetting.FadePlayfieldWhenHealthLow, false);
                LocalConfig.SetValue(OsuSetting.BeatmapSkins, false);
                LocalConfig.SetValue(OsuSetting.BeatmapColours, false);
            }
            else
            {
                LocalConfig.SetValue(OsuSetting.BeatmapSkins, true);
                LocalConfig.SetValue(OsuSetting.BeatmapColours, true);
            }
        }

        private async Task prepareAndStartAsync()
        {
            try
            {
                onProgress?.Invoke(2, "Loading beatmap, skin, and replay...");

                if (!string.IsNullOrWhiteSpace(options.ReplayPath) &&
                    !string.IsNullOrWhiteSpace(options.SavedReplayPath) &&
                    File.Exists(options.ReplayPath))
                {
                    string src = Path.GetFullPath(options.ReplayPath);
                    string dst = Path.GetFullPath(options.SavedReplayPath);
                    if (!string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                        File.Copy(src, dst, overwrite: true);
                    }
                }

                List<Live<BeatmapSetInfo>> importedBeatmapSets = new();
                string? explicitOsuFilename = null;

                if (!string.IsNullOrWhiteSpace(options.BeatmapPath))
                {
                    string bp = Path.GetFullPath(options.BeatmapPath);
                    if (Directory.Exists(bp))
                    {
                        var imported = await BeatmapManager.Import(
                            new ProgressNotificationPlaceholder(),
                            new[] { new NonDeletingImportTask(bp) }).ConfigureAwait(false);
                        importedBeatmapSets.AddRange(imported);
                    }
                    else if (File.Exists(bp))
                    {
                        if (bp.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                        {
                            explicitOsuFilename = Path.GetFileName(bp);
                            string parentDir = Path.GetDirectoryName(bp)!;
                            var imported = await BeatmapManager.Import(
                                new ProgressNotificationPlaceholder(),
                                new[] { new NonDeletingImportTask(parentDir) }).ConfigureAwait(false);
                            importedBeatmapSets.AddRange(imported);
                        }
                        else
                        {
                            var imported = await BeatmapManager.Import(
                                new ProgressNotificationPlaceholder(),
                                new[] { new NonDeletingImportTask(bp) }).ConfigureAwait(false);
                            importedBeatmapSets.AddRange(imported);
                        }
                    }
                    else
                    {
                        throw new FileNotFoundException($"Beatmap path not found: {bp}");
                    }
                }

                await applySkinAsync().ConfigureAwait(false);

                Score score;
                WorkingBeatmap workingBeatmap;

                if (!string.IsNullOrWhiteSpace(options.ReplayPath))
                {
                    string rp = Path.GetFullPath(options.ReplayPath);
                    if (!File.Exists(rp))
                        throw new FileNotFoundException($"Replay file not found: {rp}");

                    var importedScores = await ScoreManager.Import(
                        new ProgressNotificationPlaceholder(),
                        new[] { new NonDeletingImportTask(rp) }).ConfigureAwait(false);

                    var importedScoreInfo = importedScores.FirstOrDefault()?.PerformRead(s => s.Detach());
                    Score? loadedScore = importedScoreInfo != null ? ScoreManager.GetScore(importedScoreInfo) : null;

                    if (loadedScore == null)
                    {
                        using var stream = File.OpenRead(rp);
                        var fallbackDecoder = new DirectLegacyScoreDecoder(RulesetStore, BeatmapManager, importedBeatmapSets);
                        loadedScore = fallbackDecoder.Parse(stream);
                    }

                    score = loadedScore;
                    var beatmapInfo = score.ScoreInfo.BeatmapInfo
                        ?? throw new InvalidOperationException("Replay does not have a matching beatmap imported.");

                    workingBeatmap = BeatmapManager.GetWorkingBeatmap(beatmapInfo);
                }
                else if (options.Autoplay)
                {
                    BeatmapInfo? targetBeatmapInfo = resolveAutoplayBeatmap(importedBeatmapSets, explicitOsuFilename, options.Ruleset);
                    if (targetBeatmapInfo == null)
                        throw new InvalidOperationException("No beatmap available for autoplay render. Pass --beatmap.");

                    RulesetInfo rulesetInfo = resolveRuleset(options.Ruleset) ?? targetBeatmapInfo.Ruleset;
                    Ruleset ruleset = rulesetInfo.CreateInstance();

                    Mod[] mods = ModParser.ParseMods(ruleset, options.Mods, options.ModsJson, ensureAutoplay: true);
                    workingBeatmap = BeatmapManager.GetWorkingBeatmap(targetBeatmapInfo);
                    IBeatmap playable = workingBeatmap.GetPlayableBeatmap(rulesetInfo, mods);

                    var autoplayMod = mods.OfType<ModAutoplay>().FirstOrDefault()
                        ?? throw new InvalidOperationException("ModAutoplay could not be instantiated.");

                    score = autoplayMod.CreateScoreFromReplayData(playable, mods);
                    score.ScoreInfo.BeatmapInfo = targetBeatmapInfo;
                    score.ScoreInfo.BeatmapHash = targetBeatmapInfo.Hash;
                    score.ScoreInfo.Ruleset = rulesetInfo;
                    score.ScoreInfo.Mods = mods;
                    score.ScoreInfo.User = new APIUser { Username = "Torii Autoplay" };

                    if (!string.IsNullOrWhiteSpace(options.SavedReplayPath))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.SavedReplayPath))!);
                        using var fs = File.Create(options.SavedReplayPath);
                        new LegacyScoreEncoder(score, playable).Encode(fs);
                    }
                }
                else
                {
                    throw new InvalidOperationException("Either ReplayPath (.osr) or Autoplay=true must be specified.");
                }

                if (workingBeatmap is DummyWorkingBeatmap)
                    throw new InvalidOperationException("Failed to resolve beatmap audio/objects (DummyWorkingBeatmap). Ensure the matching .osz/.olz/.osu is provided.");

                if (preloadedLeaderboard == null && workingBeatmap.BeatmapInfo.OnlineID > 0)
                    await tryFetchOnlineLeaderboardFallbackAsync(workingBeatmap.BeatmapInfo.OnlineID, score.ScoreInfo.Ruleset.ShortName).ConfigureAwait(false);

                Schedule(() =>
                {
                    if (preloadedReplayUser != null)
                        score.ScoreInfo.User = preloadedReplayUser;
                    else if (score.ScoreInfo.User is APIUser replayApiUser)
                        applyUserCosmeticOverrides(replayApiUser);

                    if (preloadedLeaderboard?.Scores != null && preloadedLeaderboard.Scores.Count > 0)
                    {
                        foreach (var s in preloadedLeaderboard.Scores)
                        {
                            if ((s.User == null || string.IsNullOrWhiteSpace(s.User.Username)) &&
                                s.UserID > 1 &&
                                cachedApiUsers.TryGetValue(s.UserID, out APIUser? cachedU))
                            {
                                s.User = cachedU;
                            }
                        }

                        var converted = preloadedLeaderboard.Scores
                            .Select(s => s.ToScoreInfo(RulesetStore, workingBeatmap.BeatmapInfo))
                            .OrderByDescending(s => s.TotalScore)
                            .Select((s, idx) =>
                            {
                                s.Position = idx + 1;
                                return s;
                            })
                            .ToArray();

                        ScoreInfo? userScoreInfo = preloadedLeaderboard.UserScore?.CreateScoreInfo(RulesetStore, workingBeatmap.BeatmapInfo);
                        LeaderboardManager.SeedOnlineScores(LeaderboardScores.Success(converted, converted.Length, preloadedLeaderboard.ScoresCount, userScoreInfo));
                    }

                    OfflineAudioCapture offlineAudio = renderHost.EnsureOfflineAudio(Audio);
                    double initialTempo = estimateInitialTempoFromMods(score.ScoreInfo.Mods);
                    string? audioFile = workingBeatmap.BeatmapInfo.Metadata?.AudioFile;
                    string? audioStoragePath = !string.IsNullOrEmpty(audioFile)
                        ? workingBeatmap.BeatmapSetInfo?.GetPathForFile(audioFile)
                        : null;
                    using Stream? audioStream = !string.IsNullOrEmpty(audioStoragePath)
                        ? workingBeatmap.GetStream(audioStoragePath)
                        : (!string.IsNullOrEmpty(audioFile) ? workingBeatmap.GetStream(audioFile) : null);
                    if (audioStream == null && !string.IsNullOrEmpty(audioFile))
                        Logger.Log($"[ReplayRenderer] Could not open beatmap audio stream for '{audioFile}' (storagePath='{audioStoragePath ?? "null"}')", LoggingTarget.Runtime, LogLevel.Important);
                    double fallbackLenMs = Math.Max(workingBeatmap.BeatmapInfo.Length + 5000.0, 10000.0);
                    if (workingBeatmap.Beatmap?.HitObjects.Count > 0)
                        fallbackLenMs = Math.Max(fallbackLenMs, workingBeatmap.Beatmap.GetLastObjectTime() + 5000.0);
                    DeterministicOfflineTrack deterministicTrack = offlineAudio.CreateTrack(
                        audioStream,
                        audioFile ?? workingBeatmap.BeatmapInfo.ToString(),
                        renderHost.DeterministicSimClock,
                        fallbackLenMs,
                        initialTempo);

                    WorkingBeatmap renderWorkingBeatmap = new OfflineWorkingBeatmap(workingBeatmap, Audio, deterministicTrack);

                    Ruleset.Value = score.ScoreInfo.Ruleset;
                    Beatmap.Value = renderWorkingBeatmap;
                    SelectedMods.Value = score.ScoreInfo.Mods;

                    var player = new RenderReplayPlayer(score, options, renderHost, Audio, onProgress);
                    screenStack!.Push(player);
                });
            }
            catch (Exception ex)
            {
                RenderException = ex;
                Logger.Error(ex, "[ReplayRenderer] Fatal error preparing replay render");
                Schedule(() => Host.Exit());
            }
        }

        private async Task tryFetchOnlineLeaderboardFallbackAsync(int beatmapOnlineId, string rulesetShortName)
        {
            string apiRoot = (options.ApiUrl ?? new ToriiEndpointConfiguration().APIUrl).TrimEnd('/');
            if (string.IsNullOrEmpty(apiRoot))
                return;

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                string url = $"{apiRoot}/api/v2/beatmaps/{beatmapOnlineId}/scores?type=global&mode={Uri.EscapeDataString(rulesetShortName)}&limit=50";
                using HttpResponseMessage resp = await http.GetAsync(url).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return;

                string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var fetched = JsonConvert.DeserializeObject<APIScoresCollection>(json);
                if (fetched?.Scores != null && fetched.Scores.Count > 0)
                {
                    string baseWebUrl = (options.WebsiteUrl ?? options.ApiUrl ?? new ToriiEndpointConfiguration().WebsiteUrl).TrimEnd('/');
                    string baseApiUrl = (options.ApiUrl ?? baseWebUrl).TrimEnd('/');

                    void normalizeUserAvatar(APIUser? u)
                    {
                        if (u == null || string.IsNullOrWhiteSpace(u.AvatarUrl))
                            return;

                        string raw = u.AvatarUrl.Trim();
                        if (raw.StartsWith("//", StringComparison.Ordinal))
                            u.AvatarUrl = "https:" + raw;
                        else if (raw.StartsWith('/') && !string.IsNullOrEmpty(baseWebUrl))
                            u.AvatarUrl = (raw.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(baseApiUrl) ? baseApiUrl : baseWebUrl) + raw;
                    }

                    normalizeUserAvatar(fetched.UserScore?.Score?.User);
                    preloadedLeaderboard = fetched;
                    foreach (var s in fetched.Scores)
                    {
                        normalizeUserAvatar(s.User);
                        if (s.User != null && s.User.Id > 1)
                            cachedApiUsers.TryAdd(s.User.Id, s.User);
                    }
                }
            }
            catch
            {
            }
        }

        private async Task applySkinAsync()
        {
            string skinArg = (options.Skin ?? "default").Trim();

            if (File.Exists(skinArg) || Directory.Exists(skinArg))
            {
                var imported = await SkinManager.Import(
                    new ProgressNotificationPlaceholder(),
                    new[] { new NonDeletingImportTask(skinArg) }).ConfigureAwait(false);
                var first = imported.FirstOrDefault();
                if (first != null)
                {
                    Schedule(() => SkinManager.CurrentSkinInfo.Value = first);
                    return;
                }
            }

            string normalized = skinArg.ToLowerInvariant();
            IList<Live<SkinInfo>> usableSkins = SkinManager.GetAllUsableSkins();

            Guid argonSkinId = new Guid("CFFA69DE-B3E3-4DEE-8563-3C4F425C05D0");
            Guid argonProSkinId = new Guid("9FC9CF5D-0F16-4C71-8256-98868321AC43");
            Guid trianglesSkinId = new Guid("2991CFD8-2140-469A-BCB9-2EC23FBCE4AD");
            Guid classicSkinId = new Guid("81F02CD3-EEC6-4865-AC23-FAE26A386187");

            Live<SkinInfo>? target = normalized switch
            {
                "default" or "argon" => usableSkins.FirstOrDefault(s => s.ID == argonSkinId)
                                        ?? usableSkins.FirstOrDefault(s => s.PerformRead(i => i.Name.Contains("argon", StringComparison.OrdinalIgnoreCase) && !i.Name.Contains("pro", StringComparison.OrdinalIgnoreCase))),
                "argon-pro" or "argon pro" => usableSkins.FirstOrDefault(s => s.ID == argonProSkinId)
                                              ?? usableSkins.FirstOrDefault(s => s.PerformRead(i => i.Name.Contains("argon", StringComparison.OrdinalIgnoreCase) && i.Name.Contains("pro", StringComparison.OrdinalIgnoreCase))),
                "triangles" => usableSkins.FirstOrDefault(s => s.ID == trianglesSkinId)
                               ?? usableSkins.FirstOrDefault(s => s.PerformRead(i => i.Name.Contains("triangles", StringComparison.OrdinalIgnoreCase))),
                "classic" or "legacy" or "torii-classic" => usableSkins.FirstOrDefault(s => s.ID == classicSkinId)
                                                          ?? usableSkins.FirstOrDefault(s => s.PerformRead(i => i.Name.Contains("classic", StringComparison.OrdinalIgnoreCase))),
                _ => usableSkins.FirstOrDefault(s => Guid.TryParse(skinArg, out Guid g) && s.ID == g)
                     ?? usableSkins.FirstOrDefault(s => s.PerformRead(i => string.Equals(i.Name, skinArg, StringComparison.OrdinalIgnoreCase)))
                     ?? usableSkins.FirstOrDefault(s => s.PerformRead(i => i.Name.Contains(skinArg, StringComparison.OrdinalIgnoreCase)))
            };

            if (target != null)
                Schedule(() => SkinManager.CurrentSkinInfo.Value = target);
        }

        private BeatmapInfo? resolveAutoplayBeatmap(List<Live<BeatmapSetInfo>> importedSets, string? explicitOsuFilename, string? preferredRuleset)
        {
            foreach (var set in importedSets)
            {
                var found = set.PerformRead(s =>
                {
                    if (!string.IsNullOrEmpty(explicitOsuFilename))
                    {
                        var byName = s.Beatmaps.FirstOrDefault(b =>
                            string.Equals(b.Path, explicitOsuFilename, StringComparison.OrdinalIgnoreCase));
                        if (byName != null)
                            return byName.Detach();
                    }

                    if (!string.IsNullOrWhiteSpace(preferredRuleset))
                    {
                        var byRuleset = s.Beatmaps
                            .Where(b => string.Equals(b.Ruleset.ShortName, preferredRuleset, StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(b => b.StarRating)
                            .FirstOrDefault();
                        if (byRuleset != null)
                            return byRuleset.Detach();

                        var convertible = s.Beatmaps
                            .Where(b => b.Ruleset.OnlineID == 0)
                            .OrderByDescending(b => b.StarRating)
                            .FirstOrDefault();
                        if (convertible != null)
                            return convertible.Detach();
                    }

                    return s.Beatmaps.OrderByDescending(b => b.StarRating).FirstOrDefault()?.Detach();
                });

                if (found != null)
                    return found;
            }

            return BeatmapManager.GetAllUsableBeatmapSets()
                .SelectMany(s => s.Beatmaps)
                .FirstOrDefault()?.Detach();
        }

        private RulesetInfo? resolveRuleset(string? shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName))
                return null;

            return RulesetStore.AvailableRulesets.FirstOrDefault(r =>
                string.Equals(r.ShortName, shortName, StringComparison.OrdinalIgnoreCase));
        }

        private sealed class PreloadedOnlineStore : OnlineStore, IResourceStore<byte[]>
        {
            private readonly Dictionary<string, string> preloadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            private readonly string? extraHostA;
            private readonly string? extraHostB;

            public PreloadedOnlineStore(string? manifestPath, string? apiUrl, string? websiteUrl)
            {
                if (!string.IsNullOrWhiteSpace(apiUrl) && Uri.TryCreate(apiUrl, UriKind.Absolute, out Uri? u1))
                    extraHostA = u1.Host;
                if (!string.IsNullOrWhiteSpace(websiteUrl) && Uri.TryCreate(websiteUrl, UriKind.Absolute, out Uri? u2))
                    extraHostB = u2.Host;

                if (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath))
                {
                    try
                    {
                        var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifestPath));
                        if (map != null)
                        {
                            foreach (var kvp in map)
                            {
                                if (File.Exists(kvp.Value))
                                    preloadedFiles[kvp.Key] = kvp.Value;
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }

            protected override string GetLookupUrl(string url)
            {
                if (preloadedFiles.ContainsKey(url) || TrustedDomainOnlineStore.IsAllowedUrl(url))
                    return url;

                if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
                    ((!string.IsNullOrEmpty(extraHostA) && string.Equals(uri.Host, extraHostA, StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrEmpty(extraHostB) && string.Equals(uri.Host, extraHostB, StringComparison.OrdinalIgnoreCase))))
                {
                    return url;
                }

                return string.Empty;
            }

#nullable disable warnings
            public override byte[]? Get(string url)
            {
                if (preloadedFiles.TryGetValue(url, out string? localPath) && File.Exists(localPath))
                {
                    try
                    {
                        return File.ReadAllBytes(localPath);
                    }
                    catch
                    {
                    }
                }

                return base.Get(url);
            }

            public new Stream? GetStream(string url)
            {
                byte[]? data = Get(url);
                return data != null ? new MemoryStream(data) : null;
            }

            public new async Task<byte[]?> GetAsync(string url, CancellationToken cancellationToken = default)
            {
                if (preloadedFiles.TryGetValue(url, out string? localPath) && File.Exists(localPath))
                {
                    try
                    {
                        return await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                return await base.GetAsync(url, cancellationToken).ConfigureAwait(false);
            }
#nullable restore warnings
        }

        private static double estimateInitialTempoFromMods(IReadOnlyList<Mod> mods)
        {
            double tempo = 1.0;
            foreach (Mod mod in mods)
            {
                if (mod is ModRateAdjust rateMod && mod is not ModAdaptiveSpeed)
                {
                    // Nightcore/Daycore (and DT/HT with AdjustPitch) shift Frequency instead of pitch-preserving Tempo.
                    bool shiftsPitch = mod.Acronym is "NC" or "DC"
                                       || mod.GetType().Name.Contains("Nightcore", StringComparison.Ordinal)
                                       || mod.GetType().Name.Contains("Daycore", StringComparison.Ordinal)
                                       || (rateMod.GetType().GetProperty("AdjustPitch")?.GetValue(rateMod) is osu.Framework.Bindables.Bindable<bool> ap && ap.Value);
                    if (!shiftsPitch)
                        tempo *= rateMod.SpeedChange.Value;
                }
            }
            return tempo;
        }

        private sealed class OfflineWorkingBeatmap : WorkingBeatmap
        {
            private readonly WorkingBeatmap inner;
            private readonly Track offlineTrack;

            public OfflineWorkingBeatmap(WorkingBeatmap inner, AudioManager audioManager, Track offlineTrack)
                : base(inner.BeatmapInfo, audioManager)
            {
                this.inner = inner;
                this.offlineTrack = offlineTrack;
            }

            protected override IBeatmap GetBeatmap() => inner.Beatmap;
            public override osu.Framework.Graphics.Textures.Texture GetBackground() => inner.GetBackground();
            public override osu.Framework.Graphics.Textures.Texture GetPanelBackground() => inner.GetPanelBackground();
            protected override Track GetBeatmapTrack() => offlineTrack;
            protected override ISkin GetSkin() => inner.Skin;
            public override Stream GetStream(string storagePath) => inner.GetStream(storagePath);
            public override IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken token) => inner.GetPlayableBeatmap(ruleset, mods, token);
        }

        private sealed class NonDeletingImportTask : ImportTask
        {
            public NonDeletingImportTask(string path)
                : base(path)
            {
            }

            public override void DeleteFile()
            {
            }
        }

        private partial class ProgressNotificationPlaceholder : osu.Game.Overlays.Notifications.ProgressNotification
        {
        }

        private partial class RenderRootInputManager : UserInputManager
        {
            private readonly Vector2 fixedSize;

            public RenderRootInputManager(Vector2 fixedSize)
            {
                this.fixedSize = fixedSize;
                base.Size = fixedSize;
            }

            public override Vector2 Size
            {
                get => base.Size;
                set => base.Size = fixedSize;
            }
        }

        private partial class RenderCaptureContainer : Container, IBufferedDrawable
        {
            private readonly RenderGameHost renderHost;
            private readonly BufferedDrawNodeSharedData sharedData = new BufferedDrawNodeSharedData(formats: new[] { RenderBufferFormat.D24S8 }, pixelSnapping: true, clipToRootNode: false);
            private IShader textureShader = null!;
            private long highestVersion;

            public RenderCaptureContainer(Drawable child, RenderGameHost renderHost)
            {
                this.renderHost = renderHost;
                Child = child;
            }

            [BackgroundDependencyLoader]
            private void load(ShaderManager shaders)
            {
                textureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
            }

            IShader ITexturedShaderDrawable.TextureShader => textureShader;
            Color4 IBufferedDrawable.BackgroundColour => Color4.Black;
            DrawColourInfo? IBufferedDrawable.FrameBufferDrawColour => new DrawColourInfo(Color4.White);
            Vector2 IBufferedDrawable.FrameBufferScale => Vector2.One;

            protected override RectangleF ComputeChildMaskingBounds() => ScreenSpaceDrawQuad.AABBFloat;

            protected override void UpdateAfterChildren()
            {
                base.UpdateAfterChildren();
                if (renderHost.IsCapturing)
                    Invalidate(Invalidation.DrawNode);
            }

            protected override DrawNode CreateDrawNode() => new RenderCaptureDrawNode(
                this,
                (CompositeDrawableDrawNode)base.CreateDrawNode(),
                sharedData,
                renderHost,
                baseVer => highestVersion = Math.Max(highestVersion, baseVer) + 1);

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);
                sharedData.Dispose();
            }

            private class RenderCaptureDrawNode : BufferedDrawNode, ICompositeDrawNode
            {
                private readonly RenderGameHost renderHost;
                private readonly Func<long, long> nextVersion;
                private long capturedVersion;

                protected new CompositeDrawableDrawNode Child => (CompositeDrawableDrawNode)base.Child;

                public RenderCaptureDrawNode(IBufferedDrawable source, CompositeDrawableDrawNode child, BufferedDrawNodeSharedData sharedData, RenderGameHost renderHost, Func<long, long> nextVersion)
                    : base(source, child, sharedData)
                {
                    this.renderHost = renderHost;
                    this.nextVersion = nextVersion;
                }

                public List<DrawNode>? Children
                {
                    get => Child.Children;
                    set => Child.Children = value;
                }

                public bool AddChildDrawNodes => renderHost.IsCapturing || RequiresRedraw;

                public override void ApplyState()
                {
                    base.ApplyState();
                    if (renderHost.IsCapturing)
                        capturedVersion = nextVersion(base.GetDrawVersion());
                }

                protected override long GetDrawVersion() => renderHost.IsCapturing ? capturedVersion : base.GetDrawVersion();

                protected override void DrawContents(IRenderer renderer)
                {
                    if (renderHost.ShowWindow)
                        base.DrawContents(renderer);

                    if (renderHost.IsCapturing)
                        renderHost.PendingCaptureBuffer = SharedData.MainBuffer;
                }
            }
        }

        private sealed class DirectLegacyScoreDecoder : LegacyScoreDecoder
        {
            private readonly RulesetStore rulesets;
            private readonly BeatmapManager beatmaps;
            private readonly List<Live<BeatmapSetInfo>> preferredSets;

            public DirectLegacyScoreDecoder(RulesetStore rulesets, BeatmapManager beatmaps, List<Live<BeatmapSetInfo>> preferredSets)
            {
                this.rulesets = rulesets;
                this.beatmaps = beatmaps;
                this.preferredSets = preferredSets;
            }

            protected override Ruleset GetRuleset(int rulesetId) =>
                rulesets.GetRuleset(rulesetId)?.CreateInstance()
                ?? throw new InvalidOperationException($"Ruleset ID {rulesetId} not found.");

            protected override WorkingBeatmap GetBeatmap(string md5Hash)
            {
                var byMd5 = beatmaps.QueryBeatmap(b => b.MD5Hash == md5Hash);
                if (byMd5 != null)
                    return beatmaps.GetWorkingBeatmap(byMd5);

                foreach (var set in preferredSets)
                {
                    var fallback = set.PerformRead(s =>
                        (s.Beatmaps.FirstOrDefault(b => b.MD5Hash == md5Hash) ?? s.Beatmaps.FirstOrDefault())?.Detach());
                    if (fallback != null)
                        return beatmaps.GetWorkingBeatmap(fallback);
                }

                return new DummyWorkingBeatmap(null!, null!);
            }
        }

        private partial class RenderReplayPlayer : ReplayPlayer
        {
            private static readonly MethodInfo? cursor_trail_reset_time_method = typeof(CursorTrail).GetMethod("resetTime", BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly FieldInfo? legacy_cursor_trail_last_time_field = typeof(LegacyCursorTrail).GetField("lastTrailTime", BindingFlags.Instance | BindingFlags.NonPublic);

            private readonly RenderJobOptions options;
            private readonly RenderGameHost renderHost;
            private readonly osu.Framework.Audio.AudioManager audioManager;
            private readonly Action<double, string>? onProgress;

            private double? completionClockTime;
            private double? failClockTime;
            private double? passedClockTime;
            private double? pastEndClockTime;
            private double lastBeatmapTimeMs = double.MinValue;
            private double lastBeatmapAdvanceTime;
            private bool cursorTrailSynced;
            private double? captureStartBeatmapTime;
            private Stopwatch? avatarWaitStopwatch;
            private double totalDurationMs;
            private int lastReportedPercent = -1;
            private bool captureStarted;
            private bool finished;

            public RenderReplayPlayer(
                Score score,
                RenderJobOptions options,
                RenderGameHost renderHost,
                osu.Framework.Audio.AudioManager audioManager,
                Action<double, string>? onProgress)
                : base(score, new PlayerConfiguration
                {
                    AllowPause = false,
                    AllowRestart = false,
                    AllowSkipping = options.SkipIntro,
                    AutomaticallySkipIntro = options.SkipIntro,
                    AllowUserInteraction = false,
                    ShowResults = false,
                })
            {
                this.options = options;
                this.renderHost = renderHost;
                this.audioManager = audioManager;
                this.onProgress = onProgress;
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                if (!LoadedBeatmapSuccessfully)
                {
                    renderHost.Exit();
                    return;
                }

                if (!options.ShowHud)
                {
                    HUDOverlay.ShowHud.Value = false;
                    HUDOverlay.ShowHud.Disabled = true;
                }

                // Ensure the selected skin's cursor trail stays enabled after RulesetConfigCache is loaded.
                if (Dependencies.Get<IRulesetConfigCache>() is RulesetConfigCache rulesetConfigs &&
                    rulesetConfigs.IsLoaded &&
                    Score.ScoreInfo.Ruleset.OnlineID == 0 &&
                    rulesetConfigs.GetConfigFor(Score.ScoreInfo.Ruleset.CreateInstance()) is OsuRulesetConfigManager osuConfig)
                {
                    osuConfig.SetValue(OsuRulesetSetting.ShowCursorTrail, true);
                }

                cursorTrailSynced = syncCursorTrailClock(DrawableRuleset?.Cursor);

                totalDurationMs = Math.Max(1000, GameplayState.Beatmap.GetLastObjectTime() + 1000);
            }

            protected override void Update()
            {
                base.Update();

                if (finished || !LoadedBeatmapSuccessfully)
                    return;

                if (!captureStarted)
                {
                    if (!GameplayClockContainer.IsRunning)
                        return;

                    if (hasPendingAvatarLoads())
                    {
                        avatarWaitStopwatch ??= Stopwatch.StartNew();
                        if (avatarWaitStopwatch.ElapsedMilliseconds < 1000)
                            return;
                    }

                    finishAvatarFadeTransforms();
                    captureStarted = true;
                    captureStartBeatmapTime = GameplayClockContainer.CurrentTime;
                    lastBeatmapTimeMs = captureStartBeatmapTime.Value;
                    lastBeatmapAdvanceTime = Time.Current;

                    double clockRate = Math.Max(0.25, GameplayClockContainer.Rate);
                    double estSeconds = Math.Max(1.0, (totalDurationMs - captureStartBeatmapTime.Value) / 1000.0 / clockRate + 2.0);
                    if (options.MaxDurationSeconds is double capSec)
                        estSeconds = Math.Min(estSeconds, capSec + 2.5);
                    options.EstimatedDurationSeconds = estSeconds;

                    renderHost.StartCapture(audioManager);
                    onProgress?.Invoke(5, $"Rendering 0% [{renderHost.ActiveEncoderName}]");
                }

                if (!cursorTrailSynced)
                    cursorTrailSynced = syncCursorTrailClock(DrawableRuleset?.Cursor);

                double currentMs = GameplayClockContainer.CurrentTime;
                double startMs = captureStartBeatmapTime ?? GameplayClockContainer.StartTime;
                double progress = Math.Clamp((currentMs - startMs) / Math.Max(1.0, totalDurationMs - startMs) * 90.0 + 5.0, 5.0, 95.0);
                int pct = (int)Math.Round(progress);

                if (pct != lastReportedPercent)
                {
                    lastReportedPercent = pct;
                    onProgress?.Invoke(progress, $"Rendering {pct}% [{renderHost.ActiveEncoderName}]");
                }

                if (options.MaxDurationSeconds is double maxSec && (currentMs - startMs) / 1000.0 >= maxSec * GameplayClockContainer.Rate)
                {
                    finishRender();
                    return;
                }

                if (Math.Abs(currentMs - lastBeatmapTimeMs) > 0.01)
                {
                    lastBeatmapTimeMs = currentMs;
                    lastBeatmapAdvanceTime = Time.Current;
                }

                if (GameplayState.HasPassed)
                {
                    passedClockTime ??= Time.Current;
                    bool storyboardRunning = DimmableStoryboard.ContentDisplayed
                                             && !DimmableStoryboard.HasStoryboardEnded.Value
                                             && (Time.Current - passedClockTime.Value) < 2000;
                    if (!storyboardRunning)
                    {
                        completionClockTime ??= Time.Current;
                        if (Time.Current - completionClockTime.Value >= 1200)
                            finishRender();
                    }
                }
                else if (GameplayState.HasFailed)
                {
                    failClockTime ??= Time.Current;
                    if (Time.Current - failClockTime.Value >= 1500)
                        finishRender();
                }
                else if (currentMs >= totalDurationMs + 1500)
                {
                    pastEndClockTime ??= Time.Current;
                    if (Time.Current - pastEndClockTime.Value >= 1200)
                        finishRender();
                }
                else if (Time.Current - lastBeatmapAdvanceTime >= 2500)
                {
                    finishRender();
                }
            }

            private bool hasPendingAvatarLoads()
            {
                if (!options.ShowHud)
                    return false;

                var scores = HUDOverlay.ChildrenOfType<osu.Game.Screens.Play.HUD.DrawableGameplayLeaderboardScore>()
                    .OrderBy(s => s.DisplayOrder.Value)
                    .ToList();
                if (scores.Count == 0)
                    return false;

                foreach (var scoreRow in scores.Take(8).Concat(scores.Where(s => s.Tracked)).Distinct())
                {
                    if (!scoreRow.ChildrenOfType<DrawableAvatar>().Any())
                        return true;
                }

                return false;
            }

            private void finishAvatarFadeTransforms()
            {
                foreach (var avatar in HUDOverlay.ChildrenOfType<DrawableAvatar>())
                    avatar.Parent?.FinishTransforms(true);
            }

            private bool syncCursorTrailClock(Drawable? root)
            {
                if (root == null)
                    return false;

                bool foundAny = false;
                foreach (CursorTrail trail in root.ChildrenOfType<CursorTrail>())
                {
                    foundAny = true;
                    if (trail.Clock is FramedClock fc && !ReferenceEquals(fc.Source, renderHost.SimulationClock))
                    {
                        fc.ChangeSource(renderHost.SimulationClock);
                        fc.ProcessFrame();
                        cursor_trail_reset_time_method?.Invoke(trail, null);

                        if (trail is LegacyCursorTrail)
                            legacy_cursor_trail_last_time_field?.SetValue(trail, double.MinValue);
                    }
                }

                return foundAny;
            }

            private void finishRender()
            {
                if (finished)
                    return;

                finished = true;
                onProgress?.Invoke(97, "Muxing audio and finalizing MP4...");
                renderHost.StopCapture();
                renderHost.Exit();
            }
        }
    }
}
