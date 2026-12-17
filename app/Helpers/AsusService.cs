using GHelper.Ally;
using System.Diagnostics;
using System.Management;

namespace GHelper.Helpers
{
    public static class AsusService
    {

        static List<string> services = new() {
                "ArmouryCrateControlInterface",
                "ArmouryCrateProArtService",
                "AsHidService",
                "ASUSOptimization",
                "AsusAppService",
                "ASUSLinkNear",
                "ASUSLinkRemote",
                "ASUSSoftwareManager",
                "ASUSLiveUpdateAgent",
                "ASUSSwitch",
                "ASUSSystemAnalysis",
                "ASUSSystemDiagnosis",
                "ASUSXGMobileService",
                "AsusCertService",
                // Expanded Stop: the two Armoury Crate ecosystem services that
                // the stock Stop list missed (both are in the purge list below;
                // sourcing for both names is documented there). They sit in the
                // ungated list, not servicesAC, so Stop stops them without
                // requiring stop_ac, and Start re-enables them on toggle-back.
                // "GameSDK Service" contains a space, which is why Stop/Start
                // below go through WMI instead of the PowerShell-string helper
                // (see the Purge comment: that helper failed on this name in
                // the first hardware test, with stderr discarded).
                // The ROG Live service is listed under both spellings — see
                // the purge comment for the hardware finding behind that.
                "ROGLiveService",
                "ROG Live Service",
                "GameSDK Service"
        };

        //"AsusPTPService",

        static List<string> servicesAC = new() {
                "ArmouryCrateSEService",
                "ArmouryCrateService",
                "LightingService",
        };

        // Phase-2 fork addition: the exact purge set from the ASUS-Free Setup guide
        // (files/ASUS_FREE_SETUP.md §1/§4) — the six SCI v3 services, the Armoury Crate
        // Control Interface service, the three Armoury Crate core services, and the
        // GameSDK service from the Armoury Crate Full Package's SDK set.
        // Most of these key names are already used in the lists above. The ROG Live
        // service is listed under BOTH spellings, "ROGLiveService" and
        // "ROG Live Service". The unspaced form came from ASUS's installer manifest
        // component name (AppSetup.ini: APP-ROGLiveService), but that is not the
        // service name: on a Flow Z13 GZ302EA the installed service's Name is
        // literally "ROG Live Service" (hardware test 2026-12-04 — the purge found
        // 10 of 11 services and left this one Running/Automatic, and
        // sc query ROGLiveService returns 1060, does not exist). Other Armoury
        // Crate installer versions may register the unspaced form instead, so both
        // spellings are listed and whichever is installed is the one matched.
        // "GameSDK Service"
        // is verified from the extracted GameSDK.msi in the Full Package's SDK set:
        // its CustomAction table registers the service with GameSDK.exe -install and
        // starts/stops it via sc start/stop "GameSDK Service", so the key name really
        // does contain a space.
        // ATKWMIACPIIO (AsusWmiAcpi.sys) is deliberately NOT here: it is a kernel
        // driver, not a user-mode service, and G-Helper depends on it.
        static List<string> purgeServices = new() {
                "ASUSOptimization",
                "ASUSSoftwareManager",
                "ASUSSystemDiagnosis",
                "ASUSSystemAnalysis",
                "AsusAppService",
                "ASUSSwitch",
                "ArmouryCrateControlInterface",
                "ArmouryCrateService",
                "ROGLiveService",
                "ROG Live Service",
                "LightingService",
                "GameSDK Service",
                // Added 2026-12-14 (user decision): a post-purge hardware
                // inventory on the Flow Z13 GZ302EA (NFORM) found these
                // still Running/Auto after the purge above - the Aura
                // Wallpaper service, the three GlideX services and the
                // ScreenXpert host service - while the ASUS Update
                // services were still armed ("asus" Stopped/Auto,
                // "asusm" Stopped/Manual). All are ASUS app-layer
                // services that nothing in G-Helper replaces.
                "Aura Wallpaper Service",
                "asus",
                "asusm",
                "GlideXService",
                "GlideXServiceExt",
                "GlideXRemoteService",
                "AsusScreenXpertHostService",
        };

