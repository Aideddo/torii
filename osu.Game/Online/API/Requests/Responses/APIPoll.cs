// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using Newtonsoft.Json;

namespace osu.Game.Online.API.Requests.Responses
{
    public class APIPendingPollsResponse
    {
        [JsonProperty("polls")]
        public APIPoll[] Polls { get; set; } = Array.Empty<APIPoll>();
    }

    public class APIPoll
    {
        [JsonProperty("id")]
        public int Id { get; set; }

        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;

        [JsonProperty("subtitle")]
        public string Subtitle { get; set; } = string.Empty;

        [JsonProperty("icon")]
        public string Icon { get; set; } = "poll";

        [JsonProperty("estimated_seconds")]
        public int EstimatedSeconds { get; set; } = 10;

        [JsonProperty("reward_points")]
        public int RewardPoints { get; set; }

        [JsonProperty("questions")]
        public APIPollQuestion[] Questions { get; set; } = Array.Empty<APIPollQuestion>();

        [JsonProperty("starts_at")]
        public string StartsAt { get; set; }

        [JsonProperty("ends_at")]
        public string EndsAt { get; set; }
    }

    public class APIPollQuestion
    {
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>
        /// One of: single_choice, multi_choice, scale, stars, yes_no, text.
        /// </summary>
        [JsonProperty("type")]
        public string Type { get; set; } = "single_choice";

        [JsonProperty("prompt")]
        public string Prompt { get; set; } = string.Empty;

        [JsonProperty("required")]
        public bool Required { get; set; } = true;

        [JsonProperty("options")]
        public APIPollOption[] Options { get; set; } = Array.Empty<APIPollOption>();

        [JsonProperty("min")]
        public int Min { get; set; } = 1;

        [JsonProperty("max")]
        public int Max { get; set; } = 5;

        [JsonProperty("min_label")]
        public string MinLabel { get; set; }

        [JsonProperty("max_label")]
        public string MaxLabel { get; set; }

        [JsonProperty("min_select")]
        public int MinSelect { get; set; } = 1;

        [JsonProperty("max_select")]
        public int MaxSelect { get; set; } = 3;

        [JsonProperty("labels")]
        public string[] Labels { get; set; }

        [JsonProperty("yes_label")]
        public string YesLabel { get; set; } = "Yes";

        [JsonProperty("no_label")]
        public string NoLabel { get; set; } = "No";

        [JsonProperty("placeholder")]
        public string Placeholder { get; set; }

        [JsonProperty("max_length")]
        public int MaxLength { get; set; } = 400;
    }

    public class APIPollOption
    {
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;

        [JsonProperty("label")]
        public string Label { get; set; } = string.Empty;

        [JsonProperty("icon")]
        public string Icon { get; set; }

        [JsonProperty("color")]
        public string Color { get; set; }
    }

    public class APIPollSubmitResponse
    {
        [JsonProperty("ok")]
        public bool Ok { get; set; }

        [JsonProperty("already_answered")]
        public bool AlreadyAnswered { get; set; }

        [JsonProperty("poll_id")]
        public int PollId { get; set; }

        [JsonProperty("points_awarded")]
        public int PointsAwarded { get; set; }

        [JsonProperty("balance")]
        public int Balance { get; set; }

        [JsonProperty("ledger_id")]
        public int LedgerId { get; set; }
    }
}
