#nullable enable

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Logging;

namespace osu.Desktop.ReplayRender
{
    /// <summary>
    /// Deterministic offline audio mixer for torii_audio / osu.Framework.
    /// Decodes the beatmap music track and every triggered hitsound/sample into 48kHz stereo float32 PCM,
    /// drives gameplay time from <see cref="DeterministicClock"/> instead of wall-clock/WASAPI threads,
    /// and writes sample-accurate audio locked 1:1 to rendered video frames.
    /// </summary>
    public sealed class OfflineAudioCapture : IDisposable
    {
        public const int SampleRate = 48000;
        public const int Channels = 2;
        public const int BytesPerSampleFrame = Channels * sizeof(float);

        private readonly AudioManager audioManager;
        private readonly string ffmpegExecutable;
        private readonly FileStream pcmStream;
        private readonly BufferedStream bufferedPcm;

        private readonly ConcurrentDictionary<string, float[]> decodedSampleCache = new ConcurrentDictionary<string, float[]>(StringComparer.Ordinal);
        private readonly object mixerLock = new object();
        private readonly List<ActiveVoice> activeVoices = new List<ActiveVoice>();

        private float[] trackSamples = Array.Empty<float>();
        private double bakedTrackTempo = 1.0;
        private double rawTrackLengthMs;
        private DeterministicOfflineTrack? attachedTrack;
        private double? lastMixedTrackSamplePos;
        private bool trackWasRunningLastFrame;

        private bool attached;
        private long totalSampleFramesPulled;
        private long samplePlayCount;
        private long sampleDropCount;
        private float[] mixScratch = new float[SampleRate * Channels];
        private byte[] byteScratch = new byte[SampleRate * BytesPerSampleFrame];

        public string PcmFilePath { get; }
        public bool IsAttached => attached;
        public bool Capturing { get; set; } = true;

        public void ClearVoices()
        {
            lock (mixerLock)
                activeVoices.Clear();
        }

        private sealed class ActiveVoice
        {
            public int ChannelId;
            public float[] Samples = Array.Empty<float>();
            public double SamplePos;
            public double Frequency = 1.0;
            public float Volume = 1.0f;
            public float Balance;
            public bool Looping;
        }