        public static IReadOnlyList<string> PurgeServices => purgeServices;

        private static bool IsRunning(string name)
        {
            var procs = Process.GetProcessesByName(name);
            try { return procs.Length > 0; }
            finally { foreach (var p in procs) p.Dispose(); }
        }

        public static bool IsAsusOptimizationRunning() => IsRunning("AsusOptimization");

        public static bool IsArmouryRunning()
        {
            var acService = IsRunning("ArmouryCrate.Service");
            var lightingService = IsRunning("LightingService");
            Logger.WriteLine($"AC Service: {acService}, Lighting Service: {lightingService}");
            return acService || lightingService;
        }

        public static void RunArmouryUninstaller()
        {
            Process.Start(new ProcessStartInfo("https://dlcdnets.asus.com/pub/ASUS/mb/14Utilities/Armoury_Crate_Uninstall_Tool.zip") { UseShellExecute = true });
        }

        public static bool IsOSDRunning() => IsRunning("AsusOSD");


        private static Dictionary<string, string> GetServiceStates()
        {
            var names = AppConfig.IsStopAC() ? services.Concat(servicesAC) : services;
            var states = new Dictionary<string, string>();
            try
            {
                string filter = string.Join(" OR ", names.Select(name => $"Name='{name}'"));
                using var searcher = new ManagementObjectSearcher($"SELECT Name, State FROM Win32_Service WHERE {filter}");
                foreach (ManagementObject mo in searcher.Get())
                    states[(string)mo["Name"]] = (string)mo["State"];
            }
            catch (Exception ex)
            {
                Logger.WriteLine(ex.Message);
            }
            return states;
        }

        private static List<string> GetRunningServices()
        {
            return GetServiceStates().Where(s => s.Value != "Stopped").Select(s => s.Key).ToList();
        }

        public static int GetRunningCount()
        {
            return GetRunningServices().Count;
        }


        public static void StopAsusServices()
        {
            foreach (string service in GetRunningServices())
            {
                // WMI, not the PowerShell-string helper: a service name with a
                // space ("GameSDK Service") is passed as a query value here,
                // not interpolated into a command line. AC services keep the
                // stock Manual start mode; everything else is Disabled, as
                // before. Failures are logged (stock silently discarded them).
                string? error = StopDisableServiceWmi(service, servicesAC.Contains(service) ? "Manual" : "Disabled");
                if (error != null) Logger.WriteLine($"Stop {service}: {error}");
            }

            if (GetRunningCount() == 0) AppConfig.Set("services_disabled", 1);

            if (AppConfig.IsAlly()) AllyControl.ApplyMode((ControllerMode)AppConfig.Get("controller_mode", (int)ControllerMode.Auto), true);
        }

        public static void StartAsusServices()
        {
            AppConfig.Set("services_disabled", 0);
            foreach (string service in GetServiceStates().Keys)
            {
                // WMI for the same space-in-name reason as Stop above.
                string? error = StartEnableServiceWmi(service);
                if (error != null) Logger.WriteLine($"Start {service}: {error}");
            }

            // Phase-2 fork addition: re-enable the scheduled tasks the purge
            // disabled (recorded in "purged_tasks" at purge time, see
            // DisablePurgeCompanionTasks). No record -> no-op.
            EnableRecordedPurgedTasks();
        }

