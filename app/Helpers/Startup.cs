using GHelper.Helpers;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;

public class Startup
{

    static string taskName = "GHelper";
    static string chargeTaskName = taskName + "Charge";
    static string strExeFilePath = Application.ExecutablePath.Trim();

    // Whose startup task this instance manages. Normally the account this
    // process runs under. But after a config hand-off (DataFolder.Override -
    // see DataFolder), the process runs under the admin account while the
    // session, the config and the user all belong to the CALLING account:
    // an elevated instance that read or registered the startup task under
    // its own identity would show and manage the admin's task instead - the
    // Settings checkbox would appear to lose the user's setting, and
    // ticking it would register a task for the admin's logon. So when a
    // hand-off names a different account, every startup-task operation
    // below targets the calling user, and Schedule() registers their task
    // unelevated (interactive, LUA) - exactly what they would get by
    // ticking the box in their own unelevated session. With no hand-off
    // (or an unresolvable one) the identity is the process account and
    // behaviour is unchanged from stock.
    static string? targetSid;
    static string? targetAccount;
    static bool targetIsCaller;
    static bool targetResolved;
    static readonly object targetLock = new object();

    static string TargetSid { get { ResolveTargetIdentity(); return targetSid!; } }
    static string TargetAccount { get { ResolveTargetIdentity(); return targetAccount!; } }
    static bool TargetIsCaller { get { ResolveTargetIdentity(); return targetIsCaller; } }

    static string userTaskName => taskName + "_" + TargetSid;

    static void ResolveTargetIdentity()
    {
        lock (targetLock)
        {
            if (targetResolved) return;
            targetResolved = true;

            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            targetSid = current.User.Value;
            targetAccount = current.Name;
            targetIsCaller = false;

            if (DataFolder.Override is null) return;

            string? callerSid = ResolveCallerSid();
            if (callerSid is null)
            {
                Logger.WriteLine("Startup task: could not resolve the calling user from the handed-off config folder; using the current account");
                return;
            }
            if (string.Equals(callerSid, targetSid, StringComparison.OrdinalIgnoreCase)) return;

            string callerAccount = callerSid;
            try { callerAccount = new SecurityIdentifier(callerSid).Translate(typeof(NTAccount)).Value; } catch { }
            targetSid = callerSid;
            targetAccount = callerAccount;
            targetIsCaller = true;
            Logger.WriteLine($"Startup task: using calling user {callerAccount} (config hand-off)");
        }
    }

    // The calling user behind a config hand-off. Primary source: the
    // handed-off data folder lives in the caller's profile
    // (<profile>\AppData\Roaming\GHelper), and ProfileList maps profile
    // paths to SIDs. Fallback: the owner of this interactive session.
    static string? ResolveCallerSid()
    {
        try
        {
            string folder = DataFolder.Override!.TrimEnd('\\');
            string? profile = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(folder)));
            if (profile is not null)
            {
                using RegistryKey? profileList = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
                if (profileList is not null)
                {
                    foreach (string sub in profileList.GetSubKeyNames())
                    {
                        using RegistryKey? entry = profileList.OpenSubKey(sub);
                        if (entry?.GetValue("ProfileImagePath") is string imagePath &&
                            string.Equals(Environment.ExpandEnvironmentVariables(imagePath).TrimEnd('\\'), profile, StringComparison.OrdinalIgnoreCase))
                            return sub;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.WriteLine("Startup task: profile lookup for the calling user failed: " + ex.Message);
        }

        try
        {
            string? user = QuerySessionString(WtsUserName);
            string? domain = QuerySessionString(WtsDomainName);
            if (!string.IsNullOrEmpty(user))
            {
                NTAccount account = string.IsNullOrEmpty(domain) ? new NTAccount(user) : new NTAccount(domain, user);
                return ((SecurityIdentifier)account.Translate(typeof(SecurityIdentifier))).Value;
            }
        }
        catch (Exception ex)
        {
            Logger.WriteLine("Startup task: session lookup for the calling user failed: " + ex.Message);
        }

        return null;
    }

    const int WtsUserName = 5;
    const int WtsDomainName = 7;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr memory);

