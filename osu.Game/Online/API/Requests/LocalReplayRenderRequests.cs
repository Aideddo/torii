// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using osu.Framework.IO.Network;
using osu.Game.Online.API.Requests.Responses;

namespace osu.Game.Online.API.Requests
{
    public static class LocalReplayRenderShareHelper
    {
        public const string CATBOX_UPLOAD_ENDPOINT = @"https://catbox.moe/user/api.php";

        /// <summary>
        /// Maximum MP4 byte budget accepted for Catbox / Discord sharing (200 MiB).
        /// </summary>
        public const long MAX_SHARE_VIDEO_BYTES = 200L * 1024L * 1024L;

        /// <summary>
        /// Only 720p (1280x720) and 1080p (1920x1080) at 30 or 60 FPS are allowed for Discord posting.
        /// </summary>
        public static bool IsShareAllowedFormat(string? resolution, int fps)
        {
            if (fps != 30 && fps != 60)
                return false;

            if (string.IsNullOrWhiteSpace(resolution))
                return false;

            return resolution.Trim().ToLowerInvariant() switch
            {
                @"1280x720" or @"720p" => true,
                @"720p30" => fps == 30,
                @"720p60" => fps == 60,
                @"1920x1080" or @"1080p" => true,
                @"1080p30" => fps == 30,
                @"1080p60" => fps == 60,
                _ => false,
            };
        }

        /// <summary>
        /// Only 720p (1280x720) and 1080p (1920x1080) at 30 or 60 FPS are allowed for Discord posting.
        /// </summary>
        public static bool IsShareAllowedFormat(int width, int height, int fps) =>
            (fps == 30 || fps == 60)
            && ((width == 1280 && height == 720) || (width == 1920 && height == 1080));

        private static readonly Regex strict_catbox_mp4_regex = new Regex(
            @"^https://files\.catbox\.moe/[A-Za-z0-9_-]{4,64}\.mp4$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// Validates and normalizes a URL returned by anonymous Catbox upload.
        /// Rejects non-HTTPS URLs, alternate hosts, query/fragment parameters, userinfo, and non-MP4 paths.
        /// </summary>
        public static bool TryNormalizeCatboxMp4Url(string? rawUrl, out string? normalizedUrl)
        {
            normalizedUrl = null;
            if (string.IsNullOrWhiteSpace(rawUrl))
                return false;

            string trimmed = rawUrl.Trim();
            if (!strict_catbox_mp4_regex.IsMatch(trimmed))
                return false;

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !uri.IsDefaultPort)
                return false;

            normalizedUrl = uri.AbsoluteUri;
            return true;
        }
    }

    /// <summary>
    /// Registers a locally rendered score video session on the Torii backend so Discord can show live status.
    /// Hits <c>POST /api/v2/torii/replay-render/local/{score_id}/start</c>.
    /// </summary>
    public class StartLocalReplayRenderRequest : APIRequest<APIReplayRenderSubmission>
    {
        public override bool AllowConcurrentExecution => false;

        private readonly long scoreId;
        private readonly LocalReplayRenderStartPayload payload;

        public StartLocalReplayRenderRequest(long scoreId, LocalReplayRenderStartPayload payload)
        {
            this.scoreId = scoreId;
            this.payload = payload;
        }

        protected override string Target => $@"torii/replay-render/local/{scoreId}/start";

        protected override WebRequest CreateWebRequest()
        {
            var req = base.CreateWebRequest();
            req.Method = HttpMethod.Post;
            req.ContentType = @"application/json";
            req.AddRaw(JsonConvert.SerializeObject(payload));
            return req;
        }
    }

    /// <summary>
    /// Pushes throttled progress updates for an active local replay render share session.
    /// Hits <c>POST /api/v2/torii/replay-render/local/{render_id}/progress</c>.
    /// </summary>
    public class UpdateLocalReplayRenderProgressRequest : APIRequest
    {
        public override bool AllowConcurrentExecution => false;

