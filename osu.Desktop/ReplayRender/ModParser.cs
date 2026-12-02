#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using osu.Game.Extensions;
using osu.Game.Online.API;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Scoring;

namespace osu.Desktop.ReplayRender
{
    /// <summary>
    /// Parses Torii mods (including Torii-exclusive mods AM, HS, PA and all
    /// per-mod settings across all rulesets) from CLI specs or JSON.
    /// </summary>
    public static class ModParser
    {
        public static Mod[] ParseMods(Ruleset ruleset, string[]? modSpecs, string? modsJson, bool ensureAutoplay)
        {
            var result = new List<Mod>();

            if (!string.IsNullOrWhiteSpace(modsJson))
            {
                var apiMods = JsonConvert.DeserializeObject<APIMod[]>(modsJson);
                if (apiMods != null)
                {
                    foreach (var apiMod in apiMods)
                    {
                        var mod = apiMod.ToMod(ruleset);
                        if (mod is UnknownMod)
                            throw new InvalidOperationException($"Unknown mod '{apiMod.Acronym}' for ruleset '{ruleset.ShortName}'.");
                        result.Add(mod);
                    }
                }
            }

            if (modSpecs != null)
            {
                foreach (string rawSpec in modSpecs)
                {
                    if (string.IsNullOrWhiteSpace(rawSpec))
                        continue;

                    if (!rawSpec.Contains(':') && rawSpec.Contains(','))
                    {
                        foreach (string part in rawSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            result.Add(parseSingleMod(ruleset, part));
                    }
                    else
                    {
                        result.Add(parseSingleMod(ruleset, rawSpec.Trim()));
                    }
                }
            }

            if (ensureAutoplay && !result.Any(m => m is ModAutoplay))
            {
                var autoplay = ruleset.CreateMod<ModAutoplay>();
                if (autoplay != null)
                    result.Insert(0, autoplay);
            }

            return result.ToArray();
        }

        private static Mod parseSingleMod(Ruleset ruleset, string spec)
        {
            int colon = spec.IndexOf(':');
            string acronym = (colon >= 0 ? spec[..colon] : spec).Trim().ToUpperInvariant();
            string? settingsPart = colon >= 0 ? spec[(colon + 1)..] : null;

            var apiMod = new APIMod { Acronym = acronym };

            if (!string.IsNullOrWhiteSpace(settingsPart))
            {
                foreach (string kv in settingsPart.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int eq = kv.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = kv[..eq].Trim().ToSnakeCase();
                    string valStr = kv[(eq + 1)..].Trim();

                    apiMod.Settings[key] = parseSettingValue(valStr);
                }
            }

            var mod = apiMod.ToMod(ruleset);
            if (mod is UnknownMod)
                throw new InvalidOperationException($"Unknown mod '{acronym}' for ruleset '{ruleset.ShortName}'.");

            return mod;
        }

        private static object parseSettingValue(string raw)
        {
            if (bool.TryParse(raw, out bool b))
                return b;

            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i))
                return i;

            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                return d;

            return raw;
        }
    }
}
