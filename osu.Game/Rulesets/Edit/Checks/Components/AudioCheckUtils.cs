// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.IO;
using System.Linq;
using osu.Framework.Audio;
using osu.Game.Beatmaps;
using osu.Game.Extensions;
using osu.Game.Utils;

namespace osu.Game.Rulesets.Edit.Checks.Components
{
    public static class AudioCheckUtils
    {
        public static bool HasAudioExtension(string filename) => SupportedExtensions.AUDIO_EXTENSIONS.Contains(Path.GetExtension(filename).ToLowerInvariant());

        /// <summary>
        /// Gets the audio format (<see cref="AudioFormat"/>) from a stream using <c>torii_audio</c>.
        /// </summary>
        /// <param name="data">The audio file stream.</param>
        /// <returns>The <see cref="AudioFormat"/> of the audio, or <see cref="AudioFormat.Unknown"/> if detection fails.</returns>
        public static AudioFormat GetAudioFormat(Stream data)
        {
            if (data.Length <= 0)
                return AudioFormat.Unknown;

            return AudioInspector.GetFormat(data);
        }

        /// <summary>
        /// Gets the audio format for a specific file in a beatmapset.
        /// </summary>
        /// <param name="context">The beatmap verifier context.</param>
        /// <param name="filename">The filename to check.</param>
        /// <returns>The <see cref="AudioFormat"/> of the audio file, or <see cref="AudioFormat.Unknown"/> if detection fails.</returns>
        public static AudioFormat GetAudioFormatFromFile(BeatmapVerifierContext context, string filename)
        {
            var beatmapSet = context.CurrentDifficulty.Playable.BeatmapInfo.BeatmapSet;
            var audioFile = beatmapSet?.GetFile(filename);

            if (beatmapSet == null || audioFile == null)
                return AudioFormat.Unknown;

            using (Stream data = context.CurrentDifficulty.Working.GetStream(audioFile.File.GetStoragePath()))
                return GetAudioFormat(data);
        }
    }
}