        // Phase-2 fork addition: states of the purge-list services that are actually
        // installed (name -> State / StartMode), same WMI pattern as GetServiceStates.
        public static Dictionary<string, (string State, string StartMode)> GetPurgeServiceStates()
        {
            var states = new Dictionary<string, (string State, string StartMode)>();
            try
            {
                string filter = string.Join(" OR ", purgeServices.Select(name => $"Name='{name}'"));
                using var searcher = new ManagementObjectSearcher($"SELECT Name, State, StartMode FROM Win32_Service WHERE {filter}");
                foreach (ManagementObject mo in searcher.Get())
                    states[(string)mo["Name"]] = ((string)mo["State"], (string)mo["StartMode"]);
            }
            catch (Exception ex)
            {
                Logger.WriteLine(ex.Message);
            }
            return states;
        }

        // Phase-2 fork addition: stop + disable every installed purge-list service
        // (stop+disable only, never delete — matches the guide's reversible purge),
        // then verify the outcome per service instead of trusting the stop command:
        // a service counts as purged only when WMI reports it Stopped and Disabled.
        // Returns one (name, purged, detail) result per installed purge-list
        // service; detail carries the failure reason for the results dialog.
        //
        // The stop/disable is done in-process over WMI, NOT via
        // ProcessHelper.StopDisableService. That helper interpolates the service
        // name into a powershell.exe command line, and in the first hardware
        // test (2026-10-23) the only purge-list name containing a space -
        // "GameSDK Service" - came back FAILED while every spaceless name
        // succeeded, with no reason shown (the shell round-trip also discards
        // stderr). WMI takes the name as a query value - no command line to
        // quote - and a nonzero return code lands in detail instead of
        // vanishing.
        public static List<(string Name, bool Purged, string? Detail)> PurgeAsusServices()
        {
            var before = GetPurgeServiceStates();
            var errors = new Dictionary<string, string>();

            foreach (string service in purgeServices)
            {
                if (!before.TryGetValue(service, out var state)) continue; // not installed
                if (state.State == "Stopped" && state.StartMode == "Disabled") continue; // already purged
                string? error = StopDisableServiceWmi(service);
                if (error != null)
                {
                    errors[service] = error;
                    Logger.WriteLine($"Purge {service}: {error}");
                }
            }

            // StopService only requests the stop; the state settles
            // asynchronously. Poll briefly so the verification below reads the
            // settled state rather than a mid-stop snapshot.
            var after = GetPurgeServiceStates();
            for (int i = 0; i < 20; i++)
            {
                bool settled = true;
                foreach (string service in purgeServices)
                {
                    if (!before.ContainsKey(service) || errors.ContainsKey(service)) continue;
                    if (!(after.TryGetValue(service, out var st) && st.State == "Stopped" && st.StartMode == "Disabled")) { settled = false; break; }
                }
                if (settled) break;
                Thread.Sleep(500);
                after = GetPurgeServiceStates();
            }

            var results = new List<(string Name, bool Purged, string? Detail)>();
            foreach (string service in purgeServices)
            {
                if (!before.ContainsKey(service)) continue;
                bool purged = after.TryGetValue(service, out var state) && state.State == "Stopped" && state.StartMode == "Disabled";
                string? detail = null;
                if (purged)
                {
                    Logger.WriteLine($"Purge {service}: stopped and disabled");
                }
                else
                {
                    detail = errors.TryGetValue(service, out var e) ? e : "now " + (after.TryGetValue(service, out var now) ? now.State + " / " + now.StartMode : "unknown");
                    Logger.WriteLine($"Purge {service}: FAILED — {detail}");
                }
                results.Add((service, purged, detail));
            }
            return results;
        }

