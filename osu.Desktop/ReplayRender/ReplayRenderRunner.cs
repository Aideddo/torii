#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using osu.Framework.Logging;
using osu.Game.Overlays.ReplayRender;

namespace osu.Desktop.ReplayRender
{
    public static class ReplayRenderRunner
    {
        public static int RunJobFile(string jobFilePath)
        {
            string jobJson = File.ReadAllText(jobFilePath);
            var jobOptions = JsonSerializer.Deserialize<RenderJobOptions>(jobJson)
                ?? throw new InvalidOperationException("Invalid render job JSON.");
            return Run(jobOptions);
        }

        public static int Run(RenderJobOptions options)
        {
            Logger.Level = LogLevel.Verbose;
            Console.WriteLine("[PROGRESS] 1.0|Initializing Torii Replay Renderer...");

            using var host = new RenderGameHost(options);
            using var game = new ReplayRenderGame(options, host, (pct, msg) =>
            {
                Console.WriteLine($"[PROGRESS] {pct.ToString("F1", CultureInfo.InvariantCulture)}|{msg}");
            });

            try
            {
                host.RunRender(game);
            }
            catch (Exception ex)
            {
                Exception root = ex.GetBaseException();
                Console.Error.WriteLine($"[ERROR] {ex}");
                Console.Error.WriteLine($"[ERROR_SUMMARY] {root.GetType().FullName}: {root.Message}");
                Console.Error.Flush();
                return 1;
            }

            if (game.RenderException != null)
            {
                Exception root = game.RenderException.GetBaseException();
                Console.Error.WriteLine($"[ERROR] {game.RenderException}");
                Console.Error.WriteLine($"[ERROR_SUMMARY] {root.GetType().FullName}: {root.Message}");
                Console.Error.Flush();
                return 1;
            }

            Console.WriteLine("[PROGRESS] 100.0|Done");
            Console.WriteLine($"[OUTPUT] {Path.GetFullPath(options.OutputPath)}");
            return 0;
        }
    }
}
