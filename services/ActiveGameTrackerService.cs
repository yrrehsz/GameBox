using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using GameBox.Library;

namespace GameBox.Services
{
    /// <summary>
    /// Snapshot of the currently confirmed running game tracked by <see cref="ActiveGameTrackerService"/>.
    /// </summary>
    public sealed class ActiveGameState
    {
        public string GameId { get; init; } = "";
        public string DisplayTitle { get; init; } = "";
        public ShelfLaunchTarget Target { get; init; } = ShelfLaunchTarget.Primary;
        public string? SteamAppId { get; init; }
        public string? TrackedExePath { get; init; }
        public string? TrackedInstallDir { get; init; }
        public List<string> RequiredArgTokens { get; init; } = new();
        public int? TrackedProcessId { get; set; }
    }

    /// <summary>
    /// Hybrid active-game process tracker for Steam and local PC games (including .lnk shortcuts,
    /// .bat/.cmd emulator scripts with ROM arguments, and chained external launchers):
    /// - Zero background CPU when no game is launching or running (timer stays stopped).
    /// - When a game is launched from GameBox, waits until the game process / Steam Running flag
    ///   is actually active, then tracks it until exit.
    /// - When GameBox opens, performs a single fast one-shot scan to attach any already-running
    ///   Steam or local PC game started externally.
    /// - Writes concise launch / attach / stop (graceful vs forced) / exit entries to
    ///   <c>%AppData%\GameBox\game_tracker.log</c>.
    /// </summary>
    public sealed class ActiveGameTrackerService : IDisposable
    {
        private const int StartupPollIntervalMs = 1200;
        private const int ActivePollIntervalMs = 2000;
        private const int StartupConfirmationTimeoutSec = 60;
        private const int DirectExeConfirmationDelayMs = 600;
        private const long MaxLogFileBytes = 256 * 1024;
        private const uint ProcessQueryLimitedInformation = 0x1000;

        private static readonly string LogFilePath = Path.Combine(AppConfig.AppDataFolder, "game_tracker.log");
        private static readonly object LogLock = new();

        private static readonly HashSet<string> IgnoredProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "gamebox", "steam", "steamwebhelper", "steamservice", "steamerrorreporter", "gameoverlayui",
            "upc", "ubisoftconnect", "ubisoftgamelauncher", "ubisoftgamelauncher64", "uplaywebcore", "uplayservice",
            "epicgameslauncher", "epicwebhelper", "eosoverlayrenderer-win64-shipping", "eosoverlayrenderer-win32-shipping",
            "eadesktop", "eabackgroundservice", "ealocalhostsvc", "link2ea", "origin",
            "battle.net", "agent", "blizzarderror",
            "launcher", "rockstarlauncher", "socialclubhelper",
            "gamelaunchhelper", "gamingservices", "gamingservicesnet",
            "crashhandler", "crashhandler64", "crashpad_handler", "unitycrashhandler64", "unitycrashhandler32",
            "unrealcefsubprocess", "cefsubprocess", "easyanticheat", "easyanticheat_eos", "easyanticheat_launcher",
            "beservice", "bedaisy", "vgc", "vgtray",
            "conhost", "cmd", "powershell", "pwsh", "explorer", "rundll32", "msiexec", "werfault", "dllhost"
        };