        // Phase-2 fork addition: the purge also disables the purged services'
        // companion scheduled tasks. Hardware evidence (2026-12-04, GZ302EA):
        // after the service purge and a reboot, the ArmourySocketServer logon
        // task still fired and demanded elevation - its launcher
        // (TaskSchedulerTool_ArmourySocketServer.exe) is a scheduled task, not
        // a service, so the service-only purge left it behind. The user
        // decided purge must disable the companions too, scoped to the purged
        // components plus that socket task.
        //
        // A task counts as a companion when ANY of its action executable paths
        // contains one of purgeTaskPathMarkers (the component folders of the
        // purged SCI services and of the Armoury socket server), OR its name
        // starts with one of purgeTaskNamePrefixes. Task names carry
        // per-machine GUID suffixes ("ASUS Optimization 36D18D69AFC3",
        // "AsusSystemAnalysis_754F3273-0563-4F20-B12F-826510B07474"), so names
        // are prefix-matched, never matched in full.
        //
        // Scope note (updated 2026-12-14, user decision): the ASUS Update
        // tasks (ASUSUpdateTaskMachineCore/UA) are NOW in scope - the
        // "asus"/"asusm" services joined the purge list the same day, which
        // removed the original reason for excluding their tasks. The same
        // expansion adds the companion folders of the newly purged
        // components (GlideX, ScreenXpert, Aura Wallpaper), the ArmouryDevice
        // framework folder (its AcPowerNotification task still ran after the
        // service purge), and the P508PowerAgent_sdk task by name.
        // ("ScanForUpdatesAsUser" stays out: it is a Microsoft InstallService
        // task, not an ASUS one.) The display/hotplug utilities (ASUS Monitor
        // Control, ASUSSmartDisplayControl, ASUS Hotplug Controller) remain
        // deliberately out of scope - they are not companions of any purged
        // service and G-Helper does not replace them (user reaffirmed
        // 2026-12-14).
        // The spaced prefix "ASUS Update Checker" (the ASUSSoftwareManager
        // companion) cannot collide with "ASUSUpdateTask..." - the space is
        // part of the prefix.
        static readonly string[] purgeTaskPathMarkers = {
                "\\ASUSOptimization\\",
                "\\ASUSSoftwareManager\\",
                "\\ASUSSystemAnalysis\\",
                "\\ASUSSystemDiagnosis\\",
                "\\ArmourySocketServer\\",
                "\\ASUS\\Update\\",
                "\\GlideX\\",
                "\\AsusScreenXpert\\",
                "\\Aura Wallpaper Service\\",
                "\\ArmouryDevice\\",
        };

        static readonly string[] purgeTaskNamePrefixes = {
                "ArmourySocketServer",
                "AsusOptimization",
                "ASUS Optimization",
                "AsusSystemAnalysis",
                "AsusSystemDiagnosis",
                "ASUS Update Checker",
                "ASUSUpdateTask",
                "AcPowerNotification",
                "P508PowerAgent_sdk",
        };

        // One enumerated scheduled task, carried in a concrete type end to
        // end. This must NOT be a (named) ValueTuple: tuple element names
        // are compile-time sugar only - the runtime type is
        // ValueTuple<...> with Item1..ItemN fields - so the moment a tuple
        // flows through a dynamic call site (as the COM results here do),
        // member access like .Name fails at runtime with "does not contain
        // a definition for 'Name'", and dotnet build cannot catch it. That
        // is exactly what the first hardware run of the task purge hit
        // (2026-12-04): enumeration threw, no tasks were listed or
        // disabled. Only the COM task object itself stays dynamic - COM
        // member access through dynamic is the intended use.
        private sealed class ScheduledTaskInfo
        {
            public ScheduledTaskInfo(dynamic task, string path, string name, bool enabled, List<string> actionPaths)
            {
                Task = task;
                Path = path;
                Name = name;
                Enabled = enabled;
                ActionPaths = actionPaths;
            }

            public dynamic Task { get; }
            public string Path { get; }
            public string Name { get; }
            public bool Enabled { get; }
            public List<string> ActionPaths { get; }
        }

        // Public typed views of the task flow for the purge dialog
        // (Extra.PurgeServices): a matched companion task, and the
        // per-task outcome of a purge run.
        public sealed class PurgeTaskInfo
        {
            public PurgeTaskInfo(string path, string name, bool enabled)
            {
                Path = path;
                Name = name;
                Enabled = enabled;
            }

