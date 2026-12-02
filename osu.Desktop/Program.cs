// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using osu.Desktop.LegacyIpc;
using osu.Desktop.ReplayRender;
using osu.Desktop.Windows;
using osu.Framework;
using osu.Framework.Development;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game;
using osu.Game.IPC;
using osu.Game.Tournament;
using osu.Game.VR;
using osu.Desktop.VR;
using SDL;
using Velopack;

namespace osu.Desktop
{
    public static class Program
    {
#if DEBUG
        private const string base_game_name = @"torii-development";
        private const string legacy_game_name = @"osu-development";
#else
        private const string base_game_name = @"torii";
        private const string legacy_game_name = @"osu-torii";
#endif

        private static string? resolvedGameName;

        private static string getAppDataRoot() =>
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        private static long getFileLength(string path)
        {
            try
            {
                return File.Exists(path) ? new FileInfo(path).Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static bool hasLegacyUserData(string folder) =>
            Directory.Exists(folder)
            && (File.Exists(Path.Combine(folder, "storage.ini"))
                || File.Exists(Path.Combine(folder, "client.realm"))
                || File.Exists(Path.Combine(folder, "torii.ini"))
                || File.Exists(Path.Combine(folder, "game.ini")));

        /// <summary>
        /// Keep existing users on their legacy storage directory (osu-torii / osu-development)
        /// whenever it holds existing data and the renamed directory does not yet hold real user data,
        /// avoiding risky cross-process Directory.Move calls during Velopack updates.
        /// </summary>
        private static string resolveEffectiveGameName()
        {
            if (resolvedGameName != null)
                return resolvedGameName;

            string root = getAppDataRoot();
            string defaultFolder = Path.Combine(root, base_game_name);
            string legacyFolder = Path.Combine(root, legacy_game_name);

            if (hasLegacyUserData(legacyFolder))
            {
                if (!Directory.Exists(defaultFolder))
                    return resolvedGameName = legacy_game_name;

                bool defaultHasCustomStorage = File.Exists(Path.Combine(defaultFolder, "storage.ini"));
                long defaultRealmBytes = getFileLength(Path.Combine(defaultFolder, "client.realm"));
                long legacyRealmBytes = getFileLength(Path.Combine(legacyFolder, "client.realm"));

                // Treat a newly created/empty 'torii' folder (or small initial realm) as unpopulated
                // when 'osu-torii' has real user data, so users affected by v2026.1129.0 recover automatically.
                if (!defaultHasCustomStorage && (defaultRealmBytes <= 512 * 1024 || legacyRealmBytes > defaultRealmBytes * 4))
                    return resolvedGameName = legacy_game_name;
            }

            return resolvedGameName = base_game_name;
        }

        /// <summary>
        /// Compute the path to the folder containing this install's storage,
        /// mirroring what osu.Framework's GameHost would produce
        /// (Roaming/{gameName} on Windows + macOS, LocalAppData/{gameName}
        /// elsewhere), with storage.ini's FullPath override honoured if the
        /// user pointed the game at an existing folder via the first-run wizard.
        /// Used by the pre-host SDL3 ini read to locate game.ini without
        /// spinning up the full game host.
        /// </summary>
        private static string resolveDefaultStorageFolder(string? gameName = null)
        {
            string defaultFolder = Path.Combine(getAppDataRoot(), gameName ?? resolveEffectiveGameName());

            string storageIni = Path.Combine(defaultFolder, "storage.ini");
            if (File.Exists(storageIni))
            {
                try
                {
                    foreach (string line in File.ReadAllLines(storageIni))
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("FullPath", StringComparison.OrdinalIgnoreCase))
                        {
                            int eq = trimmed.IndexOf('=');
                            if (eq > 0)
                            {
                                string custom = trimmed[(eq + 1)..].Trim();
                                if (!string.IsNullOrEmpty(custom) && Directory.Exists(custom))
                                    return custom;
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort - fall through to the default folder.
                }
            }

            return defaultFolder;
        }

        /// <summary>
        /// Read the persisted ForceSDL3 setting straight from the on-disk
        /// game.ini without spinning up OsuConfigManager. Used at the top of
        /// Main because FrameworkEnvironment.UseSDL3 is a one-shot
        /// static-readonly: by the time the host is alive the SDL2-vs-SDL3
        /// decision is already baked in. The only way to flip it is to set
        /// OSU_SDL3 BEFORE any framework code runs, so we peek the user's
        /// preference using just the file system.
        /// </summary>
        private static bool readForceSDL3FromIni(string storageFolder)
        {
            // torii escribe su config en torii.ini (el game.ini queda para el cliente oficial),
            // asi que miramos ese primero. caemos a game.ini para el primer arranque post-update,
            // antes de que corra la migracion que copia game.ini -> torii.ini.
            return readForceSDL3FromFile(Path.Combine(storageFolder, "torii.ini"))
                   ?? readForceSDL3FromFile(Path.Combine(storageFolder, "game.ini"))
                   ?? false;
        }

        private static bool? readForceSDL3FromFile(string iniPath)
        {
            if (!File.Exists(iniPath))
                return null;

            try
            {
                foreach (string rawLine in File.ReadAllLines(iniPath))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = line[..eq].Trim();
                    if (!string.Equals(key, "ForceSDL3", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string value = line[(eq + 1)..].Trim();
                    return value.Equals("1", StringComparison.Ordinal)
                           || value.Equals("True", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                // si no podemos leer el ini, que el siguiente fallback decida (peor caso: default).
            }

            // no encontramos la key en este archivo: que decida el fallback.
            return null;
        }

        private static FileStream? beginVulkanSessionRecovery(string storageFolder)
        {
            string frameworkIni = Path.Combine(storageFolder, "framework.ini");
            string markerPath = Path.Combine(storageFolder, ".torii-vulkan-session");
            FileStream? marker = null;

            if (!isVulkanConfigured(frameworkIni))
            {
                try
                {
                    File.Delete(markerPath);
                }
                catch
                {
                }

                return null;
            }

            try
            {
                Directory.CreateDirectory(storageFolder);

                // El lock evita que una segunda instancia confunda una sesion activa con un crash.
                marker = new FileStream(markerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);

                if (marker.Length > 0)
                {
                    resetRendererToAutomatic(frameworkIni);
                    finishVulkanSession(marker);
                    Logger.Log("[Torii] La sesion Vulkan anterior no cerro bien; renderer reseteado a Automatic.", LoggingTarget.Runtime, LogLevel.Important);
                    return null;
                }

                marker.WriteByte(1);
                marker.Flush(flushToDisk: true);
                return marker;
            }
            catch (IOException)
            {
                marker?.Dispose();
                // Otra instancia con Vulkan ya tiene el marcador abierto.
                return null;
            }
            catch (Exception ex)
            {
                marker?.Dispose();
                Logger.Log($"[Torii] No se pudo preparar la recuperacion de Vulkan: {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
                return null;
            }
        }

        private static string? readConfiguredRenderer(string frameworkIni)
        {
            if (!File.Exists(frameworkIni))
                return null;

            try
            {
                foreach (string rawLine in File.ReadAllLines(frameworkIni))
                {
                    string line = rawLine.Trim();
                    int eq = line.IndexOf('=');

                    if (eq <= 0 || !line[..eq].Trim().Equals("Renderer", StringComparison.OrdinalIgnoreCase))
                        continue;

                    return line[(eq + 1)..].Trim();
                }
            }
            catch
            {
            }

            return null;
        }

        private static bool isVulkanConfigured(string frameworkIni)
        {
            string? value = readConfiguredRenderer(frameworkIni);
            if (string.IsNullOrEmpty(value))
                return false;

            return value.Equals("Vulkan", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("Deferred_Vulkan", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("Direct3D11_DXVK", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("OpenGL_Zink", StringComparison.OrdinalIgnoreCase);
        }

        private static void resetRendererToAutomatic(string frameworkIni)
        {
            string[] lines = File.ReadAllLines(frameworkIni);
            bool found = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                int eq = line.IndexOf('=');

                if (eq <= 0 || !line[..eq].Trim().Equals("Renderer", StringComparison.OrdinalIgnoreCase))
                    continue;

                lines[i] = "Renderer = Automatic";
                found = true;
            }

            if (!found)
                lines = [.. lines, "Renderer = Automatic"];

            string temporaryPath = $"{frameworkIni}.{Environment.ProcessId}.tmp";

            try
            {
                File.WriteAllLines(temporaryPath, lines);
                File.Move(temporaryPath, frameworkIni, true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private static void finishVulkanSession(FileStream marker)
        {
            string markerPath = marker.Name;
            bool cleared = false;

            try
            {
                marker.SetLength(0);
                marker.Flush(flushToDisk: true);
                cleared = true;
            }
            finally
            {
                marker.Dispose();
            }

            if (!cleared)
                return;

            try
            {
                File.Delete(markerPath);
            }
            catch
            {
                // Largo cero tambien cuenta como cierre limpio si no se pudo borrar.
            }
        }

        private static void finishVulkanSessionIfNeeded(FileStream? marker)
        {
            if (marker == null)
                return;

            try
            {
                finishVulkanSession(marker);
            }
            catch (Exception ex)
            {
                Logger.Log($"[Torii] No se pudo cerrar el marcador de Vulkan: {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
            }
        }

        private static LegacyTcpIpcProvider? legacyIpc;

        private static bool isFirstRun;
        private static bool isRenderWorkerProcess;

        private static void logFatalRenderWorkerError(string context, Exception ex)
        {
            if (isRenderWorkerProcess)
                Console.Error.WriteLine($"[{DateTime.UtcNow:O}] {context}: {ex}");
        }

        [STAThread]
        public static void Main(string[] args)
        {
            isRenderWorkerProcess = Array.IndexOf(args, "--render-job") >= 0;

            if (isRenderWorkerProcess)
            {
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                {
                    if (e.ExceptionObject is Exception ex)
                        logFatalRenderWorkerError("Unhandled AppDomain Exception", ex);
                };

                int renderJobIdx = Array.IndexOf(args, "--render-job");
                if (renderJobIdx >= 0 && renderJobIdx + 1 < args.Length)
                {
                    Environment.ExitCode = ReplayRenderRunner.RunJobFile(args[renderJobIdx + 1]);
                    return;
                }
            }

            // IMPORTANT DON'T IGNORE: For general sanity, velopack's setup needs to run before anything else.
            // This has bitten us in the rear before (bricked updater), and although the underlying issue from
            // last time has been fixed, let's not tempt fate.
            try
            {
                setupVelopack(args);
            }
            catch (Exception ex)
            {
                Logger.Log($"[Torii] Velopack setup failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
            }

            if (OperatingSystem.IsWindows())
            {
                var windowsVersion = Environment.OSVersion.Version;

                // While .NET 8 only supports Windows 10 and above, running on Windows 7/8.1 may still work. We are limited by realm currently, as they choose to only support 8.1 and higher.
                // See https://www.mongodb.com/docs/realm/sdk/dotnet/compatibility/
                if (windowsVersion.Major < 6 || (windowsVersion.Major == 6 && windowsVersion.Minor <= 2))
                {
                    unsafe
                    {
                        // If users running in compatibility mode becomes more of a common thing, we may want to provide better guidance or even consider
                        // disabling it ourselves.
                        // We could also better detect compatibility mode if required:
                        // https://stackoverflow.com/questions/10744651/how-i-can-detect-if-my-application-is-running-under-compatibility-mode#comment58183249_10744730
                        SDL3.SDL_ShowSimpleMessageBox(SDL_MessageBoxFlags.SDL_MESSAGEBOX_ERROR,
                            "Your operating system is too old to run Torii"u8,
                            "This version of Torii requires at least Windows 8.1 to run.\n"u8
                            + "Please upgrade your operating system or consider using an older version of Torii.\n\n"u8
                            + "If you are running a newer version of windows, please check you don't have \"Compatibility mode\" turned on for Torii"u8, null);
                        return;
                    }
                }
            }

            // NVIDIA profiles are based on the executable name of a process.
            // Lazer and stable share the same executable name.
            // Stable sets this setting to "Off", which may not be what we want, so let's force it back to the default "Auto" on startup.
            if (OperatingSystem.IsWindows())
                NVAPI.ThreadedOptimisations = NvThreadControlSetting.OGL_THREAD_CONTROL_DEFAULT;

            // This is a safe default. Localised usages should specify lower values as required.
            AppDomain.CurrentDomain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromMilliseconds(1000));

            // Back up the cwd before DesktopGameHost changes it
            string cwd = Environment.CurrentDirectory;

            // Honour the user's "Force SDL3" setting before the host comes up.
            // FrameworkEnvironment.UseSDL3 is a one-shot static-readonly that's
            // evaluated the first time osu-framework touches it; setting
            // OSU_SDL3 here is the only way to flip the backend without
            // recompiling the framework. No-op on Windows/mobile where SDL3 is
            // already unconditional. We only ever SET the var (never clear it),
            // so an external override (e.g. someone exported OSU_SDL3=1) still
            // wins when the setting is off. Must run BEFORE
            // Host.GetSuitableDesktopHost() locks in the backend choice.
            try
            {
                if (!OperatingSystem.IsWindows() && readForceSDL3FromIni(resolveDefaultStorageFolder()))
                {
                    Environment.SetEnvironmentVariable("OSU_SDL3", "1");
                    Logger.Log("[Torii] OSU_SDL3=1 set from ForceSDL3 setting; SDL3 backend will be used.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Torii] Failed to read ForceSDL3 setting: {ex.Message}");
                // Fall through with the framework default.
            }

            if (OperatingSystem.IsLinux())
            {
                // Prevent SDL from escalating threads to SCHED_RR via RealtimeKit (rtkit).
                // Tight framework spin-wait loops exhaust Linux RLIMIT_RTTIME (200ms) and cause kernel SIGKILL (exit 137).
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SDL_THREAD_PRIORITY_POLICY")))
                    Environment.SetEnvironmentVariable("SDL_THREAD_PRIORITY_POLICY", "other");

                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SDL_THREAD_FORCE_REALTIME_TIME_CRITICAL")))
                    Environment.SetEnvironmentVariable("SDL_THREAD_FORCE_REALTIME_TIME_CRITICAL", "0");
            }

            string effectiveBaseGameName = resolveEffectiveGameName();
            string gameName = effectiveBaseGameName;
            bool tournamentClient = false;

            // Torii: --vr presents through an OpenXR runtime (SteamVR; or e.g. Monado, which simulates a headset) instead of the window.
            // The game switches in and out of this mode by restarting itself (see DesktopVRModeControl).
            bool vr = args.Contains(DesktopVRModeControl.VR_ARGUMENT);

            waitForReplacedInstance(args);

            if (vr)
            {
                // Must happen before the game is constructed, as config defaults read it.
                VRRuntime.EnableVR();

                // The OpenXR hosts need SDL3. Remembered if it wasn't the user's choice, so leaving VR mode goes back to theirs.
                if (Environment.GetEnvironmentVariable("OSU_SDL3") != "1")
                {
                    Environment.SetEnvironmentVariable("OSU_SDL3", "1");
                    Environment.SetEnvironmentVariable(DesktopVRModeControl.FORCED_SDL3_VARIABLE, "1");
                }
            }

            foreach (string arg in args)
            {
                string[] split = arg.Split('=');

                string key = split[0];
                string val = split.Length > 1 ? split[1] : string.Empty;

                switch (key)
                {
                    case DesktopVRModeControl.VR_ARGUMENT:
                        break;

                    case "--tournament":
                        tournamentClient = true;
                        break;

                    case "--debug-client-id":
                        if (!DebugUtils.IsDebugBuild)
                            throw new InvalidOperationException("Cannot use this argument in a non-debug build.");

                        if (!int.TryParse(val, out int clientID))
                            throw new ArgumentException("Provided client ID must be an integer.");

                        gameName = $"{effectiveBaseGameName}-{clientID}";
                        break;
                }
            }

            string storageFolder = resolveDefaultStorageFolder(effectiveBaseGameName);

            FileStream? vulkanSessionMarker = beginVulkanSessionRecovery(storageFolder);

            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                string frameworkIni = Path.Combine(storageFolder, "framework.ini");
                string? configuredRenderer = readConfiguredRenderer(frameworkIni);

                foreach (string arg in args)
                {
                    if (arg.StartsWith("--renderer=", StringComparison.OrdinalIgnoreCase))
                        configuredRenderer = arg["--renderer=".Length..].Trim();
                }

                // Torii: in VR on Windows the headset's runtime shares images with the graphics driver's own OpenGL, not with a
                // translation layer (Zink / DXVK) swapped in for it.
                NovaRendererBootstrap.PrepareRenderer(vr && OperatingSystem.IsWindows() ? null : configuredRenderer);
            }

            var hostOptions = new HostOptions
            {
                IPCPipeName = !tournamentClient ? OsuGame.IPC_PIPE_NAME : null,
                FriendlyGameName = OsuGameBase.GAME_NAME,
            };

            try
            {
                using (DesktopGameHost host = vr
                           ? Host.GetOpenXRDesktopHost(gameName, hostOptions, debugDirectory: Path.Combine(storageFolder, "vr-debug"))
                           : Host.GetSuitableDesktopHost(gameName, hostOptions))
                {
                    // Torii: SteamVR can be running without a headset (e.g. a wireless one not connected yet): wait for it, for as long
                    // as SteamVR is there. The desktop window says so (see VRDesktopView).
                    if (host is osu.Framework.Platform.OpenXR.IOpenXRHost xrHost)
                        xrHost.OpenXR.WaitForHeadset = DesktopVRModeControl.IsRuntimeRunning;

                    if (!host.IsPrimaryInstance)
                    {
                        if (trySendIPCMessage(host, cwd, args))
                            return;

                        // we want to allow multiple instances to be started when in debug.
                        if (!DebugUtils.IsDebugBuild)
                        {
                            Logger.Log(@"Torii does not support multiple running instances.", LoggingTarget.Runtime, LogLevel.Error);
                            return;
                        }
                    }

                    if (host.IsPrimaryInstance)
                    {
                        try
                        {
                            Logger.Log("Starting legacy IPC provider...");
                            legacyIpc = new LegacyTcpIpcProvider();
                            legacyIpc.Bind();
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(ex, "Failed to start legacy IPC provider");
                        }
                    }

                    if (tournamentClient)
                        host.Run(new TournamentGame());
                    else
                    {
                        host.Run(new OsuGameDesktop(args)
                        {
                            IsFirstRun = isFirstRun,
                            EnableWebSocketServer = Environment.GetEnvironmentVariable("OSU_WEBSOCKET_SERVER") == "1",
                        });
                    }
                }
            }
            finally
            {
                finishVulkanSessionIfNeeded(vulkanSessionMarker);
            }
        }

        /// <summary>
        /// Torii: when the game restarted itself (to switch VR mode), waits for the instance being replaced to exit, as two can't run at
        /// once.
        /// </summary>
        private static void waitForReplacedInstance(string[] args)
        {
            string? argument = args.FirstOrDefault(a => a.StartsWith(DesktopVRModeControl.WAIT_ARGUMENT, StringComparison.Ordinal));

            if (argument == null || !int.TryParse(argument[DesktopVRModeControl.WAIT_ARGUMENT.Length..], out int processId))
                return;

            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(processId))
                    process.WaitForExit(20000);
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
            catch (Exception e)
            {
                Logger.Log($"[Torii] Could not wait for the previous instance to exit: {e.Message}");
            }
        }

        private static bool trySendIPCMessage(IIpcHost host, string cwd, string[] args)
        {
            if (args.Length == 1 && args[0].StartsWith(OsuGameBase.OSU_PROTOCOL, StringComparison.Ordinal))
            {
                var osuSchemeLinkHandler = new OsuSchemeLinkIPCChannel(host);
                if (!osuSchemeLinkHandler.HandleLinkAsync(args[0]).Wait(3000))
                    throw new IPCTimeoutException(osuSchemeLinkHandler.GetType());

                return true;
            }

            if (args.Length > 0 && args[0].Contains('.')) // easy way to check for a file import in args
            {
                var importer = new ArchiveImportIPCChannel(host);

                foreach (string file in args)
                {
                    Console.WriteLine(@"Importing {0}", file);
                    if (!importer.ImportAsync(Path.GetFullPath(file, cwd)).Wait(3000))
                        throw new IPCTimeoutException(importer.GetType());
                }

                return true;
            }

            return false;
        }

        private static void setupVelopack(string[] args)
        {
            // Arguments being present indicate the user is either starting the game in a special (aka tournament) mode,
            // or is running with pending imports via file association or otherwise.
            //
            // In both these scenarios, we'd hope the game does not attempt to update.
            //
            // Special consideration for velopack startup arguments, which must be handled during update.
            // See https://docs.velopack.io/integrating/hooks#command-line-hooks.
            if (args.Length > 0 && !args[0].StartsWith("--velo", StringComparison.Ordinal))
            {
                Logger.Log("Handling arguments, skipping velopack setup.");
                return;
            }

            if (OsuGameDesktop.IsPackageManaged)
            {
                Logger.Log("Updates are being managed by an external provider. Skipping Velopack setup.");
                return;
            }

            var app = VelopackApp.Build();

            app.OnFirstRun(_ => isFirstRun = true);

            if (OperatingSystem.IsWindows())
                configureWindows(app);

            app.Run();
        }

        [SupportedOSPlatform("windows")]
        private static void configureWindows(VelopackApp app)
        {
            app.OnFirstRun(_ => WindowsAssociationManager.InstallAssociations());
            app.OnAfterUpdateFastCallback(_ => WindowsAssociationManager.UpdateAssociations());
            app.OnBeforeUninstallFastCallback(_ => WindowsAssociationManager.UninstallAssociations());
        }
    }
}
