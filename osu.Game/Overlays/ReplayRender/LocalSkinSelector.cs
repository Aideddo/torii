// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Localisation;
using osu.Game.Database;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Skinning;

namespace osu.Game.Overlays.ReplayRender
{
    /// <summary>
    /// Local skin dropdown for Torii's built-in MP4 renderer backed directly by <see cref="SkinManager"/>.
    /// Lists built-in Torii skins and any user-imported skins (.osk), plus "current".
    /// </summary>
    public partial class LocalSkinSelector : FormDropdown<string>
    {
        [Resolved]
        private SkinManager skinManager { get; set; } = null!;

        private readonly Dictionary<string, SkinEntry> entries = new Dictionary<string, SkinEntry>(StringComparer.OrdinalIgnoreCase);
        private bool loaded;

        public LocalSkinSelector()
        {
            Caption = "Skin";
            HintText = "Pick any built-in or imported Torii skin.";
            AlwaysShowSearchBar = true;
            AllowNonContiguousMatching = true;

            entries["current"] = new SkinEntry("current", "Use active Torii skin", null, null);
            Items = new[] { "current" };
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            loaded = true;
        }

        public void Prime()
        {
            if (!loaded || skinManager == null)
                return;

            string previousKey = string.IsNullOrWhiteSpace(Current.Value) ? "current" : Current.Value;

            entries.Clear();
            var orderedKeys = new List<string>();

            var currentEntry = new SkinEntry("current", "Use active Torii skin", null, null);
            entries["current"] = currentEntry;
            orderedKeys.Add("current");

            foreach (var liveSkin in skinManager.GetAllUsableSkins())
            {
                liveSkin.PerformRead(info =>
                {
                    if (info.ID == SkinInfo.RANDOM_SKIN)
                        return;

                    string key = info.ID == SkinInfo.ARGON_SKIN ? "default"
                        : info.ID == SkinInfo.ARGON_PRO_SKIN ? "argon-pro"
                        : info.ID == SkinInfo.TRIANGLES_SKIN ? "triangles"
                        : info.ID == SkinInfo.CLASSIC_SKIN ? "classic"
                        : info.ID.ToString("D");

                    if (entries.ContainsKey(key))
                        return;

                    string name = string.IsNullOrWhiteSpace(info.Name) ? "Unnamed skin" : info.Name;
                    entries[key] = new SkinEntry(key, name, info.Creator, liveSkin);
                    orderedKeys.Add(key);
                });
            }

            Items = orderedKeys.ToArray();

            string targetKey = entries.ContainsKey(previousKey) ? previousKey : "current";
            Current.Value = targetKey;
        }

        public SkinEntry? ResolveSelectedEntry()
        {
            if (entries.TryGetValue(Current.Value ?? "current", out var selected))
                return selected;

            return entries.Values.FirstOrDefault();
        }

        protected override LocalisableString GenerateItemText(string item)
        {
            if (item != null && entries.TryGetValue(item, out var entry))
            {
                return string.IsNullOrWhiteSpace(entry.Author) || entry.Key == "current"
                    ? entry.Name
                    : $"{entry.Name} ({entry.Author})";
            }

            return item ?? string.Empty;
        }

        public sealed record SkinEntry(string Key, string Name, string? Author, Live<SkinInfo>? SkinInfo);
    }
}