            public string Path { get; }
            public string Name { get; }
            public bool Enabled { get; }
        }

        public sealed class PurgeTaskResult
        {
            public PurgeTaskResult(string name, bool disabled, string? detail)
            {
                Name = name;
                Disabled = disabled;
                Detail = detail;
            }

            public string Name { get; }
            public bool Disabled { get; }
            public string? Detail { get; }

            public void Deconstruct(out string name, out bool disabled, out string? detail)
            {
                name = Name;
                disabled = Disabled;
                detail = Detail;
            }
        }

        // Task Scheduler access is in-process COM (Schedule.Service) - the
        // same no-shell-out stance as the WMI service control in this file:
        // no PowerShell and no schtasks.exe command line for a task name to
        // be quoted into. Everything runs in the already-elevated purge flow.
        // The COM objects are passed around as object (and cast to dynamic
        // only at the exact member-access sites) so that every call between
        // the helpers below binds statically - passing a dynamic argument
        // would make the whole call dynamic and hand back dynamic results.
        private static object ConnectTaskScheduler()
        {
            var progId = Type.GetTypeFromProgID("Schedule.Service");
            if (progId == null) throw new InvalidOperationException("Task Scheduler COM (Schedule.Service) is not available");
            dynamic scheduler = Activator.CreateInstance(progId);
            scheduler.Connect();
            return scheduler;
        }

        private static List<ScheduledTaskInfo> CollectScheduledTasks(object scheduler)
        {
            var tasks = new List<ScheduledTaskInfo>();
            dynamic dynScheduler = scheduler;
            CollectScheduledTasks((object)dynScheduler.GetFolder("\\"), tasks);
            return tasks;
        }

        private static void CollectScheduledTasks(object folderObject, List<ScheduledTaskInfo> tasks)
        {
            dynamic folder = folderObject;
            foreach (dynamic task in folder.GetTasks(1)) // 1 = TASK_ENUM_HIDDEN, include hidden tasks
            {
                try
                {
                    var actionPaths = new List<string>();
                    try
                    {
                        foreach (dynamic action in task.Definition.Actions)
                            if ((int)action.Type == 0) // TASK_ACTION_EXEC; only exec actions carry a Path
                                actionPaths.Add((string)action.Path);
                    }
                    catch { /* a task with an unreadable definition can still match by name */ }
                    tasks.Add(new ScheduledTaskInfo(task, (string)task.Path, (string)task.Name, (bool)task.Enabled, actionPaths));
                }
                catch (Exception ex)
                {
                    Logger.WriteLine($"Scheduled task enumeration: {ex.Message}");
                }
            }
            foreach (dynamic subFolder in folder.GetFolders(0))
                CollectScheduledTasks((object)subFolder, tasks);
        }

