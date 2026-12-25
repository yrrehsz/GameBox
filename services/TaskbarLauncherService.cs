using System;
using System.Diagnostics;
using System.IO;
using GameBox.Library;

namespace GameBox.Services
{
    /// <summary>
    /// Generates and compiles the lightweight taskbar launcher executable inside
    /// <see cref="AppConfig.SharedMediaFolder"/> (<c>C:\ProgramData\GameBox\GameBox.exe</c>,
    /// falling back to <see cref="AppConfig.AppDataFolder"/>) so all Windows users on the same PC
    /// can pin the exact same launcher to the Windows Taskbar to toggle or launch GameBox.
    /// </summary>
    internal static class TaskbarLauncherService
    {
        private const string CompilerPath = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";
        private const string OutputExeName = "GameBox.exe";
        private const string TempSourceName = "GameBox.cs";

        public static string LauncherExePath => Path.Combine(AppConfig.SharedMediaFolder, OutputExeName);

        /// <summary>
        /// Ensures the taskbar shim executable exists and is newer than the main executable,
        /// silently recompiling it if needed without opening Windows Explorer.
        /// </summary>
        public static void TryEnsureLauncherBuilt()
        {
            try
            {
                if (!File.Exists(CompilerPath)) return;

                string mainExePath = WindowsStartupService.GetExecutablePath();
                bool needsBuild = !File.Exists(LauncherExePath) ||
                                  (File.Exists(mainExePath) &&
                                   File.GetLastWriteTimeUtc(LauncherExePath) < File.GetLastWriteTimeUtc(mainExePath));

                if (needsBuild)
                {
                    BuildLauncher();
                }
            }
            catch
            {
                // Non-fatal at startup; explicit pin action surfaces any compiler errors.
            }
        }

        /// <summary>
        /// Compiles the taskbar shim executable into <see cref="AppConfig.AppDataFolder"/>
        /// and selects it in Windows Explorer for pinning.
        /// </summary>
        public static void CreateAndRevealLauncher()
        {
            BuildLauncher();
            Process.Start("explorer.exe", $"/select,\"{LauncherExePath}\"");
        }

        private static void BuildLauncher()
        {
            if (!File.Exists(CompilerPath))
            {
                throw new FileNotFoundException($"C# compiler not found at '{CompilerPath}'.", CompilerPath);
            }

            Directory.CreateDirectory(AppConfig.SharedMediaFolder);

            string tempCsPath = Path.Combine(Path.GetTempPath(), TempSourceName);
            string tempIconPath = Path.Combine(Path.GetTempPath(), "GameBox_app_icon.ico");
            string currentExePath = WindowsStartupService.GetExecutablePath();

            string sourceCode = BuildLauncherSource(currentExePath, IpcSignalListener.ToggleSignalName);

            try
            {
                File.WriteAllText(tempCsPath, sourceCode);

                // Extract the embedded app icon to a temp file so csc.exe can embed it into the launcher exe
                bool hasIcon = TryExtractEmbeddedAppIcon(tempIconPath);
                string iconArg = hasIcon ? $"/win32icon:\"{tempIconPath}\" " : string.Empty;

                using Process? compiler = Process.Start(new ProcessStartInfo
                {
                    FileName = CompilerPath,
                    Arguments = $"/target:winexe {iconArg}/out:\"{LauncherExePath}\" \"{tempCsPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });

                compiler?.WaitForExit();
                if (compiler == null || compiler.ExitCode != 0)
                {
                    throw new InvalidOperationException($"Failed to compile taskbar launcher (exit code: {compiler?.ExitCode}).");
                }
            }
            finally
            {
                try { if (File.Exists(tempCsPath)) File.Delete(tempCsPath); } catch { }
                try { if (File.Exists(tempIconPath)) File.Delete(tempIconPath); } catch { }
            }
        }

        private static bool TryExtractEmbeddedAppIcon(string destPath)
        {
            try
            {
                var uri = new Uri("pack://application:,,,/assets/icons/app/app_icon.ico", UriKind.Absolute);
                var sri = System.Windows.Application.GetResourceStream(uri);
                if (sri?.Stream == null) return false;

                using var src = sri.Stream;
                using var dst = File.Create(destPath);
                src.CopyTo(dst);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string BuildLauncherSource(string mainExePath, string toggleSignalName)
        {
            return $@"
using System.Threading;
using System.Diagnostics;
class Program {{
    static void Main() {{
        EventWaitHandle s;
        if (EventWaitHandle.TryOpenExisting(""{toggleSignalName}"", out s)) {{
            s.Set();
        }} else {{
            Process.Start(new ProcessStartInfo {{ FileName = @""{mainExePath}"", UseShellExecute = true }});
        }}
    }}
}}";
        }
    }
}
