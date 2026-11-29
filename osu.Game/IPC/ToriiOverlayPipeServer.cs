// Copyright (c) Torii contributors. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace osu.Game.IPC
{
    /// <summary>Versioned, same-user, read-only transport. No TCP listener or game commands.</summary>
    public sealed class ToriiOverlayPipeServer : IDisposable
    {
        public const int MaximumResponseBytes = 16 * 1024 * 1024;

        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private readonly Task worker;
        private int disposed;

        public ToriiOverlayPipeServer(string pipeName, Func<string, string?, CancellationToken, Task<string>> read, Action<Exception> logError)
        {
            worker = Task.Run(async () =>
            {
                while (!cancellation.IsCancellationRequested)
                {
                    try
                    {
                        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await pipe.WaitForConnectionAsync(cancellation.Token).ConfigureAwait(false);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(3));

                        byte[] header = new byte[4];
                        await pipe.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                        if (size <= 0 || size > 4096)
                            continue;

                        byte[] bytes = new byte[size];
                        await pipe.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
                        using var request = JsonDocument.Parse(bytes);
                        var root = request.RootElement;
                        if (!root.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out int version) || version != 1)
                            continue;
                        if (!root.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String)
                            continue;
                        string? hash = root.TryGetProperty("hash", out var hashValue) && hashValue.ValueKind == JsonValueKind.String ? hashValue.GetString() : null;
                        string action = command.GetString()!;
                        if (action != "snapshot" && action != "beatmap")
                            continue;

                        string response = await read(action, hash, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                        byte[] payload = Encoding.UTF8.GetBytes(response);
                        if (payload.Length > MaximumResponseBytes)
                            throw new InvalidDataException("Overlay response exceeds the size limit.");
                        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                        await pipe.WriteAsync(header, timeout.Token).ConfigureAwait(false);
                        await pipe.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
                        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
                        await Task.Delay(100).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (ex is IOException || ex is OperationCanceledException || ex is JsonException || ex is InvalidOperationException)
                    {
                        logError(ex);
                        await Task.Delay(100).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logError(ex);
                        // A permissions/listener failure must not spin in the background.
                        break;
                    }
                }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            cancellation.Cancel();
            _ = worker.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
        }
    }
}
