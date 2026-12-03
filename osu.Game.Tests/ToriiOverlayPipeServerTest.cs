// Copyright (c) Torii contributors. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.IPC;

namespace osu.Game.Tests.IO
{
    [TestFixture]
    public class ToriiOverlayPipeServerTest
    {
        [Test]
        public async Task TestReadOnlySnapshotAndBeatmapCommands()
        {
            string name = $"Torii.Overlay.Test.{Guid.NewGuid():N}";
            var errors = new ConcurrentQueue<Exception>();
            using var server = new ToriiOverlayPipeServer(name,
                (command, hash, _) => Task.FromResult($"{command}:{hash}"), errors.Enqueue);
            Assert.That(await request(name, "{\"schema\":1,\"command\":\"snapshot\"}"), Is.EqualTo("snapshot:"));
            Assert.That(await request(name, "{\"schema\":1,\"command\":\"beatmap\",\"hash\":\"selected\"}"), Is.EqualTo("beatmap:selected"));
            Assert.That(errors, Is.Empty);
        }

        [Test]
        public async Task TestConcurrentBurstRequestsSucceedQuickly()
        {
            string name = $"Torii.Overlay.Test.{Guid.NewGuid():N}";
            var errors = new ConcurrentQueue<Exception>();
            using var server = new ToriiOverlayPipeServer(name,
                (command, hash, _) => Task.FromResult($"{command}:{hash}"), errors.Enqueue);

            var tasks = new Task<string?>[8];
            for (int i = 0; i < tasks.Length; i++)
            {
                int idx = i;
                tasks[i] = request(name, $"{{\"schema\":1,\"command\":\"snapshot\",\"hash\":\"h{idx}\"}}");
            }

            string?[] results = await Task.WhenAll(tasks);
            for (int i = 0; i < results.Length; i++)
                Assert.That(results[i], Is.EqualTo($"snapshot:h{i}"));
            Assert.That(errors, Is.Empty);
        }

        [TestCase("{\"schema\":2,\"command\":\"snapshot\"}")]
        [TestCase("{\"schema\":1,\"command\":\"set-mods\"}")]
        [TestCase("{\"schema\":1,\"command\":\"read-file\",\"path\":\"secrets\"}")]
        public async Task TestUnsupportedRequestsNeverReachGame(string payload)
        {
            string name = $"Torii.Overlay.Test.{Guid.NewGuid():N}";
            int calls = 0;
            using var server = new ToriiOverlayPipeServer(name, (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult("unexpected");
            }, _ => { });
            Assert.That(await request(name, payload), Is.Null);
            Assert.That(calls, Is.Zero);
        }

        private static async Task<string?> request(string name, string payload)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token);
            byte[] body = Encoding.UTF8.GetBytes(payload);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
            await pipe.WriteAsync(header, timeout.Token);
            await pipe.WriteAsync(body, timeout.Token);
            int first = await pipe.ReadAsync(header.AsMemory(0, 1), timeout.Token);
            if (first == 0)
                return null;
            await pipe.ReadExactlyAsync(header.AsMemory(1), timeout.Token);
            byte[] result = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
            await pipe.ReadExactlyAsync(result, timeout.Token);
            return Encoding.UTF8.GetString(result);
        }
    }
}
