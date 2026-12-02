// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Game.Online.API.Requests.Responses;

namespace osu.Game.Online.API.Requests
{
    /// <summary>
    /// Fetches active, unanswered Torii community polls eligible for the current player.
    /// </summary>
    public class GetPendingPollsRequest : APIRequest<APIPendingPollsResponse>
    {
        protected override string Target => @"torii/polls/pending";
    }
}