        private static readonly HashSet<string> GenericSystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "windows", "system32", "syswow64", "program files", "program files (x86)", "programdata",
            "users", "desktop", "downloads", "documents", "temp", "tmp", "appdata", "roaming", "local",
            "steamapps", "common", "xboxgames", "modifiablewindowsapps", "epic games"
        };

        private readonly object _syncLock = new();
        private readonly Timer _pollTimer;
        private ActiveGameState? _pendingLaunch;
        private DateTime _pendingLaunchStartedUtc;
        private ActiveGameState? _currentActiveGame;
        private bool _disposed;

        /// <summary>The currently confirmed running game, or <c>null</c> if none is active.</summary>
        public ActiveGameState? CurrentActiveGame
        {
            get
            {
                lock (_syncLock)
                    return _currentActiveGame;
            }
        }

        /// <summary>Raised whenever the confirmed active game changes (started, switched, or exited).</summary>
        public event Action<ActiveGameState?>? ActiveGameChanged;

        public ActiveGameTrackerService()
        {
            _pollTimer = new Timer(OnPollTick, null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>
        /// Begins tracking a game just launched from GameBox. Marks the game as active only once
        /// the process or Steam Running flag is actually confirmed alive.
        /// </summary>
        public void TrackLaunchedGame(UnifiedGame? game, ShelfLaunchTarget target, string command, Process? initialProcess)
        {
            if (game == null || string.IsNullOrWhiteSpace(command)) return;

            string? steamAppId = ExtractSteamAppId(command, game, target);
            ResolvedLaunchTarget resolved = ResolveCommandTarget(command);
            bool hasDistinctArgs = resolved.RequiredArgTokens.Count > 0;

            // Avoid broad directory matching when the target is a shared emulator invoked with ROM arguments.
            string? trackedInstallDir = hasDistinctArgs
                ? null
                : ResolveInstallDirectory(game, steamAppId, resolved.ExePath);

            int? initialPid = null;
            if (initialProcess != null)
            {
                try
                {
                    if (!initialProcess.HasExited && !IsIgnoredProcessName(initialProcess.ProcessName))
                    {
                        initialPid = initialProcess.Id;
                    }
                }
                catch { }
            }

            var candidate = new ActiveGameState
            {
                GameId = game.NormalizedId,
                DisplayTitle = game.DisplayTitle,
                Target = target,
                SteamAppId = steamAppId,
                TrackedExePath = resolved.ExePath,
                TrackedInstallDir = trackedInstallDir,
                RequiredArgTokens = resolved.RequiredArgTokens,
                TrackedProcessId = initialPid
            };

            WriteLog(
                $"LAUNCH  | {game.DisplayTitle} ({target}) | cmd=\"{command}\"" +
                (steamAppId != null ? $" | steamAppId={steamAppId}" : "") +
                (resolved.ExePath != null ? $" | exe=\"{resolved.ExePath}\"" : "") +
                (hasDistinctArgs ? $" | args=[{string.Join(", ", resolved.RequiredArgTokens)}]" : "") +
                (trackedInstallDir != null ? $" | dir=\"{trackedInstallDir}\"" : "") +
                (initialPid.HasValue ? $" | initialPid={initialPid.Value}" : ""));

            lock (_syncLock)
            {
                if (_disposed) return;
                _pendingLaunch = candidate;
                _pendingLaunchStartedUtc = DateTime.UtcNow;
                // Wait briefly (600ms) for direct .exe launches so instant crashes/shims do not flicker active.
                int initialDelay = initialPid.HasValue ? DirectExeConfirmationDelayMs : StartupPollIntervalMs;
                _pollTimer.Change(initialDelay, Timeout.Infinite);
            }
        }

        /// <summary>
        /// One-shot scan called when GameBox opens: verifies any tracked game is still alive, or
        /// detects a Steam / local PC / shortcut / batch game that was started externally outside GameBox.
        /// Keeps zero background polling when no game is running.
        /// </summary>
        public void RefreshExternalRunningGame(IEnumerable<UnifiedGame> allGames)
        {
            ActiveGameState? existing;
            bool hasPending;
            lock (_syncLock)
            {
                if (_disposed) return;
                existing = _currentActiveGame;
                hasPending = _pendingLaunch != null;
            }

            if (existing != null)
            {
                if (!VerifyStateStillRunning(existing))
                {
                    WriteLog($"EXITED  | {existing.DisplayTitle} ({existing.Target}) | detected on menu open");
                    SetActiveGame(null);
                    StopTimer();
                }
                return;
            }

            if (hasPending) return;

            var gamesList = allGames as IList<UnifiedGame> ?? allGames.ToList();
            if (gamesList.Count == 0) return;

            ActiveGameState? detected = DetectRunningSteamGame(gamesList) ?? DetectRunningLocalPcGame(gamesList);
            if (detected != null)
            {
                WriteLog(
                    $"EXT-ATT | {detected.DisplayTitle} ({detected.Target}) | detected externally on menu open" +
                    (detected.TrackedProcessId.HasValue ? $" | pid={detected.TrackedProcessId.Value}" : "") +
                    (detected.SteamAppId != null ? $" | steamAppId={detected.SteamAppId}" : ""));
                SetActiveGame(detected);
                ScheduleTimer(ActivePollIntervalMs);
            }
        }

        /// <summary>
        /// Attempts to close the currently running game cleanly (CloseMainWindow),
        /// escalating to Kill(entireProcessTree: true) if the game process does not exit promptly.
        /// Logs whether shutdown was graceful or forced. Never terminates third-party launchers.
        /// </summary>
        public async Task<bool> StopActiveGameAsync()
        {
            ActiveGameState? state = CurrentActiveGame;
            if (state == null) return false;

            var sw = Stopwatch.StartNew();
            var targetPids = CollectClosableProcessIds(state);
            if (targetPids.Count == 0)
            {
                if (!VerifyStateStillRunning(state))
                {
                    WriteLog($"STOP    | {state.DisplayTitle} | already exited before stop");
                    SetActiveGame(null);
                    StopTimer();
                    return true;
                }

                WriteLog($"STOP    | {state.DisplayTitle} | no closable game PID found (Steam/launcher only)");
                return false;
            }

            // Pass 1: graceful close (equivalent to Alt+F4 so games can save cleanly)
            int sentCloseCount = 0;
            foreach (int pid in targetPids)
            {
                try
                {
                    using Process p = Process.GetProcessById(pid);
                    if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                    {
                        if (p.CloseMainWindow())
                            sentCloseCount++;
                    }
                }
                catch { }
            }

            // Wait up to ~2.4 seconds for graceful shutdown
            bool exitedGracefully = false;
            if (sentCloseCount > 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    await Task.Delay(200);
                    if (!AnyProcessAlive(targetPids))
                    {
                        exitedGracefully = true;
                        break;
                    }
                }
            }

            if (exitedGracefully)
            {
                sw.Stop();
                WriteLog($"STOP    | {state.DisplayTitle} | GRACEFUL (CloseMainWindow) in {sw.ElapsedMilliseconds} ms | pids=[{string.Join(",", targetPids)}]");
            }
            else
            {
                // Pass 2: force terminate any remaining game processes
                var killedPids = new List<int>();
                var failedPids = new List<string>();
                foreach (int pid in targetPids)
                {
                    try
                    {
                        using Process p = Process.GetProcessById(pid);
                        if (!p.HasExited)
                        {
                            p.Kill(entireProcessTree: true);
                            killedPids.Add(pid);
                        }
                    }
                    catch (Exception ex)
                    {
                        failedPids.Add($"{pid}:{ex.GetType().Name}");
                    }
                }

                await Task.Delay(350);
                sw.Stop();

                string detail = $"FORCED (Kill tree) after {sw.ElapsedMilliseconds} ms | gracefulSent={sentCloseCount} | killed=[{string.Join(",", killedPids)}]";
                if (failedPids.Count > 0) detail += $" | errors=[{string.Join(",", failedPids)}]";
                WriteLog($"STOP    | {state.DisplayTitle} | {detail}");
            }

            if (!VerifyStateStillRunning(state))
            {
                SetActiveGame(null);
                StopTimer();
                return true;
            }

            return false;
        }

        public void Dispose()
        {
            lock (_syncLock)
            {
                _disposed = true;
                _pendingLaunch = null;
                _currentActiveGame = null;
                _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _pollTimer.Dispose();
            }
        }

        // =====================================================================
        // Polling & State Verification
        // =====================================================================

        private void OnPollTick(object? _)
        {
            ActiveGameState? pending;
            DateTime pendingStart;
            ActiveGameState? active;

            lock (_syncLock)
            {
                if (_disposed) return;
                pending = _pendingLaunch;
                pendingStart = _pendingLaunchStartedUtc;
                active = _currentActiveGame;
            }

            if (pending != null)
            {
                if (TryConfirmGameRunning(pending, out string attachMethod))
                {
                    lock (_syncLock)
                    {
                        _pendingLaunch = null;
                    }
                    WriteLog(
                        $"ATTACH  | {pending.DisplayTitle} ({pending.Target}) | method={attachMethod}" +
                        (pending.TrackedProcessId.HasValue ? $" | pid={pending.TrackedProcessId.Value}" : ""));
                    SetActiveGame(pending);
                    ScheduleTimer(ActivePollIntervalMs);
                    return;
                }

                if ((DateTime.UtcNow - pendingStart).TotalSeconds >= StartupConfirmationTimeoutSec)
                {
                    WriteLog($"TIMEOUT | {pending.DisplayTitle} ({pending.Target}) | did not confirm running within {StartupConfirmationTimeoutSec}s");
                    lock (_syncLock)
                    {
                        _pendingLaunch = null;
                    }
                    StopTimer();
                    return;
                }

                ScheduleTimer(StartupPollIntervalMs);
                return;
            }

            if (active != null)
            {
                if (VerifyStateStillRunning(active))
                {
                    ScheduleTimer(ActivePollIntervalMs);
                }
                else
                {
                    WriteLog($"EXITED  | {active.DisplayTitle} ({active.Target})");
                    SetActiveGame(null);
                    StopTimer();
                }
                return;
            }

            StopTimer();
        }

        private bool TryConfirmGameRunning(ActiveGameState state, out string attachMethod)
        {
            // 1. Direct initial process still alive (past confirmation delay)
            if (state.TrackedProcessId.HasValue && IsProcessAlive(state.TrackedProcessId.Value))
            {
                attachMethod = "DirectPID";
                return true;
            }
            state.TrackedProcessId = null;

            // 2. Match executable (+ required arguments if any) or dedicated install directory
            int? matchedPid = FindMatchingGameProcessId(state.TrackedExePath, state.RequiredArgTokens, state.TrackedInstallDir, out string method);
            if (matchedPid.HasValue)
            {
                state.TrackedProcessId = matchedPid.Value;
                attachMethod = method;
                return true;
            }

            // 3. Steam registry Running flag (covers games passing through Ubisoft Connect / EA / Rockstar launchers)
            if (!string.IsNullOrEmpty(state.SteamAppId) && IsSteamAppRunning(state.SteamAppId))
            {
                attachMethod = "SteamRegistry";
                return true;
            }

            attachMethod = "";
            return false;
        }

        private bool VerifyStateStillRunning(ActiveGameState state)
        {
            if (state.TrackedProcessId.HasValue && IsProcessAlive(state.TrackedProcessId.Value))
            {
                return true;
            }

            state.TrackedProcessId = null;

            int? matchedPid = FindMatchingGameProcessId(state.TrackedExePath, state.RequiredArgTokens, state.TrackedInstallDir, out _);
            if (matchedPid.HasValue)
            {
                state.TrackedProcessId = matchedPid.Value;
                return true;
            }

            if (!string.IsNullOrEmpty(state.SteamAppId) && IsSteamAppRunning(state.SteamAppId))
            {
                return true;
            }

            return false;
        }

        // =====================================================================
        // One-Shot External Detection (Menu Open)
        // =====================================================================

        private ActiveGameState? DetectRunningSteamGame(IList<UnifiedGame> games)
        {
            int runningAppId = GetSteamRunningAppId();
            if (runningAppId <= 0) return null;

            string appIdStr = runningAppId.ToString();
            UnifiedGame? match = games.FirstOrDefault(g =>
                (!string.IsNullOrEmpty(g.LaunchCommand) &&
                 g.LaunchCommand.Equals($"steam://rungameid/{appIdStr}", StringComparison.OrdinalIgnoreCase)) ||
                (g.Platforms.TryGetValue("Steam", out var sp) &&
                 (string.Equals(sp.PlatformGameId, appIdStr, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(sp.ExtraInfo, appIdStr, StringComparison.OrdinalIgnoreCase))));

            if (match == null) return null;

            string? installDir = !string.IsNullOrWhiteSpace(match.InstallDirectory) && Directory.Exists(match.InstallDirectory)
                ? match.InstallDirectory
                : SteamPlatformProvider.TryResolveInstallDirectory(appIdStr);

            int? pid = FindMatchingGameProcessId(null, null, installDir, out _);

            return new ActiveGameState
            {
                GameId = match.NormalizedId,
                DisplayTitle = match.DisplayTitle,
                Target = ShelfLaunchTarget.Primary,
                SteamAppId = appIdStr,
                TrackedInstallDir = installDir,
                TrackedProcessId = pid
            };
        }

        private ActiveGameState? DetectRunningLocalPcGame(IList<UnifiedGame> games)
        {
            // Resolve all local command targets (.exe, .lnk, .bat/.cmd) up front
            var candidates = new List<(UnifiedGame Game, ShelfLaunchTarget Target, ResolvedLaunchTarget Resolved)>();
            bool needsCommandLines = false;

            foreach (var game in games)
            {
                if (!string.IsNullOrWhiteSpace(game.ModLaunchCommand))
                {
                    var modTarget = ResolveCommandTarget(game.ModLaunchCommand);
                    if (!string.IsNullOrEmpty(modTarget.ExePath))
                    {
                        candidates.Add((game, ShelfLaunchTarget.Secondary, modTarget));
                        if (modTarget.RequiredArgTokens.Count > 0) needsCommandLines = true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(game.LaunchCommand))
                {
                    var mainTarget = ResolveCommandTarget(game.LaunchCommand);
                    if (!string.IsNullOrEmpty(mainTarget.ExePath))
                    {
                        candidates.Add((game, ShelfLaunchTarget.Primary, mainTarget));
                        if (mainTarget.RequiredArgTokens.Count > 0) needsCommandLines = true;
                    }
                }
            }

            List<ProcessSnapshot> runningProcesses = SnapshotRunningProcesses(includeCommandLine: needsCommandLines);
            if (runningProcesses.Count == 0) return null;

            // Pass 1 (Highest specificity): exe + required ROM/instance argument tokens (e.g. Ryujinx / Lichii / .lnk / .bat)
            foreach (var (game, target, resolved) in candidates.Where(c => c.Resolved.RequiredArgTokens.Count > 0))
            {
                var hit = runningProcesses.FirstOrDefault(p =>
                    MatchesExecutable(p.ExePath, resolved.ExePath!) &&
                    MatchesRequiredArgs(p.CommandLine, resolved.RequiredArgTokens));
                if (hit.Pid > 0)
                {
                    return new ActiveGameState
                    {
                        GameId = game.NormalizedId,
                        DisplayTitle = game.DisplayTitle,
                        Target = target,
                        TrackedExePath = hit.ExePath,
                        RequiredArgTokens = resolved.RequiredArgTokens,
                        TrackedProcessId = hit.Pid
                    };
                }
            }

            // Pass 2: exact executable match (games without distinguishing CLI arguments, including .lnk / .bat targets)
            foreach (var (game, target, resolved) in candidates.Where(c => c.Resolved.RequiredArgTokens.Count == 0))
            {
                var hit = runningProcesses.FirstOrDefault(p => MatchesExecutable(p.ExePath, resolved.ExePath!));
                if (hit.Pid > 0)
                {
                    return new ActiveGameState
                    {
                        GameId = game.NormalizedId,
                        DisplayTitle = game.DisplayTitle,
                        Target = target,
                        TrackedExePath = hit.ExePath,
                        TrackedInstallDir = ResolveInstallDirectory(game, null, hit.ExePath),
                        TrackedProcessId = hit.Pid
                    };
                }
            }

            // Pass 3: any running process inside a game's dedicated InstallDirectory (chained launchers / Xbox PC)
            foreach (var game in games)
            {
                string? dir = !string.IsNullOrWhiteSpace(game.InstallDirectory) && IsSafeGameDirectory(game.InstallDirectory)
                    ? NormalizeDirectoryPrefix(game.InstallDirectory)
                    : null;

                if (string.IsNullOrEmpty(dir))
                {
                    var mainTarget = ResolveCommandTarget(game.LaunchCommand);
                    if (mainTarget.RequiredArgTokens.Count == 0 && !string.IsNullOrEmpty(mainTarget.ExePath))
                    {
                        dir = GetSafeDirectory(mainTarget.ExePath);
                    }
                }

                if (string.IsNullOrEmpty(dir)) continue;

                var hit = runningProcesses.FirstOrDefault(p =>
                    p.ExePath.StartsWith(dir, StringComparison.OrdinalIgnoreCase));
                if (hit.Pid > 0)
                {
                    return new ActiveGameState
                    {
                        GameId = game.NormalizedId,
                        DisplayTitle = game.DisplayTitle,
                        Target = ShelfLaunchTarget.Primary,
                        TrackedExePath = hit.ExePath,
                        TrackedInstallDir = dir.TrimEnd(Path.DirectorySeparatorChar),
                        TrackedProcessId = hit.Pid
                    };
                }
            }

            return null;
        }

        // =====================================================================
        // Process Collection & Matching
        // =====================================================================

        private List<int> CollectClosableProcessIds(ActiveGameState state)
        {
            var pids = new HashSet<int>();

            if (state.TrackedProcessId.HasValue && IsProcessAlive(state.TrackedProcessId.Value))
            {
                pids.Add(state.TrackedProcessId.Value);
            }

            bool hasArgs = state.RequiredArgTokens != null && state.RequiredArgTokens.Count > 0;
            string? dirPrefix = !hasArgs && !string.IsNullOrWhiteSpace(state.TrackedInstallDir) && IsSafeGameDirectory(state.TrackedInstallDir)
                ? NormalizeDirectoryPrefix(state.TrackedInstallDir)
                : null;

            if (!string.IsNullOrEmpty(state.TrackedExePath) || !string.IsNullOrEmpty(dirPrefix))
            {
                foreach (var proc in SnapshotRunningProcesses(includeCommandLine: hasArgs))
                {
                    if (hasArgs)
                    {
                        if (!string.IsNullOrEmpty(state.TrackedExePath) &&
                            MatchesExecutable(proc.ExePath, state.TrackedExePath) &&
                            MatchesRequiredArgs(proc.CommandLine, state.RequiredArgTokens!))
                        {
                            pids.Add(proc.Pid);
                        }
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(state.TrackedExePath) &&
                            MatchesExecutable(proc.ExePath, state.TrackedExePath))
                        {
                            pids.Add(proc.Pid);
                        }
                        else if (!string.IsNullOrEmpty(dirPrefix) &&
                                 proc.ExePath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            pids.Add(proc.Pid);
                        }
                    }
                }
            }

            return pids.ToList();
        }

        private static int? FindMatchingGameProcessId(
            string? targetExePath,
            List<string>? requiredArgTokens,
            string? installDir,
            out string matchMethod)
        {
            matchMethod = "";
            bool hasArgs = requiredArgTokens != null && requiredArgTokens.Count > 0;
            string? dirPrefix = !hasArgs && !string.IsNullOrWhiteSpace(installDir) && IsSafeGameDirectory(installDir)
                ? NormalizeDirectoryPrefix(installDir)
                : null;

            if (string.IsNullOrEmpty(targetExePath) && string.IsNullOrEmpty(dirPrefix))
                return null;

            var snapshot = SnapshotRunningProcesses(includeCommandLine: hasArgs);

            if (!string.IsNullOrEmpty(targetExePath))
            {
                if (hasArgs)
                {
                    var argHit = snapshot.FirstOrDefault(p =>
                        MatchesExecutable(p.ExePath, targetExePath) &&
                        MatchesRequiredArgs(p.CommandLine, requiredArgTokens!));
                    if (argHit.Pid > 0)
                    {
                        matchMethod = "Exe+Args";
                        return argHit.Pid;
                    }
                    return null;
                }

                var exact = snapshot.FirstOrDefault(p => MatchesExecutable(p.ExePath, targetExePath));
                if (exact.Pid > 0)
                {
                    matchMethod = "ExactExe";
                    return exact.Pid;
                }
            }

            if (!string.IsNullOrEmpty(dirPrefix))
            {
                var inDir = snapshot.FirstOrDefault(p =>
                    p.ExePath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));
                if (inDir.Pid > 0)
                {
                    matchMethod = "InstallDir";
                    return inDir.Pid;
                }
            }

            return null;
        }

        private readonly struct ProcessSnapshot
        {
            public int Pid { get; init; }
            public string ExePath { get; init; }
            public string? CommandLine { get; init; }
        }

        private static List<ProcessSnapshot> SnapshotRunningProcesses(bool includeCommandLine)
        {
            var result = new List<ProcessSnapshot>();
            int currentPid = Environment.ProcessId;

            if (includeCommandLine)
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher(
                        "SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process");
                    using var collection = searcher.Get();
                    foreach (ManagementBaseObject obj in collection)
                    {
                        try
                        {
                            uint pidU = obj["ProcessId"] is uint u ? u : Convert.ToUInt32(obj["ProcessId"]);
                            int pid = (int)pidU;
                            if (pid <= 4 || pid == currentPid) continue;

                            string? name = obj["Name"]?.ToString();
                            string procName = string.IsNullOrEmpty(name) ? "" : Path.GetFileNameWithoutExtension(name);
                            if (IsIgnoredProcessName(procName)) continue;

                            string? exePath = obj["ExecutablePath"]?.ToString();
                            if (string.IsNullOrWhiteSpace(exePath))
                                exePath = TryGetProcessImagePath(pid);
                            if (string.IsNullOrWhiteSpace(exePath)) continue;

                            string? cmdLine = obj["CommandLine"]?.ToString();
                            result.Add(new ProcessSnapshot
                            {
                                Pid = pid,
                                ExePath = exePath,
                                CommandLine = cmdLine
                            });
                        }
                        catch { }
                        finally
                        {
                            obj.Dispose();
                        }
                    }

                    if (result.Count > 0)
                        return result;
                }
                catch { }
            }

            foreach (Process proc in Process.GetProcesses())
            {
                try
                {
                    int pid = proc.Id;
                    if (pid <= 4 || pid == currentPid) continue;
                    if (IsIgnoredProcessName(proc.ProcessName)) continue;

                    string? fullPath = TryGetProcessImagePath(pid);
                    if (!string.IsNullOrEmpty(fullPath))
                    {
                        result.Add(new ProcessSnapshot { Pid = pid, ExePath = fullPath });
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }

            return result;
        }

        private static bool MatchesExecutable(string runningExePath, string targetExePath)
        {
            if (string.Equals(runningExePath, targetExePath, StringComparison.OrdinalIgnoreCase))
                return true;

            // If target was a bare filename (e.g. from a .bat relying on PATH), match by file name.
            if (!Path.IsPathRooted(targetExePath))
            {
                return string.Equals(Path.GetFileName(runningExePath), Path.GetFileName(targetExePath), StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static bool MatchesRequiredArgs(string? commandLine, List<string> requiredTokens)
        {
            if (requiredTokens.Count == 0) return true;
            if (string.IsNullOrWhiteSpace(commandLine)) return false;

            string normalizedCmd = commandLine.Replace('/', '\\');
            foreach (string token in requiredTokens)
            {
                if (normalizedCmd.Contains(token.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // =====================================================================
        // .exe / .lnk / .bat Command Resolution
        // =====================================================================

        private sealed class ResolvedLaunchTarget
        {
            public string? ExePath { get; init; }
            public List<string> RequiredArgTokens { get; init; } = new();
        }

        private static ResolvedLaunchTarget ResolveCommandTarget(string? command)
        {
            if (string.IsNullOrWhiteSpace(command) || command.Contains("://", StringComparison.Ordinal))
                return new ResolvedLaunchTarget();

            string trimmed = command.Trim().Trim('"');
            string ext = Path.GetExtension(trimmed);

            if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase))
            {
                return new ResolvedLaunchTarget { ExePath = SafeGetFullPath(trimmed) };
            }

            if (string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(trimmed))
            {
                return ResolveShortcutTarget(trimmed);
            }

            if ((string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(trimmed))
            {
                return ResolveBatchTarget(trimmed);
            }

            return new ResolvedLaunchTarget();
        }

        private static ResolvedLaunchTarget ResolveShortcutTarget(string lnkPath)
        {
            try
            {
                var link = (IShellLinkW)new ShellLink();
                try
                {
                    ((IPersistFile)link).Load(lnkPath, 0);

                    var targetBuf = new StringBuilder(1024);
                    var argsBuf = new StringBuilder(2048);
                    link.GetPath(targetBuf, targetBuf.Capacity, IntPtr.Zero, 0);
                    link.GetArguments(argsBuf, argsBuf.Capacity);

                    string target = Environment.ExpandEnvironmentVariables(targetBuf.ToString().Trim());
                    string args = Environment.ExpandEnvironmentVariables(argsBuf.ToString().Trim());

                    // If the shortcut points to a .bat/.cmd, resolve that batch file too
                    if ((target.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                         target.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) &&
                        File.Exists(target))
                    {
                        var bat = ResolveBatchTarget(target);
                        if (!string.IsNullOrEmpty(args))
                        {
                            bat.RequiredArgTokens.AddRange(ExtractSignificantArgTokens(args));
                        }
                        return bat;
                    }

                    if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        return new ResolvedLaunchTarget();

                    return new ResolvedLaunchTarget
                    {
                        ExePath = SafeGetFullPath(target),
                        RequiredArgTokens = ExtractSignificantArgTokens(args)
                    };
                }
                finally
                {
                    Marshal.FinalReleaseComObject(link);
                }
            }
            catch
            {
                return new ResolvedLaunchTarget();
            }
        }

        private static ResolvedLaunchTarget ResolveBatchTarget(string batPath)
        {
            try
            {
                string batDir = Path.GetDirectoryName(Path.GetFullPath(batPath)) ?? "";
                string currentDir = batDir;
                var localVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (string rawLine in File.ReadLines(batPath))
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    if (line.StartsWith("@echo", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("echo ", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("::", StringComparison.Ordinal) ||
                        line.StartsWith("title ", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("exit", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("pause", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (line.StartsWith("@", StringComparison.Ordinal))
                        line = line.Substring(1).TrimStart();

                    // Track local batch variables (e.g. set "EMU=C:\...\Ryujinx.exe" or set ROM=...)
                    if (line.StartsWith("set ", StringComparison.OrdinalIgnoreCase))
                    {
                        string assign = line.Substring(4).Trim();
                        if (assign.StartsWith("\"", StringComparison.Ordinal) && assign.EndsWith("\"", StringComparison.Ordinal) && assign.Length >= 2)
                            assign = assign.Substring(1, assign.Length - 2);
                        int eq = assign.IndexOf('=');
                        if (eq > 0)
                        {
                            string varName = assign.Substring(0, eq).Trim();
                            string varVal = ExpandBatchVars(assign.Substring(eq + 1).Trim().Trim('"'), batDir, localVars);
                            if (!string.IsNullOrEmpty(varName))
                                localVars[varName] = varVal;
                        }
                        continue;
                    }

                    // Track working directory changes (e.g. cd /d "C:\Emulators\Ryujinx")
                    var cdMatch = Regex.Match(line, @"^(?:cd|chdir)\s+(?:/d\s+)?""?([^""]+)""?$", RegexOptions.IgnoreCase);
                    if (cdMatch.Success)
                    {
                        string nextDir = ExpandBatchVars(cdMatch.Groups[1].Value.Trim(), batDir, localVars);
                        if (Directory.Exists(nextDir)) currentDir = Path.GetFullPath(nextDir);
                        continue;
                    }

                    // Expand %~dp0, local batch variables, and environment variables
                    string expanded = ExpandBatchVars(line, batDir, localVars);
                    List<string> tokens = TokenizeCommandLine(expanded);
                    if (tokens.Count == 0) continue;

                    // Strip leading "start" / "call" and their options (/b, /wait, /d "dir", optional empty title "")
                    int idx = 0;
                    if (tokens[idx].Equals("call", StringComparison.OrdinalIgnoreCase))
                    {
                        idx++;
                    }
                    else if (tokens[idx].Equals("start", StringComparison.OrdinalIgnoreCase))
                    {
                        idx++;
                        bool skippedTitle = false;
                        while (idx < tokens.Count)
                        {
                            string tok = tokens[idx];
                            if (tok.StartsWith("/", StringComparison.Ordinal))
                            {
                                if (tok.Equals("/d", StringComparison.OrdinalIgnoreCase) && idx + 1 < tokens.Count)
                                {
                                    string startDir = tokens[idx + 1];
                                    if (Directory.Exists(startDir)) currentDir = Path.GetFullPath(startDir);
                                    idx += 2;
                                    continue;
                                }
                                idx++;
                                continue;
                            }

                            // In Windows `start "Window Title" "app.exe" ...`, the first quoted non-.exe token is the title
                            if (!skippedTitle && !tok.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && idx + 1 < tokens.Count)
                            {
                                skippedTitle = true;
                                idx++;
                                continue;
                            }
                            break;
                        }
                    }

                    if (idx >= tokens.Count) continue;

                    string exeToken = tokens[idx];
                    if (!exeToken.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                    string exeName = Path.GetFileNameWithoutExtension(exeToken);
                    if (IsIgnoredProcessName(exeName)) continue;

                    string resolvedExe = exeToken;
                    if (!Path.IsPathRooted(exeToken) && !string.IsNullOrEmpty(currentDir))
                    {
                        string combined = Path.Combine(currentDir, exeToken);
                        if (File.Exists(combined)) resolvedExe = Path.GetFullPath(combined);
                    }
                    else
                    {
                        resolvedExe = SafeGetFullPath(exeToken) ?? exeToken;
                    }

                    string remainingArgs = idx + 1 < tokens.Count
                        ? string.Join(" ", tokens.Skip(idx + 1).Select(t => t.Contains(' ') ? $"\"{t}\"" : t))
                        : "";

                    return new ResolvedLaunchTarget
                    {
                        ExePath = resolvedExe,
                        RequiredArgTokens = ExtractSignificantArgTokens(remainingArgs)
                    };
                }
            }
            catch { }

            return new ResolvedLaunchTarget();
        }

        private static string ExpandBatchVars(string input, string batDir, Dictionary<string, string> localVars)
        {
            string dirWithSlash = batDir.EndsWith(Path.DirectorySeparatorChar)
                ? batDir
                : batDir + Path.DirectorySeparatorChar;
            string s = Regex.Replace(input, @"%~dp0", dirWithSlash.Replace("$", "$$"), RegexOptions.IgnoreCase);
            foreach (var kv in localVars)
            {
                s = Regex.Replace(s, "%" + Regex.Escape(kv.Key) + "%", kv.Value.Replace("$", "$$"), RegexOptions.IgnoreCase);
            }
            return Environment.ExpandEnvironmentVariables(s);
        }

        private static List<string> TokenizeCommandLine(string line)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            bool inQuotes = false;
            bool hadQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    hadQuotes = true;
                }
                else if (char.IsWhiteSpace(ch) && !inQuotes)
                {
                    if (current.Length > 0 || hadQuotes)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        hadQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }

            if (current.Length > 0 || hadQuotes)
                tokens.Add(current.ToString());

            return tokens;
        }

        /// <summary>
        /// Extracts distinguishing non-flag arguments (e.g. ROM / ISO / NSP paths, filenames, or game IDs)
        /// so multiple games sharing the same emulator (Ryujinx, Lichii, Dolphin, etc.) match cleanly.
        /// </summary>
        private static List<string> ExtractSignificantArgTokens(string? rawArgs)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(rawArgs)) return result;

            foreach (string token in TokenizeCommandLine(rawArgs))
            {
                string t = token.Trim().Trim('"');
                if (t.Length < 3) continue;
                if (t.StartsWith("-", StringComparison.Ordinal) || t.StartsWith("/", StringComparison.Ordinal))
                    continue;

                // Prefer matching both the full path and the filename if it looks like a file path (handles relative/quoted paths)
                if (t.Contains('\\') || t.Contains('/'))
                {
                    result.Add(t);
                    string fileName = Path.GetFileName(t);
                    if (!string.IsNullOrWhiteSpace(fileName) && fileName.Length >= 4 &&
                        !result.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                    {
                        result.Add(fileName);
                    }
                }
                else
                {
                    result.Add(t);
                }
            }

            return result;
        }

        // =====================================================================
        // Helpers & Logging
        // =====================================================================

        private static string? SafeGetFullPath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static bool IsProcessAlive(int pid)
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch
            {
                return false;
            }
        }

        private static bool AnyProcessAlive(IEnumerable<int> pids) => pids.Any(IsProcessAlive);

        private static bool IsIgnoredProcessName(string? processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return true;
            return IgnoredProcessNames.Contains(processName.Trim());
        }

        private static string? ExtractSteamAppId(string command, UnifiedGame game, ShelfLaunchTarget target)
        {
            if (command.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase))
            {
                string tail = command.Substring("steam://rungameid/".Length).Trim('/');
                if (int.TryParse(tail, out _)) return tail;
            }

            if (target == ShelfLaunchTarget.Primary &&
                command.StartsWith("steam://", StringComparison.OrdinalIgnoreCase) &&
                game.Platforms.TryGetValue("Steam", out var sp))
            {
                if (!string.IsNullOrEmpty(sp.PlatformGameId) && int.TryParse(sp.PlatformGameId, out _))
                    return sp.PlatformGameId;
                if (!string.IsNullOrEmpty(sp.ExtraInfo) && int.TryParse(sp.ExtraInfo, out _))
                    return sp.ExtraInfo;
            }

            return null;
        }

        private static string? ResolveInstallDirectory(UnifiedGame game, string? steamAppId, string? exePath)
        {
            if (!string.IsNullOrWhiteSpace(steamAppId))
            {
                if (!string.IsNullOrWhiteSpace(game.InstallDirectory) && Directory.Exists(game.InstallDirectory))
                    return game.InstallDirectory;
                return SteamPlatformProvider.TryResolveInstallDirectory(steamAppId);
            }

            if (!string.IsNullOrWhiteSpace(exePath))
            {
                string? exeDir = GetSafeDirectory(exePath);
                if (!string.IsNullOrEmpty(exeDir))
                    return exeDir.TrimEnd(Path.DirectorySeparatorChar);
            }

            if (!string.IsNullOrWhiteSpace(game.InstallDirectory) &&
                Directory.Exists(game.InstallDirectory) &&
                IsSafeGameDirectory(game.InstallDirectory))
            {
                return game.InstallDirectory;
            }

            return null;
        }

        private static string? GetSafeDirectory(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            try
            {
                string? dir = Path.GetDirectoryName(filePath);
                if (string.IsNullOrWhiteSpace(dir) || !IsSafeGameDirectory(dir))
                    return null;
                return NormalizeDirectoryPrefix(dir);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsSafeGameDirectory(string? dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath)) return false;

            try
            {
                string full = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string? root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                    return false;

                string leaf = Path.GetFileName(full);
                if (string.IsNullOrWhiteSpace(leaf) || GenericSystemFolderNames.Contains(leaf))
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeDirectoryPrefix(string dirPath)
        {
            string full = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full + Path.DirectorySeparatorChar;
        }

        private static bool IsSteamAppRunning(string appId)
        {
            try
            {
                using var appKey = Registry.CurrentUser.OpenSubKey($@"Software\Valve\Steam\Apps\{appId}");
                if (appKey?.GetValue("Running") is int running && running != 0)
                    return true;
            }
            catch { }

            return int.TryParse(appId, out int id) && id > 0 && GetSteamRunningAppId() == id;
        }

        private static int GetSteamRunningAppId()
        {
            try
            {
                using var steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (steamKey?.GetValue("RunningAppID") is int runningId && runningId > 0)
                    return runningId;
            }
            catch { }

            return 0;
        }

        private static void WriteLog(string message)
        {
            try
            {
                lock (LogLock)
                {
                    Directory.CreateDirectory(AppConfig.AppDataFolder);
                    if (File.Exists(LogFilePath) && new FileInfo(LogFilePath).Length > MaxLogFileBytes)
                    {
                        string backup = LogFilePath + ".old";
                        if (File.Exists(backup)) File.Delete(backup);
                        File.Move(LogFilePath, backup);
                    }

                    string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
                    File.AppendAllText(LogFilePath, line);
                }
            }
            catch
            {
                // Logging must never break gameplay or UI operations.
            }
        }

        private void SetActiveGame(ActiveGameState? next)
        {
            bool changed;
            lock (_syncLock)
            {
                changed = !string.Equals(_currentActiveGame?.GameId, next?.GameId, StringComparison.OrdinalIgnoreCase)
                       || _currentActiveGame?.Target != next?.Target
                       || (_currentActiveGame == null) != (next == null);
                _currentActiveGame = next;
            }

            if (changed)
            {
                ActiveGameChanged?.Invoke(next);
            }
        }

        private void ScheduleTimer(int dueMs)
        {
            lock (_syncLock)
            {
                if (!_disposed)
                    _pollTimer.Change(dueMs, Timeout.Infinite);
            }
        }

        private void StopTimer()
        {
            lock (_syncLock)
            {
                if (!_disposed)
                    _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        // =====================================================================
        // Win32 Native Process Image Path & Shell Link (.lnk) Interop
        // =====================================================================

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static string? TryGetProcessImagePath(int pid)
        {
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return null;

            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(handle, 0, sb, ref size) && size > 0)
                {
                    return sb.ToString(0, size);
                }
            }
            finally
            {
                CloseHandle(handle);
            }

            return null;
        }

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink
        {
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            int GetIDList(out IntPtr ppidl);
            int SetIDList(IntPtr pidl);
            int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxName);
            int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            int GetHotkey(out ushort pwHotkey);
            int SetHotkey(ushort wHotkey);
            int GetShowCmd(out int piShowCmd);
            int SetShowCmd(int iShowCmd);
            int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            int Resolve(IntPtr hwnd, uint fFlags);
            int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }
    }
}
