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
        private const int max_server_instances = 4;

        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private readonly SemaphoreSlim concurrency = new SemaphoreSlim(max_server_instances, max_server_instances);
        private readonly Task worker;
        private int disposed;

        public ToriiOverlayPipeServer(string pipeName, Func<string, string?, CancellationToken, Task<string>> read, Action<Exception> logError)
        {
            worker = Task.Run(async () =>
            {
                while (!cancellation.IsCancellationRequested)
                {
                    await concurrency.WaitAsync(cancellation.Token).ConfigureAwait(false);
                    NamedPipeServerStream? pipe = null;

                    try
                    {
                        pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, max_server_instances,
                            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await pipe.WaitForConnectionAsync(cancellation.Token).ConfigureAwait(false);

                        var connectedPipe = pipe;
                        pipe = null;
                        _ = Task.Run(() => handleClientAsync(connectedPipe, read, logError));
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        pipe?.Dispose();
                        concurrency.Release();
                        break;
                    }
                    catch (Exception ex) when (ex is IOException || ex is OperationCanceledException || ex is InvalidOperationException)
                    {
                        pipe?.Dispose();
                        concurrency.Release();
                        logError(ex);
                        try
                        {
                            await Task.Delay(100, cancellation.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        pipe?.Dispose();
                        concurrency.Release();
                        logError(ex);
                        // A permissions/listener failure must not spin in the background.
                        break;
                    }
                }
            });
        }

        private async Task handleClientAsync(NamedPipeServerStream pipe, Func<string, string?, CancellationToken, Task<string>> read, Action<Exception> logError)
        {
            try
            {
                using (pipe)
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));

                    byte[] header = new byte[4];
                    await pipe.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                    int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (size <= 0 || size > 4096)
                        return;

                    byte[] bytes = new byte[size];
                    await pipe.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
                    using var request = JsonDocument.Parse(bytes);
                    var root = request.RootElement;
                    if (!root.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out int version) || version != 1)
                        return;
                    if (!root.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String)
                        return;
                    string? hash = root.TryGetProperty("hash", out var hashValue) && hashValue.ValueKind == JsonValueKind.String ? hashValue.GetString() : null;
                    string action = command.GetString()!;
                    if (action != "snapshot" && action != "beatmap")
                        return;

                    string response = await read(action, hash, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                    byte[] payload = Encoding.UTF8.GetBytes(response);
                    if (payload.Length > MaximumResponseBytes)
                        throw new InvalidDataException("Overlay response exceeds the size limit.");
                    BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                    await pipe.WriteAsync(header, timeout.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException || ex is OperationCanceledException || ex is JsonException || ex is InvalidOperationException)
            {
                logError(ex);
            }
            finally
            {
                concurrency.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            cancellation.Cancel();
            _ = worker.ContinueWith(_ =>
            {
                cancellation.Dispose();
                concurrency.Dispose();
            }, TaskScheduler.Default);
        }
    }
}