    static string? QuerySessionString(int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, Process.GetCurrentProcess().SessionId, infoClass, out IntPtr buffer, out _))
            return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    static Microsoft.Win32.TaskScheduler.Task? GetUserTask(TaskService taskService)
    {
        try
        {
            var task = taskService.GetTask(userTaskName);
            if (task != null) return task;

            var legacy = taskService.GetTask(taskName);
            var owner = legacy?.Definition.Principal.UserId ?? "";
            if (owner == TargetSid ||
                string.Equals(owner.Split('\\').Last(), TargetAccount.Split('\\').Last(), StringComparison.OrdinalIgnoreCase))
                return legacy;
        }
        catch (Exception e)
        {
            Logger.WriteLine("Can't read startup task: " + e.Message);
        }

        return null;
    }

    public static bool IsScheduled()
    {
        try
        {
            using (TaskService taskService = new TaskService())
                return GetUserTask(taskService) != null;
        }
        catch (Exception e)
        {
            Logger.WriteLine("Can't check startup task status: " + e.Message);
            return false;
        }
    }

    public static void ReScheduleAdmin()
    {
        if (ProcessHelper.IsUserAdministrator() && IsScheduled())
        {
            UnSchedule();
            Schedule();
        }
    }

    public static void StartupCheck()
    {
        using (TaskService taskService = new TaskService())
        {
            var task = GetUserTask(taskService);
            if (task != null)
            {
                try
                {
                    string action = task.Definition.Actions.FirstOrDefault()!.ToString().Trim();
                    bool needsReschedule = false;

                    if (!strExeFilePath.Equals(action, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!File.Exists(action))
                        {
                            Logger.WriteLine("Startup file doesn't exist: " + action);
                            needsReschedule = true;
                        }
                        else
                        {
                            try
                            {
                                var currentVer = Assembly.GetEntryAssembly().GetName().Version;
                                var fv = FileVersionInfo.GetVersionInfo(action).FileVersion.Split('.');
                                var scheduledVer = new Version(
                                    int.Parse(fv[0]),
                                    fv.Length > 1 ? int.Parse(fv[1]) : 0,
                                    fv.Length > 2 ? int.Parse(fv[2]) : 0,
                                    fv.Length > 3 ? int.Parse(fv[3]) : 0
                                );
                                if (currentVer > scheduledVer)
                                {
                                    Logger.WriteLine($"Startup file is older {scheduledVer}, current is {currentVer}");
                                    needsReschedule = true;
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.WriteLine("Can't compare assembly versions: " + ex.Message);
                            }
                        }
                    }

                    if (needsReschedule)
                    {
                        if (task.Definition.Principal.RunLevel == TaskRunLevel.Highest && !ProcessHelper.IsUserAdministrator())
                        {
                            ProcessHelper.RunAsAdmin();
                            return;
                        }
                        Logger.WriteLine("Rescheduling to: " + strExeFilePath);
                        UnSchedule();
                        Schedule();
                    }
                }
                catch (Exception ex)
                {
                    Logger.WriteLine($"Can't check startup task: {ex.Message}");
                }

                if (taskService.RootFolder.AllTasks.FirstOrDefault(t => t.Name == chargeTaskName) == null) ScheduleCharge();

            }
        }
    }

    public static void UnscheduleCharge()
    {
        using (TaskService taskService = new TaskService())
        {
            try
            {
                taskService.RootFolder.DeleteTask(chargeTaskName);
            }
            catch (Exception e)
            {
                Logger.WriteLine("Can't remove charge limit task: " + e.Message);
            }
        }
    }

    public static void ScheduleCharge()
    {

        if (strExeFilePath is null) return;

        using (TaskDefinition td = TaskService.Instance.NewTask())
        {
            td.RegistrationInfo.Description = "G-Helper Charge Limit";
            td.Triggers.Add(new BootTrigger());
            td.Triggers.Add(new EventTrigger
            {
                Subscription = "<QueryList><Query Id='0' Path='System'><Select Path='System'>*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27]]</Select></Query></QueryList>"
            }); 
            td.Actions.Add(strExeFilePath, "charge");

            td.Principal.UserId = "SYSTEM";
            td.Principal.LogonType = TaskLogonType.ServiceAccount;
            td.Principal.RunLevel = TaskRunLevel.Highest;

            td.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
            td.Settings.StopIfGoingOnBatteries = false;
            td.Settings.DisallowStartIfOnBatteries = false;
            td.Settings.ExecutionTimeLimit = TimeSpan.FromSeconds(30);

            try
            {
                TaskService.Instance.RootFolder.RegisterTaskDefinition(chargeTaskName, td);
                Logger.WriteLine("Charge limit task scheduled: " + strExeFilePath);
            }
            catch (Exception e)
            {
                Logger.WriteLine("Can't create a charge limit task: " + e.Message);
            }
        }
    }

    public static void Schedule()
    {

        using (TaskDefinition td = TaskService.Instance.NewTask())
        {

            td.RegistrationInfo.Description = "G-Helper Auto Start";
            td.Triggers.Add(new LogonTrigger { UserId = TargetAccount, Delay = TimeSpan.FromSeconds(1) });
            // ConsoleConnect = fast user switch back; no SessionUnlock, it fires on every unlock
            td.Triggers.Add(new SessionStateChangeTrigger { StateChange = TaskSessionStateChangeType.ConsoleConnect, UserId = TargetAccount, Delay = TimeSpan.FromSeconds(1) });
            td.Actions.Add(strExeFilePath);

            td.Principal.LogonType = TaskLogonType.InteractiveToken;
            if (TargetIsCaller)
            {
                // Registering the calling user's task from their elevated
                // instance: name them as the principal and keep the task
                // unelevated, exactly as their own tick of the box would.
                td.Principal.UserId = TargetSid;
                td.Principal.RunLevel = TaskRunLevel.LUA;
            }
            else if (ProcessHelper.IsUserAdministrator())
                td.Principal.RunLevel = TaskRunLevel.Highest;

            td.Settings.StopIfGoingOnBatteries = false;
            td.Settings.DisallowStartIfOnBatteries = false;
            td.Settings.ExecutionTimeLimit = TimeSpan.Zero;

            try
            {
                TaskService.Instance.RootFolder.RegisterTaskDefinition(userTaskName, td);
                Logger.WriteLine("Startup task scheduled: " + strExeFilePath);
            }
            catch (Exception ex)
            {
                Logger.WriteLine("Can't create startup task: " + ex.Message);
                if (ProcessHelper.IsUserAdministrator())
                    MessageBox.Show("Can't create a start up task. Try running Task Scheduler by hand and manually deleting GHelper task if it exists there.", "Scheduler Error", MessageBoxButtons.OK);
                else
                    ProcessHelper.RunAsAdmin();
            }
        }

        ScheduleCharge();

    }

    public static void UnSchedule()
    {
        using (TaskService taskService = new TaskService())
        {
            try
            {
                taskService.RootFolder.DeleteTask(userTaskName, false);
                if (GetUserTask(taskService) != null) taskService.RootFolder.DeleteTask(taskName);
            }
            catch (Exception)
            {
                if (ProcessHelper.IsUserAdministrator())
                    MessageBox.Show("Can't remove task. Try running Task Scheduler by hand and manually deleting GHelper task if it exists there.", "Scheduler Error", MessageBoxButtons.OK);
                else
                    ProcessHelper.RunAsAdmin();
            }
        }

        UnscheduleCharge();
    }
}