        public OfflineAudioCapture(AudioManager audioManager, string pcmFilePath, string ffmpegExecutable)
        {
            this.audioManager = audioManager;
            this.ffmpegExecutable = ffmpegExecutable;
            PcmFilePath = pcmFilePath;

            Directory.CreateDirectory(Path.GetDirectoryName(pcmFilePath)!);
            pcmStream = new FileStream(pcmFilePath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
            bufferedPcm = new BufferedStream(pcmStream, 65536);
        }

        public bool Attach()
        {
            if (attached)
                return true;

            AudioManager.OfflineSamplePlayHandler = onSamplePlay;
            AudioManager.OfflineSampleStopHandler = onSampleStop;
            AudioManager.OfflineSampleUpdateHandler = onSampleUpdate;
            AudioManager.OfflineSampleIsPlayingHandler = isSamplePlaying;
            attached = true;

            Logger.Log($"[ReplayRenderer] Deterministic offline torii_audio capture attached ({SampleRate}Hz stereo float32)");
            return true;
        }

        public DeterministicOfflineTrack CreateTrack(Stream? audioStream, string name, DeterministicClock simClock, double fallbackLengthMs, double initialTempo = 1.0)
        {
            byte[]? rawBytes = null;
            if (audioStream != null)
            {
                using var ms = new MemoryStream();
                if (audioStream.CanSeek)
                    audioStream.Position = 0;
                audioStream.CopyTo(ms);
                rawBytes = ms.ToArray();
            }

            if (rawBytes != null && rawBytes.Length > 0)
            {
                bakedTrackTempo = Math.Abs(initialTempo - 1.0) > 0.005 ? Math.Clamp(initialTempo, 0.25, 4.0) : 1.0;
                float[]? stretched = (Math.Abs(bakedTrackTempo - 1.0) <= 0.005 ? tryDecodeWavFast(rawBytes) : null)
                    ?? decodeToFloat48kStereo(rawBytes, bakedTrackTempo);
                if (stretched != null && stretched.Length >= Channels)
                {
                    trackSamples = stretched;
                    double stretchedMs = (stretched.Length / (double)Channels) / SampleRate * 1000.0;
                    rawTrackLengthMs = Math.Max(stretchedMs * bakedTrackTempo, Math.Max(1000.0, fallbackLengthMs));
                    Logger.Log($"[ReplayRenderer] Decoded beatmap track '{name}': {trackSamples.Length / Channels} frames ({rawTrackLengthMs:F0}ms, tempo={bakedTrackTempo:F3})");
                }
                else
                {
                    bakedTrackTempo = 1.0;
                    trackSamples = Array.Empty<float>();
                    rawTrackLengthMs = Math.Max(1000.0, fallbackLengthMs);
                    Logger.Log($"[ReplayRenderer] Beatmap track '{name}' decoded 0 frames (streamBytes={rawBytes?.Length ?? 0})", LoggingTarget.Runtime, LogLevel.Important);
                }
            }
            else
            {
                bakedTrackTempo = 1.0;
                trackSamples = Array.Empty<float>();
                rawTrackLengthMs = Math.Max(1000.0, fallbackLengthMs);
                Logger.Log($"[ReplayRenderer] Beatmap track '{name}' decoded 0 frames (streamBytes={rawBytes?.Length ?? 0})", LoggingTarget.Runtime, LogLevel.Important);
            }

            attachedTrack = new DeterministicOfflineTrack(this, name, simClock, rawTrackLengthMs);
            return attachedTrack;
        }

        public void PullToTime(double capturedDurationSeconds)
        {
            if (!attached)
                return;

            long targetSampleFrames = (long)Math.Round(capturedDurationSeconds * SampleRate);
            int framesToPull = (int)Math.Max(0, targetSampleFrames - totalSampleFramesPulled);
            if (framesToPull == 0)
                return;

            int totalFloats = framesToPull * Channels;
            if (mixScratch.Length < totalFloats)
                mixScratch = new float[totalFloats];
            Array.Clear(mixScratch, 0, totalFloats);

            mixTrackSegment(framesToPull);
            mixActiveVoices(framesToPull);

            int bytesToPull = framesToPull * BytesPerSampleFrame;
            if (byteScratch.Length < bytesToPull)
                byteScratch = new byte[bytesToPull];

            // Soft clip safety guard against simultaneous multi-sample overdrive while staying bit-transparent below 0.98
            for (int i = 0; i < totalFloats; i++)
            {
                float s = mixScratch[i];
                if (s > 0.98f)
                    s = 0.98f + 0.02f * MathF.Tanh((s - 0.98f) * 5.0f);
                else if (s < -0.98f)
                    s = -0.98f + 0.02f * MathF.Tanh((s + 0.98f) * 5.0f);
                mixScratch[i] = s;
            }

            MemoryMarshal.AsBytes(mixScratch.AsSpan(0, totalFloats)).CopyTo(byteScratch.AsSpan(0, bytesToPull));
            bufferedPcm.Write(byteScratch, 0, bytesToPull);
            totalSampleFramesPulled += framesToPull;
        }

        private void mixTrackSegment(int framesToPull)
        {
            DeterministicOfflineTrack? track = attachedTrack;
            if (track == null || trackSamples.Length < Channels)
                return;

            if (!track.IsRunning)
            {
                trackWasRunningLastFrame = false;
                lastMixedTrackSamplePos = null;
                return;
            }

            double trackTimeMs = track.CurrentTime;
            if (trackTimeMs < 0 || trackTimeMs >= track.Length)
            {
                trackWasRunningLastFrame = true;
                lastMixedTrackSamplePos = null;
                return;
            }

            double endSamplePos = (trackTimeMs / 1000.0 / bakedTrackTempo) * SampleRate;
            double rateAdvance = (track.AggregateFrequency.Value * track.AggregateTempo.Value / bakedTrackTempo);

            double startSamplePos = trackWasRunningLastFrame && lastMixedTrackSamplePos.HasValue
                ? lastMixedTrackSamplePos.Value
                : Math.Max(0.0, endSamplePos - framesToPull * rateAdvance);

            double step = (endSamplePos - startSamplePos) / framesToPull;
            if (step < -SampleRate * 0.25 || step > SampleRate * 0.25)
                startSamplePos = Math.Max(0.0, endSamplePos - framesToPull * Math.Max(0.05, rateAdvance));

            step = (endSamplePos - startSamplePos) / framesToPull;
            double masterVol = audioManager?.Volume.Value ?? 1.0;
            double trackVol = audioManager?.VolumeTrack.Value ?? 1.0;
            float vol = (float)Math.Clamp(masterVol * trackVol * track.AggregateVolume.Value, 0.0, 2.0);
            float bal = (float)Math.Clamp(track.AggregateBalance.Value, -1.0, 1.0);
            float gainL = vol * (bal > 0 ? 1.0f - bal : 1.0f);
            float gainR = vol * (bal < 0 ? 1.0f + bal : 1.0f);

            int maxFrameIndex = (trackSamples.Length / Channels) - 2;
            if (maxFrameIndex >= 0 && vol > 0.0001f)
            {
                double pos = startSamplePos;
                for (int i = 0; i < framesToPull; i++, pos += step)
                {
                    if (pos < 0 || pos > maxFrameIndex)
                        continue;

                    int idx0 = (int)pos;
                    float frac = (float)(pos - idx0);
                    int base0 = idx0 * 2;

                    float l = trackSamples[base0] + (trackSamples[base0 + 2] - trackSamples[base0]) * frac;
                    float r = trackSamples[base0 + 1] + (trackSamples[base0 + 3] - trackSamples[base0 + 1]) * frac;

                    mixScratch[i * 2] += l * gainL;
                    mixScratch[i * 2 + 1] += r * gainR;
                }
            }

            trackWasRunningLastFrame = true;
            lastMixedTrackSamplePos = endSamplePos;
        }

        private void mixActiveVoices(int framesToPull)
        {
            lock (mixerLock)
            {
                if (activeVoices.Count == 0)
                    return;

                float sampleScale = (float)Math.Clamp((audioManager?.Volume.Value ?? 1.0) * (audioManager?.VolumeSample.Value ?? 1.0), 0.0, 2.0);

                for (int v = activeVoices.Count - 1; v >= 0; v--)
                {
                    ActiveVoice voice = activeVoices[v];
                    int totalSourceFrames = voice.Samples.Length / Channels;
                    if (totalSourceFrames < 2)
                    {
                        activeVoices.RemoveAt(v);
                        continue;
                    }

                    float effVol = voice.Volume * sampleScale;
                    if (effVol <= 0.0001f)
                    {
                        if (!voice.Looping)
                            activeVoices.RemoveAt(v);
                        else
                        {
                            double silentStep = Math.Clamp(voice.Frequency, 0.05, 8.0);
                            voice.SamplePos = (voice.SamplePos + framesToPull * silentStep) % Math.Max(1, totalSourceFrames - 1);
                        }
                        continue;
                    }

                    float gainL = effVol * (voice.Balance > 0 ? 1.0f - voice.Balance : 1.0f);
                    float gainR = effVol * (voice.Balance < 0 ? 1.0f + voice.Balance : 1.0f);
                    double step = Math.Clamp(voice.Frequency, 0.05, 8.0);
                    double pos = voice.SamplePos;
                    bool finished = false;

                    for (int i = 0; i < framesToPull; i++, pos += step)
                    {
                        if (pos >= totalSourceFrames - 1)
                        {
                            if (voice.Looping)
                                pos %= Math.Max(1, totalSourceFrames - 1);
                            else
                            {
                                finished = true;
                                break;
                            }
                        }

                        int idx0 = (int)pos;
                        float frac = (float)(pos - idx0);
                        int base0 = idx0 * 2;

                        float l = voice.Samples[base0] + (voice.Samples[base0 + 2] - voice.Samples[base0]) * frac;
                        float r = voice.Samples[base0 + 1] + (voice.Samples[base0 + 3] - voice.Samples[base0 + 1]) * frac;

                        mixScratch[i * 2] += l * gainL;
                        mixScratch[i * 2 + 1] += r * gainR;
                    }

                    if (finished)
                        activeVoices.RemoveAt(v);
                    else
                        voice.SamplePos = pos;
                }
            }
        }

        private void onSamplePlay(int channelId, string name, byte[]? rawBytes, double volume, double balance, double frequency, bool looping)
        {
            if (!attached || !Capturing)
                return;

            if (!looping && volume <= 0.0001)
                return;

            if (rawBytes == null || rawBytes.Length < 4)
            {
                sampleDropCount++;
                return;
            }

            float[]? pcm = getOrDecodeSample(rawBytes);
            if (pcm == null || pcm.Length < Channels)
            {
                sampleDropCount++;
                return;
            }

            samplePlayCount++;

            lock (mixerLock)
            {
                for (int i = activeVoices.Count - 1; i >= 0; i--)
                {
                    if (activeVoices[i].ChannelId == channelId)
                        activeVoices.RemoveAt(i);
                }

                if (activeVoices.Count >= 128)
                    activeVoices.RemoveAt(0);

                activeVoices.Add(new ActiveVoice
                {
                    ChannelId = channelId,
                    Samples = pcm,
                    SamplePos = 0,
                    Frequency = Math.Clamp(frequency, 0.05, 8.0),
                    Volume = (float)Math.Clamp(volume, 0.0, 2.0),
                    Balance = (float)Math.Clamp(balance, -1.0, 1.0),
                    Looping = looping,
                });
            }
        }

        private void onSampleUpdate(int channelId, double volume, double balance, double frequency, bool looping)
        {
            if (!attached)
                return;

            lock (mixerLock)
            {
                for (int i = 0; i < activeVoices.Count; i++)
                {
                    if (activeVoices[i].ChannelId == channelId)
                    {
                        activeVoices[i].Volume = (float)Math.Clamp(volume, 0.0, 2.0);
                        activeVoices[i].Balance = (float)Math.Clamp(balance, -1.0, 1.0);
                        activeVoices[i].Frequency = Math.Clamp(frequency, 0.05, 8.0);
                        activeVoices[i].Looping = looping;
                        break;
                    }
                }
            }
        }

        private bool isSamplePlaying(int channelId)
        {
            lock (mixerLock)
            {
                for (int i = 0; i < activeVoices.Count; i++)
                {
                    if (activeVoices[i].ChannelId == channelId)
                        return true;
                }
            }

            return false;
        }

        private void onSampleStop(int channelId)
        {
            lock (mixerLock)
            {
                for (int i = activeVoices.Count - 1; i >= 0; i--)
                {
                    if (activeVoices[i].ChannelId == channelId)
                        activeVoices.RemoveAt(i);
                }
            }
        }

        private float[]? getOrDecodeSample(byte[] rawBytes)
        {
            string key = Convert.ToHexString(SHA256.HashData(rawBytes));
            if (decodedSampleCache.TryGetValue(key, out float[]? cached))
                return cached;

            float[]? decoded = tryDecodeWavFast(rawBytes) ?? decodeToFloat48kStereo(rawBytes, 1.0);
            if (decoded != null)
                decodedSampleCache.TryAdd(key, decoded);
            return decoded;
        }

        private static float[]? tryDecodeWavFast(byte[] data)
        {
            if (data.Length < 44 || data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F' ||
                data[8] != 'W' || data[9] != 'A' || data[10] != 'V' || data[11] != 'E')
                return null;

            int pos = 12;
            ushort formatTag = 0;
            ushort channels = 0;
            int sampleRate = 0;
            ushort bitsPerSample = 0;
            int dataOffset = -1;
            int dataSize = 0;

            while (pos + 8 <= data.Length)
            {
                uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
                int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4, 4));
                int payloadOffset = pos + 8;
                if (chunkSize < 0 || payloadOffset + chunkSize > data.Length)
                    break;

                if (chunkId == 0x20746D66 && chunkSize >= 16) // "fmt "
                {
                    formatTag = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payloadOffset, 2));
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payloadOffset + 2, 2));
                    sampleRate = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(payloadOffset + 4, 4));
                    bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payloadOffset + 14, 2));
                }
                else if (chunkId == 0x61746164) // "data"
                {
                    dataOffset = payloadOffset;
                    dataSize = chunkSize;
                    break;
                }

                pos = payloadOffset + chunkSize + (chunkSize & 1);
            }

            bool validFormat = (formatTag == 1 && (bitsPerSample == 8 || bitsPerSample == 16 || bitsPerSample == 24 || bitsPerSample == 32))
                || (formatTag == 3 && bitsPerSample == 32);
            if (dataOffset < 0 || !validFormat || (channels != 1 && channels != 2) || sampleRate <= 0)
                return null;

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0)
                return null;

            int srcFrames = dataSize / (channels * bytesPerSample);
            if (srcFrames <= 0)
                return Array.Empty<float>();

            float[] srcStereo = new float[srcFrames * 2];
            ReadOnlySpan<byte> pcm = data.AsSpan(dataOffset, srcFrames * channels * bytesPerSample);

            for (int f = 0; f < srcFrames; f++)
            {
                float l = readPcmSample(pcm, (f * channels) * bytesPerSample, formatTag, bitsPerSample);
                float r = channels == 2
                    ? readPcmSample(pcm, (f * channels + 1) * bytesPerSample, formatTag, bitsPerSample)
                    : l;
                srcStereo[f * 2] = l;
                srcStereo[f * 2 + 1] = r;
            }

            if (sampleRate == SampleRate)
                return srcStereo;

            int dstFrames = Math.Max(1, (int)Math.Round(srcFrames * (SampleRate / (double)sampleRate)));
            float[] dst = new float[dstFrames * 2];
            double ratio = sampleRate / (double)SampleRate;
            for (int i = 0; i < dstFrames; i++)
            {
                double srcPos = i * ratio;
                int idx0 = Math.Min(srcFrames - 1, (int)srcPos);
                int idx1 = Math.Min(srcFrames - 1, idx0 + 1);
                float frac = (float)(srcPos - idx0);
                dst[i * 2] = srcStereo[idx0 * 2] + (srcStereo[idx1 * 2] - srcStereo[idx0 * 2]) * frac;
                dst[i * 2 + 1] = srcStereo[idx0 * 2 + 1] + (srcStereo[idx1 * 2 + 1] - srcStereo[idx0 * 2 + 1]) * frac;
            }
            return dst;
        }

        private static float readPcmSample(ReadOnlySpan<byte> span, int offset, ushort formatTag, ushort bitsPerSample)
        {
            if (formatTag == 3 && bitsPerSample == 32)
                return BitConverter.ToSingle(span.Slice(offset, 4));
            if (formatTag == 1 && bitsPerSample == 16)
                return BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset, 2)) / 32768.0f;
            if (formatTag == 1 && bitsPerSample == 8)
                return (span[offset] - 128) / 128.0f;
            if (formatTag == 1 && bitsPerSample == 24)
            {
                int v = span[offset] | (span[offset + 1] << 8) | ((sbyte)span[offset + 2] << 16);
                return v / 8388608.0f;
            }
            if (formatTag == 1 && bitsPerSample == 32)
                return BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4)) / 2147483648.0f;
            return 0f;
        }

        private float[]? decodeToFloat48kStereo(byte[] rawBytes, double tempo)
        {
            if (string.IsNullOrWhiteSpace(ffmpegExecutable))
                return null;

            string filterArgs = Math.Abs(tempo - 1.0) > 0.005
                ? $"-af \"{buildAtempoFilterChain(tempo)}\" "
                : string.Empty;

            bool useTempFile = rawBytes.Length > 64 * 1024;
            string? tempIn = useTempFile
                ? Path.Combine(Path.GetDirectoryName(PcmFilePath)!, $"decode_{Guid.NewGuid():N}.bin")
                : null;

            try
            {
                if (tempIn != null)
                    File.WriteAllBytes(tempIn, rawBytes);

                string inputArg = tempIn != null ? $"\"{tempIn}\"" : "pipe:0";
                int timeoutMs = tempIn != null ? 60000 : 15000;

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegExecutable,
                    Arguments = $"-hide_banner -loglevel error -y -i {inputArg} {filterArgs}-f f32le -ac {Channels} -ar {SampleRate} pipe:1",
                    UseShellExecute = false,
                    RedirectStandardInput = tempIn == null,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return null;

                using var outputMs = new MemoryStream();
                var readOutTask = proc.StandardOutput.BaseStream.CopyToAsync(outputMs);
                var readErrTask = proc.StandardError.ReadToEndAsync();

                if (tempIn == null)
                {
                    try
                    {
                        proc.StandardInput.BaseStream.Write(rawBytes, 0, rawBytes.Length);
                        proc.StandardInput.BaseStream.Close();
                    }
                    catch
                    {
                    }
                }

                readOutTask.Wait(timeoutMs);
                proc.WaitForExit(timeoutMs);
                _ = readErrTask;

                byte[] outBytes = outputMs.ToArray();
                int sampleCount = outBytes.Length / sizeof(float);
                if (sampleCount < Channels)
                    return null;

                float[] floats = new float[sampleCount];
                Buffer.BlockCopy(outBytes, 0, floats, 0, sampleCount * sizeof(float));
                return floats;
            }
            catch (Exception ex)
            {
                Logger.Log($"[ReplayRenderer] Audio decode failed via '{ffmpegExecutable}': {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
                return null;
            }
            finally
            {
                if (tempIn != null)
                {
                    try { File.Delete(tempIn); } catch { }
                }
            }
        }

        private static string buildAtempoFilterChain(double tempo)
        {
            double remaining = Math.Clamp(tempo, 0.25, 4.0);
            var parts = new List<string>();
            while (remaining < 0.5)
            {
                parts.Add("atempo=0.5");
                remaining /= 0.5;
            }
            while (remaining > 2.0)
            {
                parts.Add("atempo=2.0");
                remaining /= 2.0;
            }
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"atempo={remaining:F4}"));
            return string.Join(",", parts);
        }

        internal ChannelAmplitudes ComputeAmplitudesAt(double trackTimeMs)
        {
            if (trackSamples.Length < Channels || trackTimeMs < 0)
                return ChannelAmplitudes.Empty;

            int frameIdx = Math.Clamp((int)((trackTimeMs / 1000.0 / bakedTrackTempo) * SampleRate), 0, (trackSamples.Length / Channels) - 1);
            int window = Math.Min(512, (trackSamples.Length / Channels) - frameIdx);
            if (window <= 0)
                return ChannelAmplitudes.Empty;

            float peakL = 0f;
            float peakR = 0f;
            for (int i = 0; i < window; i++)
            {
                int idx = (frameIdx + i) * 2;
                float l = MathF.Abs(trackSamples[idx]);
                float r = MathF.Abs(trackSamples[idx + 1]);
                if (l > peakL) peakL = l;
                if (r > peakR) peakR = r;
            }

            return new ChannelAmplitudes(peakL, peakR);
        }

        public void FlushAudio()
        {
            bufferedPcm.Flush();
            pcmStream.Flush();
            Logger.Log($"[ReplayRenderer] Offline audio captured {totalSampleFramesPulled} frames (trackFrames={trackSamples.Length / Channels}, {decodedSampleCache.Count} unique samples, {samplePlayCount} triggers, {sampleDropCount} dropped)");
        }

        public void Dispose()
        {
            if (attached)
            {
                AudioManager.OfflineSamplePlayHandler = null;
                AudioManager.OfflineSampleStopHandler = null;
                AudioManager.OfflineSampleUpdateHandler = null;
                AudioManager.OfflineSampleIsPlayingHandler = null;
                attached = false;
            }

            try
            {
                bufferedPcm.Flush();
                bufferedPcm.Dispose();
                pcmStream.Dispose();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Deterministic <see cref="Track"/> implementation locked directly to <see cref="DeterministicClock"/>,
    /// eliminating wall-clock / hardware thread drift when GPU rendering faster or slower than real-time.
    /// </summary>
    public sealed class DeterministicOfflineTrack : Track
    {
        private readonly OfflineAudioCapture owner;
        private readonly DeterministicClock simClock;
        private double seekPositionMs;
        private double simAnchorMs;
        private bool isRunning;

        public override bool IsDummyDevice => false;
        public override bool IsLoaded => true;

        public DeterministicOfflineTrack(OfflineAudioCapture owner, string name, DeterministicClock simClock, double lengthMs)
            : base(name)
        {
            this.owner = owner;
            this.simClock = simClock;
            Length = Math.Max(1000.0, lengthMs);
        }

        public override double CurrentTime
        {
            get
            {
                if (!isRunning)
                    return seekPositionMs;

                double elapsed = (simClock.CurrentTime - simAnchorMs) * Rate;
                return Math.Min(Length, seekPositionMs + elapsed);
            }
        }

        public override bool IsRunning => isRunning;

        public override bool Seek(double seek)
        {
            double clamped = Math.Clamp(seek, 0, Length);
            bool success = Math.Abs(clamped - seek) < 0.001;
            seekPositionMs = clamped;
            simAnchorMs = simClock.CurrentTime;
            return success;
        }

        public override System.Threading.Tasks.Task<bool> SeekAsync(double seek) => System.Threading.Tasks.Task.FromResult(Seek(seek));

        public override void Start()
        {
            if (Length <= 0 || CurrentTime >= Length)
                return;

            seekPositionMs = CurrentTime;
            simAnchorMs = simClock.CurrentTime;
            isRunning = true;
        }

        public override System.Threading.Tasks.Task StartAsync()
        {
            Start();
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public override void Stop()
        {
            if (isRunning)
            {
                seekPositionMs = CurrentTime;
                simAnchorMs = simClock.CurrentTime;
                isRunning = false;
            }
        }

        public override System.Threading.Tasks.Task StopAsync()
        {
            Stop();
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public override void Reset()
        {
            Stop();
            seekPositionMs = 0;
            simAnchorMs = simClock.CurrentTime;
            base.Reset();
        }

        protected override void UpdateState()
        {
            base.UpdateState();
            if (isRunning && CurrentTime >= Length)
            {
                if (Looping)
                {
                    seekPositionMs = RestartPoint;
                    simAnchorMs = simClock.CurrentTime;
                }
                else
                {
                    Stop();
                    RaiseCompleted();
                }
            }
        }

        public override ChannelAmplitudes CurrentAmplitudes => isRunning ? owner.ComputeAmplitudesAt(CurrentTime) : ChannelAmplitudes.Empty;
    }
}