        private static bool IsPurgeCompanionTask(string name, List<string> actionPaths)
        {
            foreach (string prefix in purgeTaskNamePrefixes)
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string path in actionPaths)
                foreach (string marker in purgeTaskPathMarkers)
                    if (path.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Companion scheduled tasks currently on the machine (matched by the
        // rule above), with full task path and enabled state. Error is
        // non-null when enumeration itself failed; callers treat the task
        // step as failed then, never the whole purge.
        public static (List<PurgeTaskInfo> Tasks, string? Error) GetPurgeCompanionTasks()
        {
            try
            {
                var matched = new List<PurgeTaskInfo>();
                foreach (var t in CollectScheduledTasks(ConnectTaskScheduler()))
                    if (IsPurgeCompanionTask(t.Name, t.ActionPaths))
                        matched.Add(new PurgeTaskInfo(t.Path, t.Name, t.Enabled));
                return (matched, null);
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Purge companion tasks: {ex.Message}");
                return (new List<PurgeTaskInfo>(), ex.Message);
            }
        }

        // Disables every enabled companion task, verifying each against a
        // fresh enumeration afterwards - the same verify-after-write
        // discipline as the service purge. The full paths of the tasks this
        // call actually disabled are merged into the "purged_tasks" AppConfig
        // record so Start re-enables exactly what purge disabled (see
        // EnableRecordedPurgedTasks). An enumeration failure is reported via
        // Error with no results; the service purge is unaffected either way.
        public static (List<PurgeTaskResult> Results, string? Error) DisablePurgeCompanionTasks()
        {
            var results = new List<PurgeTaskResult>();
            object scheduler;
            List<ScheduledTaskInfo> matched;
            try
            {
                scheduler = ConnectTaskScheduler();
                var all = CollectScheduledTasks(scheduler);
                matched = all.Where(t => t.Enabled && IsPurgeCompanionTask(t.Name, t.ActionPaths)).ToList();
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Purge companion tasks: {ex.Message}");
                return (results, ex.Message);
            }

            var errors = new Dictionary<string, string>();
            foreach (var t in matched)
            {
                try { t.Task.Enabled = false; }
                catch (Exception ex)
                {
                    errors[t.Path] = ex.Message;
                    Logger.WriteLine($"Purge task {t.Path}: {ex.Message}");
                }
            }

            var after = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var t in CollectScheduledTasks(scheduler))
                    after[t.Path] = t.Enabled;
            }
            catch (Exception ex)
            {
                return (results, ex.Message);
            }

            var newlyDisabled = new List<string>();
            foreach (var t in matched)
            {
                bool disabled = after.TryGetValue(t.Path, out var enabled) && !enabled;
                string? detail = null;
                if (disabled)
                {
                    newlyDisabled.Add(t.Path);
                    Logger.WriteLine($"Purge task {t.Path}: disabled");
                }
                else
                {
                    detail = errors.TryGetValue(t.Path, out var e) ? e : "still enabled";
                    Logger.WriteLine($"Purge task {t.Path}: FAILED — {detail}");
                }
                results.Add(new PurgeTaskResult(t.Name, disabled, detail));
            }

            if (newlyDisabled.Count > 0)
            {
                var recorded = GetRecordedPurgedTasks();
                foreach (string path in newlyDisabled)
                    if (!recorded.Contains(path, StringComparer.OrdinalIgnoreCase)) recorded.Add(path);
                SetRecordedPurgedTasks(recorded);
            }
            return (results, null);
        }

        // The "purged_tasks" record: full paths of the tasks purge disabled.
        // Task names cannot contain '|', so it is a safe separator.
        private static List<string> GetRecordedPurgedTasks()
        {
            string? saved = AppConfig.GetString("purged_tasks");
            if (string.IsNullOrWhiteSpace(saved)) return new List<string>();
            return saved.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        private static void SetRecordedPurgedTasks(List<string> paths)
        {
            if (paths.Count == 0) AppConfig.Remove("purged_tasks");
            else AppConfig.Set("purged_tasks", string.Join("|", paths));
        }

        // Start counterpart to DisablePurgeCompanionTasks: re-enables the
        // recorded tasks (only those still present and still disabled), then
        // prunes the record to whatever could not be restored. With no record
        // this is a no-op and Start behaves exactly as before. Failures are
        // logged, never thrown into Start.
        private static void EnableRecordedPurgedTasks()
        {
            var recorded = GetRecordedPurgedTasks();
            if (recorded.Count == 0) return;
            try
            {
                object scheduler = ConnectTaskScheduler();
                foreach (var t in CollectScheduledTasks(scheduler))
                {
                    if (t.Enabled || !recorded.Contains(t.Path, StringComparer.OrdinalIgnoreCase)) continue;
                    try
                    {
                        t.Task.Enabled = true;
                        Logger.WriteLine($"Start task {t.Path}: re-enabled");
                    }
                    catch (Exception ex)
                    {
                        Logger.WriteLine($"Start task {t.Path}: {ex.Message}");
                    }
                }
                var after = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in CollectScheduledTasks(scheduler))
                    after[t.Path] = t.Enabled;
                SetRecordedPurgedTasks(recorded.Where(p => after.TryGetValue(p, out var e) && !e).ToList());
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Start: re-enabling purged tasks failed — {ex.Message}");
            }
        }

