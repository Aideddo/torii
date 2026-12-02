// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.Net.Http;
using Newtonsoft.Json;
using osu.Framework.IO.Network;
using osu.Game.Online.API.Requests.Responses;

namespace osu.Game.Online.API.Requests
{
    /// <summary>
    /// Submits answers to a Torii community poll and claims any configured Torii Points reward.
    /// </summary>
    public class SubmitPollResponseRequest : APIRequest<APIPollSubmitResponse>
    {
        private readonly int pollId;
        private readonly Dictionary<string, object> answers;

        public override bool AllowConcurrentExecution => false;

        public SubmitPollResponseRequest(int pollId, Dictionary<string, object> answers)
        {
            this.pollId = pollId;
            this.answers = answers;
        }

        protected override WebRequest CreateWebRequest()
        {
            var req = base.CreateWebRequest();
            req.Method = HttpMethod.Post;
            req.ContentType = @"application/json";
            req.AddRaw(JsonConvert.SerializeObject(new { answers }));
            return req;
        }

        protected override string Target => $@"torii/polls/{pollId}/respond";
    }
}