        private readonly long renderId;
        private readonly LocalReplayRenderProgressPayload payload;

        public UpdateLocalReplayRenderProgressRequest(long renderId, LocalReplayRenderProgressPayload payload)
        {
            this.renderId = renderId;
            this.payload = payload;
        }

        protected override string Target => $@"torii/replay-render/local/{renderId}/progress";

        protected override WebRequest CreateWebRequest()
        {
            var req = base.CreateWebRequest();
            req.Method = HttpMethod.Post;
            req.ContentType = @"application/json";
            req.AddRaw(JsonConvert.SerializeObject(payload, new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore,
            }));
            return req;
        }
    }

    /// <summary>
    /// Completes a local replay render share session with a verified Catbox MP4 URL.
    /// Hits <c>POST /api/v2/torii/replay-render/local/{render_id}/complete</c>.
    /// </summary>
    public class CompleteLocalReplayRenderRequest : APIRequest
    {
        public override bool AllowConcurrentExecution => false;

        private readonly long renderId;
        private readonly LocalReplayRenderCompletePayload payload;

        public CompleteLocalReplayRenderRequest(long renderId, LocalReplayRenderCompletePayload payload)
        {
            this.renderId = renderId;
            this.payload = payload;
        }

        protected override string Target => $@"torii/replay-render/local/{renderId}/complete";

        protected override WebRequest CreateWebRequest()
        {
            var req = base.CreateWebRequest();
            req.Method = HttpMethod.Post;
            req.ContentType = @"application/json";
            req.AddRaw(JsonConvert.SerializeObject(payload, new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore,
            }));
            return req;
        }
    }

    /// <summary>
    /// Marks a local replay render share session as failed/cancelled on the Torii backend.
    /// Hits <c>POST /api/v2/torii/replay-render/local/{render_id}/fail</c>.
    /// </summary>
    public class FailLocalReplayRenderRequest : APIRequest
    {
        public override bool AllowConcurrentExecution => false;

        private readonly long renderId;
        private readonly LocalReplayRenderFailPayload payload;

        public FailLocalReplayRenderRequest(long renderId, LocalReplayRenderFailPayload payload)
        {
            this.renderId = renderId;
            this.payload = payload;
        }

        protected override string Target => $@"torii/replay-render/local/{renderId}/fail";

        protected override WebRequest CreateWebRequest()
        {
            var req = base.CreateWebRequest();
            req.Method = HttpMethod.Post;
            req.ContentType = @"application/json";
            req.AddRaw(JsonConvert.SerializeObject(payload));
            return req;
        }
    }

    public class LocalReplayRenderStartPayload
    {
        [JsonProperty(@"resolution")]
        public string Resolution { get; set; } = @"1080p60";

        [JsonProperty(@"skin")]
        public string Skin { get; set; } = @"default";

        [JsonProperty(@"motion_blur")]
        public bool MotionBlur { get; set; }

        [JsonProperty(@"fps")]
        public int Fps { get; set; } = 60;

        [JsonProperty(@"encoder")]
        public string? Encoder { get; set; }
    }

    public class LocalReplayRenderProgressPayload
    {
        [JsonProperty(@"progress")]
        public int Progress { get; set; }

        [JsonProperty(@"status")]
        public string Status { get; set; } = @"rendering";

        [JsonProperty(@"message")]
        public string? Message { get; set; }
    }

    public class LocalReplayRenderCompletePayload
    {
        [JsonProperty(@"video_url")]
        public string VideoUrl { get; set; } = string.Empty;

        [JsonProperty(@"file_size_bytes")]
        public long FileSizeBytes { get; set; }

        [JsonProperty(@"sha256")]
        public string? Sha256 { get; set; }
    }

    public class LocalReplayRenderFailPayload
    {
        [JsonProperty(@"error_message")]
        public string ErrorMessage { get; set; } = string.Empty;
    }
}