        // Stops (unless already stopped) and sets the start mode of one
        // service via WMI. Returns null on success, otherwise a short
        // human-readable reason including the WMI return code.
        // Purge calls this with the default "Disabled"; Stop passes
        // "Manual" for servicesAC entries, matching stock behaviour.
        private static string? StopDisableServiceWmi(string name, string startMode = "Disabled")
        {
            try
            {
                string escaped = name.Replace("'", "''");
                using var searcher = new ManagementObjectSearcher($"SELECT Name, State FROM Win32_Service WHERE Name='{escaped}'");
                ManagementObject? service = null;
                foreach (ManagementObject mo in searcher.Get()) { service = mo; break; }
                if (service == null) return "service not found";
                using (service)
                {
                    if ((string)service["State"] != "Stopped")
                    {
                        uint stopRc = (uint)service.InvokeMethod("StopService", Array.Empty<object>());
                        if (stopRc != 0) return "StopService returned " + stopRc;
                    }
                    uint modeRc = (uint)service.InvokeMethod("ChangeStartMode", new object[] { startMode });
                    if (modeRc != 0) return "ChangeStartMode returned " + modeRc;
                }
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        // Starts (unless already running) and sets one service to Automatic
        // via WMI — the Start counterpart to StopDisableServiceWmi, used by
        // StartAsusServices so a space in the service name cannot break it.
        // WMI StartService returns 10 when the service is already running;
        // that is treated as success here.
        private static string? StartEnableServiceWmi(string name)
        {
            try
            {
                string escaped = name.Replace("'", "''");
                using var searcher = new ManagementObjectSearcher($"SELECT Name, State FROM Win32_Service WHERE Name='{escaped}'");
                ManagementObject? service = null;
                foreach (ManagementObject mo in searcher.Get()) { service = mo; break; }
                if (service == null) return "service not found";
                using (service)
                {
                    uint modeRc = (uint)service.InvokeMethod("ChangeStartMode", new object[] { "Automatic" });
                    if (modeRc != 0) return "ChangeStartMode returned " + modeRc;
                    if ((string)service["State"] != "Running")
                    {
                        uint startRc = (uint)service.InvokeMethod("StartService", Array.Empty<object>());
                        if (startRc != 0 && startRc != 10) return "StartService returned " + startRc;
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        public static void StopOnStartup()
        {
            if (AppConfig.Is("services_skip")) return;
            if (!AppConfig.Is("services_disabled")) return;

            // The running check is a read-only WMI query, so it runs in any
            // instance: only ask for elevation when services genuinely came
            // back (elevation audit C4 - the administrator check used to sit
            // in front of this check, so an always-unelevated user's
            // instance returned here on every launch, revived services were
            // never re-stopped, and nothing logged why). When elevation is
            // granted, the relaunched instance runs this same method at its
            // own startup and performs the re-stop - no state is handed
            // over, the check is state-driven.
            int running = GetRunningCount();
            if (running == 0) return;

            if (!ProcessHelper.IsUserAdministrator())
            {
                if (!ProcessHelper.ElevateOncePerSession("services-restop", $"{running} ASUS service(s) running at startup"))
                    Logger.WriteLine($"ASUS services running at startup: {running}, but re-stopping them needs administrator rights and auto-elevation was already attempted this session; leaving them running");
                return;
            }

            Logger.WriteLine("ASUS services revived, re-stopping on startup");
            Task.Run(() =>
            {
                StopAsusServices();
                Program.inputDispatcher?.Init();
            });
        }

    }

}