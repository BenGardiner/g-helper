using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GHelper.Helpers
{
    public static class ProcessHelper
    {
        private const string ExitEventName = "Global\\GHelperApp-Exit";
        private static EventWaitHandle? exitEvent;
        private static long lastAdmin;

        private static readonly Lazy<bool> _isSystem = new Lazy<bool>(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.IsSystem;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        public static bool IsRunningAsSystem() => _isSystem.Value;

        public static void CheckAlreadyRunning()
        {
            var sec = new EventWaitHandleSecurity();
            sec.AddAccessRule(new EventWaitHandleAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify,
                AccessControlType.Allow));

            bool created = false;
            try
            {
                exitEvent = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, ExitEventName, out created, sec);
            }
            catch
            {
                try { exitEvent = EventWaitHandle.OpenExisting(ExitEventName); }
                catch { }
            }

            if (!created && exitEvent != null)
            {
                try
                {
                    exitEvent.Set();
                    exitEvent.Reset();
                }
                catch (Exception ex)
                {
                    Logger.WriteLine("Broadcast exit failed: " + ex.Message);
                    exitEvent = null;
                }
            }

            using Process currentProcess = Process.GetCurrentProcess();
            Process[] processes = Process.GetProcessesByName(currentProcess.ProcessName);
            try
            {
                if (processes.Length > 1)
                {
                    var failed = new List<Process>();
                    foreach (Process process in processes)
                        if (process.Id != currentProcess.Id)
                        {
                            try
                            {
                                process.Kill();
                            }
                            catch (Exception ex)
                            {
                                Logger.WriteLine($"Can't kill PID {process.Id}: {ex.Message}");
                                failed.Add(process);
                            }
                        }

                    if (failed.Count > 0)
                    {
                        Thread.Sleep(2000);

                        foreach (var p in failed)
                        {
                            bool stillAlive;
                            try { stillAlive = !p.HasExited; }
                            catch { stillAlive = true; }

                            if (stillAlive)
                            {
                                MessageBox.Show(Properties.Strings.AppAlreadyRunningText, Properties.Strings.AppAlreadyRunning, MessageBoxButtons.OK);
                                Environment.Exit(0);
                            }
                        }
                    }
                }
            }
            finally
            {
                foreach (Process p in processes) p.Dispose();
            }

            if (exitEvent != null)
                ThreadPool.RegisterWaitForSingleObject(exitEvent, (_, _) => Application.Exit(), null, Timeout.Infinite, true);
        }

        public static bool IsUserAdministrator()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        // Relaunch arguments: the action token (if any) plus the config
        // hand-off (fork addition). The relaunched instance runs under the
        // admin account, whose own %AppData% is a different profile - without
        // the hand-off it would silently switch to the admin's GHelper
        // config, leaving the caller's settings behind and writing records
        // (like the purge's disabled-task list) where the caller's next
        // unelevated session never looks. So the relaunch also carries the
        // data folder THIS session uses, and the new instance keeps reading
        // and writing the caller's config (see DataFolder / Program.Main).
        // Skipped in portable mode: a config.json next to the exe is already
        // shared by every account, so there is nothing to hand off. If this
        // session itself received a hand-off, its folder is passed on, so
        // chained relaunches stay in the caller's profile too.
        private static string BuildRelaunchArguments(string? param)
        {
            var args = new List<string>();
            if (!string.IsNullOrEmpty(param)) args.Add(param);
            if (!AppConfig.IsPortableConfig)
                args.Add("\"" + DataFolder.ArgPrefix + AppConfig.DataFolderPath + "\"");
            return string.Join(" ", args);
        }

        public static void RunAsAdmin(string? param = null, bool force = false)
        {

            if (Math.Abs(DateTimeOffset.Now.ToUnixTimeMilliseconds() - lastAdmin) < 2000) return;
            lastAdmin = DateTimeOffset.Now.ToUnixTimeMilliseconds();

            // Check if the current user is an administrator
            if (!IsUserAdministrator() || force)
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.UseShellExecute = true;
                startInfo.WorkingDirectory = Environment.CurrentDirectory;
                startInfo.FileName = Application.ExecutablePath;
                startInfo.Arguments = BuildRelaunchArguments(param);
                startInfo.Verb = "runas";
                try
                {
                    Process.Start(startInfo);
                    Application.Exit();
                }
                catch (Exception ex)
                {
                    Logger.WriteLine(ex.Message);
                }
            }
        }

        // Auto-elevate on need, once per feature per process run. The user
        // runs G-Helper unelevated by default (non-admin daily account), so
        // an automatic path that genuinely needs administrator rights should
        // relaunch elevated at the moment of need instead of skipping its
        // work silently. The slate watcher (InputDispatcher) established the
        // discipline; this helper is the shared form of it:
        //
        // - Call ONLY when this instance is unelevated and privileged work
        //   is genuinely pending (the caller checks both first).
        // - The first call for a feature logs the attempt and relaunches
        //   via RunAsAdmin (which exits this instance; the elevated
        //   instance's own state-driven flow performs the pending work, so
        //   nothing is handed over beyond RunAsAdmin's usual arguments -
        //   including the config hand-off). Returns true: the caller must
        //   abandon the privileged work in this instance either way.
        // - Later calls for the same feature return false without
        //   prompting: if the user declined the UAC prompt, the feature
        //   must not nag again this run. The caller logs its own
        //   "skipped" line for that case, naming what did not happen.
        // - The suppression set is deliberately NOT persisted: a declined
        //   prompt mutes auto-elevation only until the next app launch.
        private static readonly HashSet<string> sessionElevateAttempts = new HashSet<string>();

        public static bool ElevateOncePerSession(string feature, string need)
        {
            if (IsUserAdministrator()) return false;

            lock (sessionElevateAttempts)
            {
                if (!sessionElevateAttempts.Add(feature)) return false;
            }

            Logger.WriteLine($"{need}: requesting elevation (single attempt per session; if the prompt is declined, auto-elevation for this is suppressed until restart and the action keeps failing as logged)");
            RunAsAdmin();
            return true;
        }


        public static void KillByName(string name)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        process.Kill();
                        Logger.WriteLine($"Stopped: {process.ProcessName}");
                    }
                    catch (Exception ex)
                    {
                        Logger.WriteLine($"Failed to stop: {process.ProcessName} {ex.Message}");
                    }
                }
            }
            finally
            {
                foreach (var p in processes) p.Dispose();
            }
        }

        public static void KillSmartDisplayControl()
        {
            KillByName("ASUSSmartDisplayControl");
        }

        public static void KillByProcess(Process process)
        {
            try
            {
                process.Kill();
                Logger.WriteLine($"Stopped: {process.ProcessName}");
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Failed to stop: {process.ProcessName} {ex.Message}");
            }
        }

        public static void StopDisableService(string serviceName, string disable = "Disabled")
        {
            try
            {
                string script = $"Get-Service -Name \"{serviceName}\" | Stop-Service -Force -PassThru | Set-Service -StartupType {disable}";
                Logger.WriteLine(script);
                RunCMD("powershell", script);
            }
            catch (Exception ex)
            {
                Logger.WriteLine(ex.ToString());
            }
        }

        public static void StartEnableService(string serviceName, bool automatic = true)
        {
            try
            {
                string script = $"Set-Service -Name \"{serviceName}\" -Status running" + (automatic? " -StartupType Automatic":"");
                Logger.WriteLine(script);
                RunCMD("powershell", script);
            }
            catch (Exception ex)
            {
                Logger.WriteLine(ex.ToString());
            }
        }

        public static string RunCMD(string name, string args, string? directory = null, int timeoutMs = 0)
        {
            using var cmd = new Process();
            cmd.StartInfo.UseShellExecute = false;
            cmd.StartInfo.CreateNoWindow = true;
            cmd.StartInfo.RedirectStandardOutput = true;
            cmd.StartInfo.WindowStyle = ProcessWindowStyle.Hidden;
            cmd.StartInfo.FileName = (name == "powershell") ? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe") : name;
            cmd.StartInfo.Arguments = (name == "powershell") ? "-NoProfile " + args : args;
            if (directory != null) cmd.StartInfo.WorkingDirectory = directory;
            cmd.Start();

            var watch = Stopwatch.StartNew();
            string result;

            if (timeoutMs > 0)
            {
                var readTask = cmd.StandardOutput.ReadToEndAsync();
                if (!readTask.Wait(timeoutMs))
                {
                    try { cmd.Kill(entireProcessTree: true); } catch { }
                    watch.Stop();
                    Logger.WriteLine(name + " " + args);
                    Logger.WriteLine($"{watch.ElapsedMilliseconds} ms: TIMEOUT after {timeoutMs} ms");
                    return string.Empty;
                }
                result = readTask.Result.Replace(Environment.NewLine, " ").Trim(' ');
            }
            else
            {
                result = cmd.StandardOutput.ReadToEnd().Replace(Environment.NewLine, " ").Trim(' ');
            }

            watch.Stop();
            cmd.WaitForExit();
            Logger.WriteLine(name + " " + args);
            Logger.WriteLine(watch.ElapsedMilliseconds + " ms, exit " + cmd.ExitCode + ": " + result);

            return result;
        }

        public static void SetPriority(ProcessPriorityClass priorityClass = ProcessPriorityClass.Normal)
        {
            try
            {
                using (Process p = Process.GetCurrentProcess())
                    p.PriorityClass = priorityClass;
            }
            catch (Exception ex)
            {
                Logger.WriteLine(ex.ToString());
            }
        }


    }
}
