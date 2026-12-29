using GHelper.Display;
using GHelper.Helpers;
using GHelper.Mode;
using GHelper.Peripherals;
using GHelper.Peripherals.Keyboard;
using GHelper.Peripherals.Mouse;
using GHelper.USB;
using Microsoft.Win32;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace GHelper.Input
{

    public class InputDispatcher
    {
        System.Timers.Timer timer = new System.Timers.Timer(AppConfig.Get("keyboard_timeout_refresh", 1000));
        System.Timers.Timer slateTimer = new System.Timers.Timer(2000);
        private static int slateState = -1;
        private static bool slateElevateSuppressed = false;
        private static int polledSlateMode = int.MinValue;
        private static int polledTabletState = int.MinValue;
        public static bool backlightActivity = true;
        public static bool lidClose = false;
        public static bool tentMode = false;
        private static bool? _fnLock = null;
        private static string? _asusPath = null;

        private static long lastSleep;

        public static Keys keyProfile = (Keys)AppConfig.Get("keybind_profile", (int)Keys.F5);
        public static Keys keyApp = (Keys)AppConfig.Get("keybind_app", (int)Keys.F12);

        public static Keys keyProfile0 = (Keys)AppConfig.Get("keybind_profile_0", (int)Keys.F17);
        public static Keys keyProfile1 = (Keys)AppConfig.Get("keybind_profile_1", (int)Keys.F18);
        public static Keys keyProfile2 = (Keys)AppConfig.Get("keybind_profile_2", (int)Keys.F16);
        public static Keys keyProfile3 = (Keys)AppConfig.Get("keybind_profile_3", (int)Keys.F19);
        public static Keys keyProfile4 = (Keys)AppConfig.Get("keybind_profile_4", (int)Keys.F20);
        public static Keys keyXGM = (Keys)AppConfig.Get("keybind_xgm", (int)Keys.F21);
        public static Keys keyOverlay = (Keys)AppConfig.Get("keybind_overlay", (int)Keys.O);

        public static ModifierKeys keyModifier = GetModifierKeys("modifier_keybind", ModifierKeys.Shift | ModifierKeys.Control);
        public static ModifierKeys keyModifierAlt = GetModifierKeys("modifier_keybind_alt", ModifierKeys.Shift | ModifierKeys.Control | ModifierKeys.Alt);

        static ModeControl modeControl = Program.modeControl;

        static bool isTUF = AppConfig.IsTUF();

        KeyboardListener listener;

        // F4: serialises the listener swap in Init(). Init() is
        // called from several unsynchronised threads (SetAutoModes,
        // every HID device-list change in PeripheralsProvider, the
        // ASUS service path, Extra) and the dispose/create pair was
        // not atomic: two overlapping calls could both create a
        // KeyboardListener, the field kept the last one, and the
        // other loop leaked — live, never disposed, still reading
        // the keyboard. The 2026-12-29 hibernate-hang log shows
        // four concurrent Listen() loops exiting in the same second
        // after a resume. Exactly one listener may ever be live.
        readonly object listenerSwapLock = new();

        KeyboardHook hook = new KeyboardHook();

        public InputDispatcher()
        {

            byte[] result = Program.acpi.DeviceInit();
            Debug.WriteLine($"Init: {BitConverter.ToString(result)}");

            Program.acpi.SubscribeToEvents(WatcherEventArrived);
            //Task.Run(Program.acpi.RunListener);

            hook.KeyPressed += new EventHandler<KeyPressedEventArgs>(KeyPressed);

            MKeyControl.ApplyAll();
            RegisterKeys();

            timer.Elapsed += Timer_Elapsed;

            slateTimer.Elapsed += SlateTimer_Elapsed;
            slateTimer.Enabled = AppConfig.HasTabletMode();

        }

        private void Timer_Elapsed(object? sender, System.Timers.ElapsedEventArgs e)
        {
            if (GetBacklight() == 0) return;

            TimeSpan iddle = NativeMethods.GetIdleTime();
            int kb_timeout;

            if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online)
                kb_timeout = AppConfig.Get("keyboard_ac_timeout", 0);
            else
                kb_timeout = AppConfig.Get("keyboard_timeout", 60);

            if (kb_timeout == 0) return;

            if (backlightActivity && iddle.TotalSeconds > kb_timeout)
            {
                backlightActivity = false;
                Aura.ApplyBrightness(0, "Timeout");
            }

            if (!backlightActivity && iddle.TotalSeconds < kb_timeout)
            {
                backlightActivity = true;
                SetBacklightAuto();
            }

            //Logger.WriteLine("Iddle: " + iddle.TotalSeconds);
        }

        public void Init()
        {
            lock (listenerSwapLock)
            {
                if (listener is not null) listener.Dispose();

                Program.acpi.DeviceInit();
                MKeyControl.ApplyAll();

                if (!AsusService.IsAsusOptimizationRunning())
                {
                    Program.acpi.DeviceGet(AsusACPI.CameraShutter);
                    listener = new KeyboardListener(HandleEvent);
                    InitCamera();
                }
                else
                {
                    Logger.WriteLine("Optimization service is running");
                }
            }

            InitBacklightTimer();
            AmbientLight.Init();
            MuteLEDInit();
        }

        public static void InitFNLock()
        {
            if (!IsHardwareFnLock()) return;
            HardwareFnLock(AppConfig.Is("fn_lock"));
        }

        public void InitBacklightTimer()
        {
            timer.Enabled = AppConfig.Get("keyboard_timeout") > 0 && SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online ||
                            AppConfig.Get("keyboard_ac_timeout") > 0 && SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
        }

        private static ModifierKeys GetModifierKeys(string configKey, ModifierKeys defaultModifiers)
        {
            string configValue = AppConfig.GetString(configKey, "");
                
            if (string.IsNullOrWhiteSpace(configValue))
                return defaultModifiers;

            ModifierKeys modifiers = ModifierKeys.None;
            HashSet<string> keys = new HashSet<string>(configValue.Split('-'), StringComparer.OrdinalIgnoreCase);

            if (keys.Contains("win")) modifiers |= ModifierKeys.Win;
            if (keys.Contains("shift")) modifiers |= ModifierKeys.Shift;
            if (keys.Contains("control")) modifiers |= ModifierKeys.Control;
            if (keys.Contains("alt")) modifiers |= ModifierKeys.Alt;

            return modifiers;
        }

        public void RegisterKeys()
        {
            hook.UnregisterAll();

            string actionM1 = AppConfig.GetString("m1");
            string actionM2 = AppConfig.GetString("m2");

            if (keyProfile != Keys.None)
            {
                hook.RegisterHotKey(keyModifier, keyProfile);
                hook.RegisterHotKey(keyModifierAlt, keyProfile);
            }

            if (keyApp != Keys.None) hook.RegisterHotKey(keyModifier, keyApp);

            if (!AppConfig.Is("skip_hotkeys"))
            {
                if (AppConfig.IsDUO() || (AppConfig.IsVivoZenPro() && AppConfig.IsOLED()))
                {
                    hook.RegisterHotKey(keyModifierAlt, Keys.F7);
                    hook.RegisterHotKey(keyModifierAlt, Keys.F8);
                }

                hook.RegisterHotKey(keyModifierAlt, Keys.F13);

                hook.RegisterHotKey(keyModifierAlt, Keys.F14);
                hook.RegisterHotKey(keyModifierAlt, Keys.F15);

                hook.RegisterHotKey(keyModifierAlt, keyProfile0);
                hook.RegisterHotKey(keyModifierAlt, keyProfile1);
                hook.RegisterHotKey(keyModifierAlt, keyProfile2);
                hook.RegisterHotKey(keyModifierAlt, keyProfile3);
                hook.RegisterHotKey(keyModifierAlt, keyProfile4);
                hook.RegisterHotKey(keyModifierAlt, keyXGM);

                hook.RegisterHotKey(ModifierKeys.Control, Keys.VolumeDown);
                hook.RegisterHotKey(ModifierKeys.Control, Keys.VolumeUp);
                hook.RegisterHotKey(ModifierKeys.Shift, Keys.VolumeDown);
                hook.RegisterHotKey(ModifierKeys.Shift, Keys.VolumeUp);
                hook.RegisterHotKey(keyModifier, Keys.F20);
            }

            if (keyOverlay != Keys.None) hook.RegisterHotKey(keyModifierAlt, keyOverlay);

            if (!AppConfig.IsZ13() && !AppConfig.IsAlly() && !AppConfig.IsVivoZenPro())
            {
                if (actionM1 is not null && actionM1.Length > 0 && !MKeyControl.IsFirmware("m1")) hook.RegisterHotKey(ModifierKeys.NoRepeat, Keys.VolumeDown);
                if (actionM2 is not null && actionM2.Length > 0 && !MKeyControl.IsFirmware("m2")) hook.RegisterHotKey(ModifierKeys.NoRepeat, Keys.VolumeUp);
            }

            if (AppConfig.IsAlly())
            {
                hook.RegisterHotKey(keyModifierAlt, Keys.F1);
                hook.RegisterHotKey(keyModifierAlt, Keys.F2);
                hook.RegisterHotKey(keyModifierAlt, Keys.F3);
                hook.RegisterHotKey(keyModifierAlt, Keys.F4);
                hook.RegisterHotKey(keyModifierAlt, Keys.F6);
                hook.RegisterHotKey(keyModifierAlt, Keys.F9);
            }

            // FN-Lock group

            if (AppConfig.Is("fn_lock") && !IsHardwareFnLock())
                for (Keys i = Keys.F1; i <= Keys.F11; i++) hook.RegisterHotKey(ModifierKeys.None, i);

            // Arrow-lock group
            if (AppConfig.Is("arrow_lock") && AppConfig.IsDUO())
            {
                hook.RegisterHotKey(ModifierKeys.None, Keys.Left);
                hook.RegisterHotKey(ModifierKeys.None, Keys.Right);
                hook.RegisterHotKey(ModifierKeys.None, Keys.Up);
                hook.RegisterHotKey(ModifierKeys.None, Keys.Down);
            }

            foreach (ushort code in GetActiveMouseComboCarriers())
                hook.RegisterHotKey(ModifierKeys.None, Keys.F13 + (code - 0x0068));

            for (int slot = 0; slot < AsusKeyboard.LaunchSlots; slot++)
                if (AsusKeyboard.LaunchCommand(slot).Length > 0)
                    hook.RegisterHotKey(ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt, Keys.F1 + slot);

        }

        private static IEnumerable<ushort> GetActiveMouseComboCarriers()
        {
            var seen = new HashSet<ushort>();
            foreach (var m in PeripheralsProvider.SnapshotMice())
            {
                if (!m.HasButtonBindings() || m.ButtonBindings is null) continue;
                foreach (ushort code in m.ButtonBindings)
                    if (AsusMouse.CombosByCode.ContainsKey(code) && seen.Add(code))
                        yield return code;
            }
        }


        public static int[] ParseHexValues(string input)
        {
            string pattern = @"\b(0x[0-9A-Fa-f]{1,2}|[0-9A-Fa-f]{1,2})\b";

            if (!Regex.IsMatch(input, $"^{pattern}(\\s+{pattern})*$")) return new int[0];

            MatchCollection matches = Regex.Matches(input, pattern);

            int[] hexValues = new int[matches.Count];

            for (int i = 0; i < matches.Count; i++)
            {
                string hexValueStr = matches[i].Value;
                int hexValue = int.Parse(hexValueStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? hexValueStr.Substring(2)
                    : hexValueStr, System.Globalization.NumberStyles.HexNumber);

                hexValues[i] = hexValue;
            }

            return hexValues;
        }


        static void RunKeyCommand(string command, bool launchOnNoKeys = true)
        {
            int[] hexKeys = new int[0];
            try { hexKeys = ParseHexValues(command); } catch { }

            switch (hexKeys.Length)
            {
                case 1:
                    KeyboardHook.KeyPress((Keys)hexKeys[0]);
                    break;
                case 2:
                    KeyboardHook.KeyKeyPress((Keys)hexKeys[0], (Keys)hexKeys[1]);
                    break;
                case 3:
                    KeyboardHook.KeyKeyKeyPress((Keys)hexKeys[0], (Keys)hexKeys[1], (Keys)hexKeys[2]);
                    break;
                case 4:
                    KeyboardHook.KeyKeyKeyKeyPress((Keys)hexKeys[0], (Keys)hexKeys[1], (Keys)hexKeys[2], (Keys)hexKeys[3]);
                    break;
                default:
                    if (launchOnNoKeys && !string.IsNullOrWhiteSpace(command)) LaunchProcess(command);
                    break;
            }
        }

        static void CustomKey(string configKey = "m3")
        {
            RunKeyCommand(AppConfig.GetString(configKey + "_custom"));
        }


        static void SetBrightness(bool up, bool hotkey = false)
        {
            int brightness = -1;

            if (isTUF) brightness = ScreenBrightness.Get();
            if (AppConfig.SwappedBrightness() && !hotkey) up = !up;

            int step = AppConfig.Get("brightness_step", 10);
            if (step != 10)
            {
                Program.toast.RunToast(ScreenBrightness.Adjust(up ? step : -step) + "%", up ? ToastIcon.BrightnessUp : ToastIcon.BrightnessDown);
                return;
            }

            Program.acpi.DeviceSet(AsusACPI.UniversalControl, up ? AsusACPI.Brightness_Up : AsusACPI.Brightness_Down, "Brightness");

            if (isTUF)
            {
                if (AppConfig.SwappedBrightness()) return;
                if (!up && brightness <= 0) return;
                if (up && brightness >= 100) return;

                Thread.Sleep(100);
                if (brightness == ScreenBrightness.Get())
                    Program.toast.RunToast(ScreenBrightness.Adjust(up ? step : -step) + "%", up ? ToastIcon.BrightnessUp : ToastIcon.BrightnessDown);
            }

        }

        static void SetBrightnessDimming(int delta)
        {
            int brightness = VisualControl.SetBrightness(delta: Math.Sign(delta) * AppConfig.Get("brightness_step", 10));
            if (brightness >= 0)
                Program.toast.RunToast(brightness + "%", (delta < 0) ? ToastIcon.BrightnessDown : ToastIcon.BrightnessUp);
        }

        public void KeyPressed(object sender, KeyPressedEventArgs e)
        {

            Logger.WriteLine(e.Key.ToString() + " " + e.Modifier.ToString());

            if (e.Modifier == (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt)
                && e.Key >= Keys.F1 && e.Key < Keys.F1 + AsusKeyboard.LaunchSlots)
            {
                string command = AsusKeyboard.LaunchCommand(e.Key - Keys.F1);
                if (command.Length > 0)
                {
                    LaunchProcess(command);
                    return;
                }
            }

            if (e.Modifier == ModifierKeys.None)
            {
                if (e.Key >= Keys.F13 && e.Key <= Keys.F24)
                {
                    ushort code = (ushort)(0x68 + (e.Key - Keys.F13));
                    if (AsusMouse.CombosByCode.TryGetValue(code, out var combo))
                    {
                        RunKeyCommand(combo.ResolveCommand(), launchOnNoKeys: false);
                        return;
                    }
                }

                if (AppConfig.NoMKeys())
                {
                    switch (e.Key)
                    {
                        case Keys.F2:
                            KeyboardHook.KeyPress(Keys.VolumeDown);
                            return;
                        case Keys.F3:
                            KeyboardHook.KeyPress(Keys.VolumeUp);
                            return;
                        case Keys.F4:
                            ToggleMic();
                            return;
                    }
                }

                if (AppConfig.IsProArt())
                {
                    switch (e.Key)
                    {
                        case Keys.F2:
                            KeyboardHook.KeyPress(Keys.VolumeDown);
                            return;
                        case Keys.F3:
                            KeyboardHook.KeyPress(Keys.VolumeUp);
                            return;
                        case Keys.F4:
                            HandleEvent(199); // Backlight cycle
                            return;
                        case Keys.F5:
                            SetBrightness(false);
                            return;
                        case Keys.F6:
                            SetBrightness(true);
                            return;
                        case Keys.F7:
                            KeyboardHook.KeyKeyPress(Keys.LWin, Keys.P);
                            return;
                        case Keys.F8:
                            HandleEvent(126); // Emojis
                            return;
                        case Keys.F9:
                            ToggleMic(); // MicMute
                            return;
                        case Keys.F10:
                            HandleEvent(133); // Camera Toggle
                            return;
                        case Keys.F11:
                            KeyboardHook.KeyPress(Keys.Snapshot); // PrintScreen
                            return;
                    }
                }

                if (AppConfig.IsZ13() || AppConfig.IsDUO())
                {
                    switch (e.Key)
                    {
                        case Keys.F11:
                            HandleEvent(199);
                            return;
                    }
                }

                if (AppConfig.MediaKeys())
                {
                    switch (e.Key)
                    {
                        case Keys.F2:
                            KeyboardHook.KeyPress(Keys.MediaPreviousTrack);
                            return;
                        case Keys.F3:
                            KeyboardHook.KeyPress(Keys.MediaPlayPause);
                            return;
                        case Keys.F4:
                            KeyboardHook.KeyPress(Keys.MediaNextTrack);
                            return;
                    }
                }


                switch (e.Key)
                {
                    case Keys.F1:
                        KeyboardHook.KeyPress(Keys.VolumeMute);
                        break;
                    case Keys.F2:
                        SetBacklight(-1, true);
                        break;
                    case Keys.F3:
                        SetBacklight(1, true);
                        break;
                    case Keys.F4:
                        KeyProcess("fnf4");
                        break;
                    case Keys.F5:
                        KeyProcess("fnf5");
                        break;
                    case Keys.F6:
                        KeyboardHook.KeyPress(Keys.Snapshot);
                        break;
                    case Keys.F7:
                        SetBrightness(false);
                        break;
                    case Keys.F8:
                        SetBrightness(true);
                        break;
                    case Keys.F9:
                        KeyboardHook.KeyKeyPress(Keys.LWin, Keys.P);
                        break;
                    case Keys.F10:
                        ToggleTouchpadEvent(true);
                        break;
                    case Keys.F11:
                        SleepEvent();
                        break;
                    case Keys.VolumeDown:
                        KeyProcess("m1");
                        break;
                    case Keys.VolumeUp:
                        KeyProcess("m2");
                        break;
                    case Keys.Left:
                        KeyboardHook.KeyPress(Keys.Home);
                        break;
                    case Keys.Right:
                        KeyboardHook.KeyPress(Keys.End);
                        break;
                    case Keys.Up:
                        KeyboardHook.KeyPress(Keys.PageUp);
                        break;
                    case Keys.Down:
                        KeyboardHook.KeyPress(Keys.PageDown);
                        break;
                    default:
                        break;
                }

            }

            if (e.Modifier == keyModifier)
            {
                if (e.Key == keyProfile) modeControl.CyclePerformanceMode();
                if (e.Key == keyApp) Program.SettingsToggle();
                if (e.Key == Keys.F20) ToggleMic();
            }

            if (e.Modifier == keyModifierAlt)
            {
                if (e.Key == keyProfile) modeControl.CyclePerformanceMode(true);

                if (e.Key == keyProfile0) modeControl.SetPerformanceMode(0, true);
                if (e.Key == keyProfile1) modeControl.SetPerformanceMode(1, true);
                if (e.Key == keyProfile2) modeControl.SetPerformanceMode(2, true);
                if (e.Key == keyProfile3) modeControl.SetPerformanceMode(3, true);
                if (e.Key == keyProfile4) modeControl.SetPerformanceMode(4, true);
                if (e.Key == keyXGM) Program.settingsForm.gpuControl.ToggleXGM(true);
                if (e.Key == keyOverlay) Program.settingsForm.BeginInvoke(() => Program.settingsForm.ToggleOverlay(true));

                switch (e.Key)
                {
                    case Keys.F1:
                        SetBrightness(false);
                        break;
                    case Keys.F2:
                        SetBrightness(true);
                        break;
                    case Keys.F3:
                        Program.settingsForm.gpuControl.ToggleXGM(true);
                        break;
                    case Keys.F4:
                        Program.settingsForm.BeginInvoke(Program.settingsForm.allyControl.ToggleModeHotkey);
                        break;
                    case Keys.F6:
                        ToggleTouchScreen();
                        break;
                    case Keys.F7:
                        if (AppConfig.IsDUO()) SetScreenpad(-10);
                        else SetBrightnessDimming(-10);
                        break;
                    case Keys.F8:
                        if (AppConfig.IsDUO()) SetScreenpad(10);
                        else SetBrightnessDimming(10);
                        break;
                    case Keys.F9:
                        Program.settingsForm.BeginInvoke(Program.settingsForm.allyControl.ToggleFPSLimit, true);
                        break;
                    case Keys.F13:
                        ToggleScreenRate();
                        break;
                    case Keys.F14:
                        Program.toast.RunToast(Properties.Strings.EcoMode);
                        Program.settingsForm.gpuControl.SetGPUMode(AsusACPI.GPUModeEco);
                        break;
                    case Keys.F15:
                        Program.toast.RunToast(Properties.Strings.StandardMode);
                        Program.settingsForm.gpuControl.SetGPUMode(AsusACPI.GPUModeStandard);
                        break;
                }
            }

            if (e.Modifier == (ModifierKeys.Control))
            {
                switch (e.Key)
                {
                    case Keys.VolumeDown:
                        // Screen brightness down on CTRL+VolDown
                        SetBrightness(false);
                        break;
                    case Keys.VolumeUp:
                        // Screen brightness up on CTRL+VolUp
                        SetBrightness(true);
                        break;
                }
            }

            if (e.Modifier == (ModifierKeys.Shift))
            {
                switch (e.Key)
                {
                    case Keys.VolumeDown:
                        // Keyboard backlight down on SHIFT+VolDown
                        SetBacklight(-1);
                        break;
                    case Keys.VolumeUp:
                        // Keyboard backlight up on SHIFT+VolUp
                        SetBacklight(1);
                        break;
                }
            }
        }


        public static void KeyProcess(string name = "m3")
        {
            if (name == "m4" && Control.ModifierKeys == (Keys.Control | Keys.Shift | Keys.Alt))
            {
                Thread.Sleep(3000);
                if ((User32.GetAsyncKeyState(0x11) & User32.GetAsyncKeyState(0x10) & User32.GetAsyncKeyState(0x12) & 0x8000) != 0)
                {
                    Program.acpi.DeviceSet(AsusACPI.GPUMux, 1, "MUX hybrid recovery");
                    Process.Start(new ProcessStartInfo("shutdown", "/r /t 1") { CreateNoWindow = true, UseShellExecute = false });
                }
                return;
            }

            string action = AppConfig.GetString(name);

            if (action is null || action.Length <= 1)
            {
                if (name == "m4")
                    action = "ghelper";
                if (name == "m5")
                    action = "performance";
                if (name == "fnf4")
                    action = "aura";
                if (name == "fnf5")
                    action = "performance";
                if (name == "m3" && !AsusService.IsAsusOptimizationRunning())
                    action = "micmute";
                if (name == "fnc")
                    action = "fnlock";
                if (name == "fnv")
                    action = "visual";
                if (name == "fne")
                    action = "calculator";
            }

            switch (action)
            {
                case "mute":
                    KeyboardHook.KeyPress(Keys.VolumeMute);
                    break;
                case "volume_down":
                    KeyboardHook.KeyPress(Keys.VolumeDown);
                    break;
                case "volume_up":
                    KeyboardHook.KeyPress(Keys.VolumeUp);
                    break;
                case "backlight_down":
                    SetBacklight(-1);
                    break;
                case "backlight_up":
                    SetBacklight(1);
                    break;
                case "play":
                    KeyboardHook.KeyPress(Keys.MediaPlayPause);
                    break;
                case "screenshot":
                    KeyboardHook.KeyPress(Keys.Snapshot);
                    break;
                case "lock":
                    Logger.WriteLine("Screen lock");
                    NativeMethods.LockScreen();
                    break;
                case "screen":
                    Logger.WriteLine("Screen off toggle");
                    NativeMethods.TurnOffScreen();
                    break;
                case "miniled":
                    if (ScreenCCD.GetHDRStatus()) return;
                    string miniledName = ScreenControl.ToogleMiniled();
                    Program.toast.RunToast(miniledName, miniledName == Properties.Strings.OneZone ? ToastIcon.BrightnessDown : ToastIcon.BrightnessUp);
                    break;
                case "aura":
                    Program.settingsForm.BeginInvoke(Program.settingsForm.CycleAuraMode, Control.ModifierKeys == Keys.Shift ? -1 : 1);
                    break;
                case "visual":
                    Program.settingsForm.BeginInvoke(Program.settingsForm.CycleVisualMode, Control.ModifierKeys == Keys.Shift ? -1 : 1);
                    break;
                case "performance":
                    modeControl.CyclePerformanceMode(Control.ModifierKeys == Keys.Shift);
                    break;
                case "ghelper":
                    try
                    {
                        Program.settingsForm.BeginInvoke(delegate
                        {
                            Program.SettingsToggle();
                        });
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex);
                    }
                    break;
                case "fnlock":
                    ToggleFnLock();
                    break;
                case "overlay":
                    Program.settingsForm.BeginInvoke(() => Program.settingsForm.ToggleOverlay(true));
                    break;
                case "micmute":
                    ToggleMic();
                    break;
                case "brightness_up":
                    SetBrightness(true);
                    break;
                case "brightness_down":
                    SetBrightness(false);
                    break;
                case "screenpad_up":
                    SetScreenpad(10);
                    break;
                case "screenpad_down":
                    SetScreenpad(-10);
                    break;
                case "custom":
                    CustomKey(name);
                    break;
                case "calculator":
                    LaunchProcess("calc");
                    break;
                case "controller":
                    Program.settingsForm.BeginInvoke(Program.settingsForm.allyControl.ToggleModeHotkey);
                    break;
                case "touchscreen":
                    ToggleTouchScreen();
                    break;
                case "touchpad":
                    ToggleTouchpadEvent(true);
                    break;
                default:
                    break;
            }
        }


        static void MuteLED()
        {
            Thread.Sleep(500);
            MuteLED(Audio.IsMuted());
        }

        static void MuteLED(bool muted)
        {
            Program.acpi.DeviceSet(AsusACPI.SoundMuteLed, muted ? 1 : 0, "SoundLed");
        }

        static void MicMuteLED(bool muted)
        {
            if (AppConfig.IsDUO()) AsusHid.WriteInput([AsusHid.INPUT_ID, 0xD0, 0x7C, muted ? (byte)0x01 : (byte)0x00], "USB MicmuteLed");
        }

        static void ToggleTouchScreen()
        {
            var status = !TouchscreenHelper.GetStatus();
            Logger.WriteLine("Touchscreen status: " + status);
            if (status is not null)
            {
                Program.toast.RunToast(Properties.Strings.Touchscreen + " " + ((bool)status ? Properties.Strings.On : Properties.Strings.Off), ToastIcon.Touchpad);
                TouchscreenHelper.ToggleTouchscreen((bool)status);
            }
        }

        static void ToggleMic()
        {
            bool muteStatus = Audio.ToggleMicMute();
            Program.toast.RunToast(muteStatus ? Properties.Strings.Muted : Properties.Strings.Unmuted, muteStatus ? ToastIcon.MicrophoneMute : ToastIcon.Microphone);
            if (AppConfig.IsVivoZenbook()) Program.acpi.DeviceSet(AsusACPI.MicMuteLed, muteStatus ? 1 : 0, "MicmuteLed");
            MicMuteLED(muteStatus);
        }

        static void MuteLEDInit()
        {
            if (!AppConfig.IsVivoZenbook()) return;
            if (Program.acpi.IsSupported(AsusACPI.MicMuteLed)) Program.acpi.DeviceSet(AsusACPI.MicMuteLed, Audio.IsMicMuted() ? 1 : 0, "MicmuteLedInit");
            MicMuteLED(Audio.IsMicMuted());
            if (Program.acpi.IsSupported(AsusACPI.SoundMuteLed)) Audio.SubscribeMute(MuteLED);
        }

        static bool GetTouchpadState()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status", false))
            {
                Logger.WriteLine("Touchpad status:" + key?.GetValue("Enabled")?.ToString());
                return key?.GetValue("Enabled")?.ToString() == "1";
            }
        }

        static void ToggleTouchpadEvent(bool hotkey = false)
        {
            if (hotkey || !AppConfig.IsHardwareTouchpadToggle()) ToggleTouchpad();
            Thread.Sleep(200);
            Program.toast.RunToast(GetTouchpadState() ? Properties.Strings.On : Properties.Strings.Off, ToastIcon.Touchpad);
        }

        static void ToggleTouchpad()
        {
            if (AppConfig.IsROG())
            {
                AsusHid.WriteInput([AsusHid.INPUT_ID, 0xF4, 0x6B], "USB Touchpad");
            } else
            {
                KeyboardHook.KeyKeyKeyPress(Keys.LWin, Keys.LControlKey, Keys.F24, 50, 50);
            }

        }

        static void SleepEvent()
        {
            if (Math.Abs(DateTimeOffset.Now.ToUnixTimeMilliseconds() - lastSleep) < 1000) return;
            lastSleep = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            Program.acpi.DeviceSet(AsusACPI.UniversalControl, AsusACPI.KB_Sleep, "Sleep");
        }

        public static void ToggleArrowLock()
        {
            int arLock = AppConfig.Is("arrow_lock") ? 0 : 1;
            AppConfig.Set("arrow_lock", arLock);

            Program.settingsForm.BeginInvoke(Program.inputDispatcher.RegisterKeys);
            Program.toast.RunToast("Arrow-Lock " + (arLock == 1 ? Properties.Strings.On : Properties.Strings.Off), ToastIcon.FnLock);
        }

        public static bool IsHardwareFnLock()
        {
            if (AppConfig.IsHardwareFnLock()) return true;
            if (_fnLock is null)
            {
                var fnLockStatus = Program.acpi.DeviceGet(AsusACPI.FnLock);
                Logger.WriteLine("FnLock Support: " + fnLockStatus);
                _fnLock = fnLockStatus >= 0;
            }
            return (bool)_fnLock;
        }

        public static void HardwareFnLock(bool fnLock)
        {
            Program.acpi.DeviceSet(AsusACPI.FnLock, fnLock ^ AppConfig.IsInvertedFNLock() ? 1 : 0, "FnLock");
            AsusHid.WriteInput([AsusHid.INPUT_ID, 0xD0, 0x4E, fnLock ? (byte)0x00 : (byte)0x01], "USB FnLock");
        }

        public static void ToggleFnLock()
        {
            bool fnLock = !AppConfig.Is("fn_lock");
            AppConfig.Set("fn_lock", fnLock ? 1 : 0);

            if (IsHardwareFnLock())
                HardwareFnLock(fnLock);
            else
                Program.settingsForm.BeginInvoke(Program.inputDispatcher.RegisterKeys);

            Program.settingsForm.BeginInvoke(Program.settingsForm.VisualiseFnLock);

            Program.toast.RunToast(fnLock ? Properties.Strings.FnLockOn : Properties.Strings.FnLockOff, ToastIcon.FnLock);
        }

        public static void ToggleWinLock()
        {
            Program.toast.RunToast(Properties.Strings.WinLockToggle);
        }

        private void SlateTimer_Elapsed(object? sender, System.Timers.ElapsedEventArgs e)
        {
            SyncSlateMode();
        }

        // Keeps the Windows slate-mode state (ConvertibleSlateMode) in sync with the
        // keyboard-cover state reported by the firmware, the same way TabletMode()
        // does when a tablet-mode event (189) arrives. Stock G-Helper only syncs on
        // that event and at startup, so when nothing re-asserts the state the
        // persisted registry value can go stale - Windows then believes no keyboard
        // is attached (touch keyboard icon, on-screen keyboard at the logon screen)
        // even with the cover on. Polling closes that gap without any ASUS service.
        public static void SyncSlateMode()
        {
            if (!AppConfig.HasTabletMode()) return;
            if (AppConfig.Is("disable_tablet")) return;

            // When the ASUS Optimization service is running it owns this state
            // (same hand-off as the keyboard listener in Init) - don't fight it.
            if (AsusService.IsAsusOptimizationRunning())
            {
                slateState = -1;
                return;
            }

            int slateMode = Program.acpi.DeviceGet(AsusACPI.SlateMode);
            int tabletState = Program.acpi.DeviceGet(AsusACPI.TabletState);

            // Log the raw firmware readings whenever they change, so an
            // attach/detach cycle leaves evidence even when no write follows.
            if (slateMode != polledSlateMode || tabletState != polledTabletState)
            {
                Logger.WriteLine($"Slate poll: SlateMode={slateMode} TabletState={tabletState}");
                polledSlateMode = slateMode;
                polledTabletState = tabletState;
            }

            // Target state, cross-checking both firmware endpoints: slate (0)
            // when either reports the keyboard unavailable - SlateMode 0, or a
            // positive TabletState (tablet/tent/rotated) - and laptop (1) only
            // when SlateMode reports it and TabletState does not contradict.
            // The cross-check exists because the first hardware test
            // (2026-10-23, GZ302, services purged) showed attach syncing but
            // detach leaving Windows in laptop mode (no touch keyboard):
            // SlateMode alone did not flip back, while TabletState is the
            // endpoint the machine's own ACPI scan showed answering
            // Tablet_Notebook (0) with the cover attached - and it is the
            // second endpoint TabletMode() already consults.
            int state;
            if (tabletState > 0 || slateMode == 0) state = 0;
            else if (slateMode == 1) state = 1;
            else return; // no trustworthy reading this tick - never guess a state

            if (state == slateState) return;
            slateState = state;

            object? current = Registry.GetValue(@"HKEY_LOCAL_MACHINE\System\CurrentControlSet\Control\PriorityControl", "ConvertibleSlateMode", null);
            if (current is int currentValue && currentValue == state) return;

            Logger.WriteLine($"Slate mode sync: ConvertibleSlateMode -> {state}");
            if (!SetSlateMode(state) && !ProcessHelper.IsUserAdministrator()) ElevateForSlateSyncOnce();
        }

        public static bool SetSlateMode(int status)
        {
            bool written;
            try
            {
                using RegistryKey slateKey = Registry.LocalMachine.OpenSubKey(
                    @"System\CurrentControlSet\Control\PriorityControl",
                    RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryRights.SetValue | RegistryRights.QueryValues);
                slateKey.SetValue("ConvertibleSlateMode", status, RegistryValueKind.DWord);
                Logger.WriteLine("Setting ConvertibleSlateMode : " + status);
                written = true;
            } catch (Exception ex)
            {
                Logger.WriteLine("Can't set ConvertibleSlateMode: " + ex.Message);
                written = false;
            }

            if (written) EnsureSlateKeyWriteAccess();
            return written;
        }

        // One-time registry permissions fix, applied by an elevated instance
        // right after a successful slate write: grant the calling user
        // SetValue on the PriorityControl key, so later unelevated instances
        // write ConvertibleSlateMode directly instead of needing elevation.
        //
        // Why this exists: the boot process resets ConvertibleSlateMode to
        // slate (0) on every reboot, before the keyboard cover is fully up,
        // so the first watcher poll after every logon finds a genuine
        // divergence whose write fails unelevated - an elevation prompt per
        // boot, for a correction that is needed every single time. Once the
        // grant exists, the boot correction just happens, silently, in the
        // user's own session; elevation remains for genuine mid-session
        // needs only if the grant is ever removed.
        //
        // The grant is deliberately narrow: one named user (never a broad
        // group), SetValue + QueryValues only, on this one key, added to the
        // existing DACL with the owner and audit sections untouched. It runs
        // at most once per process run (plain static latch, like the
        // elevation suppression), and any failure is logged once and never
        // affects the slate write itself, which has already succeeded by the
        // time this runs.
        private static bool slateAccessFixAttempted;

        private static void EnsureSlateKeyWriteAccess()
        {
            if (!ProcessHelper.IsUserAdministrator()) return;
            if (slateAccessFixAttempted) return;
            slateAccessFixAttempted = true;

            try
            {
                SecurityIdentifier? userSid = ResolveCallingUserSid(out string userName);
                if (userSid is null)
                {
                    Logger.WriteLine("Slate sync: could not identify the calling user; registry permissions fix skipped");
                    return;
                }

                using RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\PriorityControl",
                    RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryRights.ChangePermissions | RegistryRights.ReadPermissions)
                    ?? throw new InvalidOperationException("PriorityControl key not found");

                // Access view only: read and write back just the DACL, so the
                // key's owner and audit rules are preserved exactly.
                RegistrySecurity security = key.GetAccessControl(AccessControlSections.Access);
                foreach (RegistryAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (rule.IdentityReference.Equals(userSid)
                        && rule.AccessControlType == AccessControlType.Allow
                        && (rule.RegistryRights & RegistryRights.SetValue) != 0)
                    {
                        Logger.WriteLine($"Slate sync: {userName} already has write access to the slate-mode registry value");
                        return;
                    }
                }

                security.AddAccessRule(new RegistryAccessRule(
                    userSid,
                    RegistryRights.SetValue | RegistryRights.QueryValues,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                key.SetAccessControl(security);
                Logger.WriteLine($"Slate sync: granted {userName} write access to the slate-mode registry value, so future slate syncs no longer need elevation");
            }
            catch (Exception ex)
            {
                Logger.WriteLine("Slate sync: registry permissions fix failed: " + ex.Message);
            }
        }

        // The account a slate write serves: the user whose data folder this
        // session actually uses. Logger.appPath follows the config hand-off,
        // so under an auto-elevation (where this process runs as the admin
        // but works on the calling user's folder) the profile that owns that
        // folder is the caller; the profile is matched against ProfileList,
        // whose subkey names are the SIDs themselves. When no profile
        // matches (the data folder always sits under one in practice), fall
        // back to the interactive session user - the person at the keyboard,
        // which is who an elevation prompt is answered by.
        private static SecurityIdentifier? ResolveCallingUserSid(out string userName)
        {
            userName = "the calling user";

            string? sid = FindProfileSid(Logger.appPath);
            if (sid is not null)
            {
                try
                {
                    var identifier = new SecurityIdentifier(sid);
                    userName = ((NTAccount)identifier.Translate(typeof(NTAccount))).Value;
                    return identifier;
                }
                catch { /* fall through to the session user */ }
            }

            try
            {
                string? account = QuerySessionUser();
                if (account is not null)
                {
                    var identifier = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
                    userName = account;
                    return identifier;
                }
            }
            catch { }

            return null;
        }

        private static string? FindProfileSid(string dataFolder)
        {
            try
            {
                var ancestors = new List<string>();
                for (DirectoryInfo? dir = new DirectoryInfo(dataFolder); dir is not null; dir = dir.Parent)
                    ancestors.Add(dir.FullName.TrimEnd('\\'));

                using RegistryKey? profiles = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
                if (profiles is null) return null;

                foreach (string sid in profiles.GetSubKeyNames())
                {
                    using RegistryKey? entry = profiles.OpenSubKey(sid);
                    if (entry?.GetValue("ProfileImagePath") is not string imagePath) continue;
                    string expanded = Environment.ExpandEnvironmentVariables(imagePath).TrimEnd('\\');
                    if (ancestors.Exists(a => string.Equals(a, expanded, StringComparison.OrdinalIgnoreCase)))
                        return sid;
                }
            }
            catch { }
            return null;
        }

        private const int WTS_CURRENT_SESSION = -1;
        private const int WTSUserName = 5;
        private const int WTSDomainName = 7;

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(nint hServer, int sessionId, int infoClass, out nint ppBuffer, out int bytesReturned);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(nint pMemory);

        private static string? QuerySessionString(int infoClass)
        {
            if (!WTSQuerySessionInformation(nint.Zero, WTS_CURRENT_SESSION, infoClass, out nint buffer, out _))
                return null;
            try { return Marshal.PtrToStringUni(buffer); }
            finally { WTSFreeMemory(buffer); }
        }

        private static string? QuerySessionUser()
        {
            string? user = QuerySessionString(WTSUserName);
            if (string.IsNullOrEmpty(user)) return null;
            string? domain = QuerySessionString(WTSDomainName);
            return string.IsNullOrEmpty(domain) ? user : domain + "\\" + user;
        }

        // Auto-elevate on need: the user runs G-Helper unelevated by default,
        // so when a slate sync is genuinely pending (hardware state differs
        // from the registry value) and the write just failed for want of
        // administrator rights, relaunch elevated via ProcessHelper.RunAsAdmin
        // instead of failing silently until the next divergence. RunAsAdmin
        // relaunches this exe with the "runas" verb and exits this instance;
        // no slate state has to be handed over, because the elevated
        // instance's own watcher is state-driven - its first poll sees the
        // same divergence and performs the pending write. (The caller's
        // config folder IS handed over, by RunAsAdmin itself - see
        // DataFolder - so the elevated instance keeps the user's settings.)
        //
        // One attempt per process run, by design: the suppression flag is a
        // plain static, deliberately NOT persisted - a declined prompt must
        // never mute the next run. The note is logged at the attempt rather
        // than after it, because RunAsAdmin swallows the decline exception
        // itself (it logs the UAC cancellation message) and exits the process
        // when elevation is granted, so "still running afterwards" cannot be
        // distinguished reliably from here; the line is worded for the
        // decline case it exists for. After a decline, later divergences keep
        // attempting (and logging) the write exactly as before, just without
        // another prompt. Hardware evidence (2026-12-04, GZ302EA, services
        // purged): unelevated, a detach was polled and logged, the write was
        // denied, and ConvertibleSlateMode stayed at the stale laptop value.
        private static void ElevateForSlateSyncOnce()
        {
            if (slateElevateSuppressed) return;
            slateElevateSuppressed = true;

            Logger.WriteLine("Slate sync: requesting elevation to write ConvertibleSlateMode (single attempt per session; if the prompt is declined, auto-elevation is suppressed until restart and slate writes keep failing as logged)");
            ProcessHelper.RunAsAdmin();
        }

        public static void TabletMode()
        {
            if (AppConfig.Is("disable_tablet")) return;

            bool touchpadState = GetTouchpadState();
            bool tabletState = Program.acpi.DeviceGet(AsusACPI.TabletState) > 0;
            int slateState = Program.acpi.DeviceGet(AsusACPI.SlateMode);

            Logger.WriteLine($"Tablet: {tabletState} | SlateMode: {slateState} | Touchpad: {touchpadState}");

            if (slateState >= 0) SetSlateMode(slateState);
            if (tabletState && touchpadState || !tabletState && !touchpadState) ToggleTouchpad();
        }

        static int GetTentState()
        {
            var tentState = Program.acpi.DeviceGet(AsusACPI.TentState);
            // TentState is sticky on some convertibles (e.g. ProArt PX13); cross-check TabletState.
            if (tentState > 0 && Program.acpi.DeviceGet(AsusACPI.TabletState) == AsusACPI.Tablet_Notebook) tentState = 0;
            Logger.WriteLine($"Tent: {tentState}");
            return tentState;
        }

        public static void TentMode()
        {
            var tentState = GetTentState();
            if (tentState < 0) return;
            tentMode = tentState > 0;
            Aura.ApplyBrightness(tentMode ? 0 : GetBacklight(), "Tent");
        }

        static void HandleEvent(int EventID)
        {
            string carrier = MKeyControl.CarrierSlot(EventID);
            if (carrier is not null)
            {
                KeyProcess(carrier);
                return;
            }

            // The ROG Ally uses different M-key codes.
            // We'll special-case the translation of those.
            if (AppConfig.IsAlly())
            {
                switch (EventID)
                {

                    // This is both the M1 and M2 keys.
                    // There's a way to differentiate, apparently, but it isn't over USB or any other obvious protocol.
                    case 165:
                        Program.settingsForm.BeginInvoke(() => Program.hardwareOverlay?.SetDragKey(true));
                        KeyProcess("paddle");
                        return;
                    case 0:
                        Program.settingsForm.BeginInvoke(() => Program.hardwareOverlay?.SetDragKey(false));
                        return;
                    // The Command Center ("play-looking") button below the select key.
                    case 166:
                        KeyProcess("cc");
                        return;
                    // The M4/ROG key.
                    case 56:
                    case 147:
                        KeyProcess("m4");
                        return;
                    case 162:
                        OnScreenKeyboard.Show();
                        return;
                    case 124:
                        KeyProcess("m3");
                        return;

                }
            }
            // All other devices seem to use the same HID key-codes,
            // so we can process them all the same.
            else
            {
                switch (EventID)
                {
                    case 95:     // Z13 Side button
                        KeyProcess("m4");
                        return;
                    case 134:     // FN + F12 ON OLD DEVICES
                    case 139:     // ProArt F12
                        KeyProcess("m4");
                        return;
                    case 124:    // M3
                        KeyProcess("m3");
                        return;
                    case 56:    // M4 / Rog button
                        KeyProcess("m4");
                        return;
                    case 55:    // Arconym
                        KeyProcess("m6");
                        return;
                    case 181:    // FN + Numpad Enter
                        KeyProcess("fne");
                        return;
                    case 93:    // GoPro key
                    case 174:   // FN+F5
                    case 153:   // FN+F5 OLD MODELS
                        modeControl.CyclePerformanceMode(Control.ModifierKeys == Keys.Shift);
                        return;
                    case 178:   // FN+LEFT ARROW / FN + F4
                        Program.settingsForm.BeginInvoke(Program.settingsForm.CycleAuraMode, -1);
                        return;
                    case 179:   // FN+F4
                        KeyProcess("fnf4");
                        return;
                    case 138:   // Fn + V
                        KeyProcess("fnv");
                        return;
                    case 158:   // Fn + C
                        KeyProcess("fnc");
                        return;
                    case 189: // Tablet mode
                        AutoKeyboard();
                        return;
                    case 197: // FN+F2
                        SetBacklight(-1);
                        return;
                    case 196: // FN+F3
                        SetBacklight(1);
                        return;
                    case 199: // ON Z13 - FN+F11 - cycles backlight
                        SetBacklight(4);
                        return;
                    case 46: // Fn + F4 Vivobook Brightness down
                        if (Control.ModifierKeys == Keys.Control && AppConfig.IsOLED())
                        {
                            SetBrightnessDimming(-10);
                        }
                        break;
                    case 47: // Fn + F5 Vivobook Brightness up
                        if (Control.ModifierKeys == Keys.Control && AppConfig.IsOLED())
                        {
                            SetBrightnessDimming(10);
                        }
                        break;
                }
            }

            if (!AsusService.IsAsusOptimizationRunning())
                HandleOptimizationEvent(EventID);

        }

        // Asus Optimization service Events 
        static void HandleOptimizationEvent(int EventID)
        {
            switch (EventID)
            {
                case 16: // FN+F7
                    if (Control.ModifierKeys == Keys.Shift)
                    {
                        if (AppConfig.IsDUO()) SetScreenpad(-10);
                        else if (Program.settingsForm.matrixControl.IsValid) Program.settingsForm.BeginInvoke(Program.settingsForm.CycleMatrix, -1);
                        else SetBacklight(-1);
                    }
                    else if (Control.ModifierKeys == Keys.Control && AppConfig.IsOLED())
                    {
                        SetBrightnessDimming(-10);
                    }
                    else
                    {
                        SetBrightness(false, true);
                    }
                    break;
                case 32: // FN+F8
                    if (Control.ModifierKeys == Keys.Shift)
                    {
                        if (AppConfig.IsDUO()) SetScreenpad(10);
                        else if (Program.settingsForm.matrixControl.IsValid) Program.settingsForm.BeginInvoke(Program.settingsForm.CycleMatrix, 1);
                        else SetBacklight(1);
                    }
                    else if (Control.ModifierKeys == Keys.Control && AppConfig.IsOLED())
                    {
                        SetBrightnessDimming(10);
                    }
                    else
                    {
                        SetBrightness(true, true);
                    }
                    break;
                case 133: // Camera Toggle
                    ToggleCamera();
                    break;
                case 107: // FN+F10
                    ToggleTouchpadEvent();
                    break;
                case 108: // FN+F11
                    if (!AppConfig.IsHardwareHotkeys()) SleepEvent();
                    else lastSleep = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                    break;
                case 106: // Screenpad button on DUO
                    if (Control.ModifierKeys == Keys.Shift)
                        ToggleScreenpad();
                    else
                        SetScreenpad(100);
                    break;
                case 51:    // Fn+F6 on old TUFs
                case 53:    // Fn+F6 on GA-502DU model
                    NativeMethods.TurnOffScreen();
                    return;
                case 126:    // Fn+F8 emojis popup
                    KeyboardHook.KeyKeyPress(Keys.LWin, Keys.OemSemicolon);
                    return;
                case 78:    // Fn + ESC
                    ToggleFnLock();
                    return;
                case 79:    // Fn + Win
                    ToggleWinLock();
                    return;
                case 75:    // Fn + Arrow Lock
                    ToggleArrowLock();
                    return;
                case 136:    // FN + F12
                    if (!AppConfig.IsHardwareHotkeys()) Program.acpi.DeviceSet(AsusACPI.UniversalControl, AsusACPI.Airplane, "Airplane");
                    return;
                case 50:
                    // Sound Mute Event
                    MuteLED();
                    return;
                case 157:   // Zenbook DUO FN+F
                    modeControl.CyclePerformanceMode(Control.ModifierKeys == Keys.Shift);
                    return;
                case 250:
                    // Tent Mode
                    TentMode();
                    return;
            }
        }


        public static int GetBacklight()
        {
            int backlight_power = AppConfig.Get("keyboard_brightness", 1);
            int backlight_battery = AppConfig.Get("keyboard_brightness_ac", 1);
            bool onBattery = SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online;

            int backlight;

            //backlight = onBattery ? Math.Min(backlight_battery, backlight_power) : Math.Max(backlight_battery, backlight_power);
            backlight = onBattery ? backlight_battery : backlight_power;

            return Math.Max(Math.Min(3, backlight), 0);
        }

        public static void AutoKeyboard()
        {
            if (AppConfig.HasTabletMode()) TabletMode();
            if (lidClose)
            {
                Logger.WriteLine("Skipping Backlight Init: Lid Closed");
                return;
            }

            if (tentMode)
            {
                tentMode = GetTentState() > 0;
                if (tentMode)
                {
                    Logger.WriteLine("Skipping Backlight Init: Tent Mode");
                    return;
                }
            }

            Aura.Init();

            if (!AppConfig.Is("skip_aura"))
            {
                Aura.ApplyPower();
                SetBacklightAuto();
                Aura.ApplyWheel();
                Aura.ApplyAura();
            } else
            {
                Logger.WriteLine("Skipping Aura");
            }
        }


        public static void SetBacklightAuto()
        {
            if (lidClose || tentMode) return;
            Aura.ApplyBrightness(GetBacklight(), "Auto");
            backlightActivity = true;
            AmbientLight.Reset();
        }

        public static void StartupBacklight()
        {
            Aura.DirectBrightness(GetBacklight(), "Startup");
        }

        public static void SetBacklight(int delta, bool force = false)
        {
            int backlight_power = AppConfig.Get("keyboard_brightness", 1);
            int backlight_battery = AppConfig.Get("keyboard_brightness_ac", 1);
            bool onBattery = SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online;

            int backlight = onBattery ? backlight_battery : backlight_power;
            int backlightMax = AppConfig.Get("max_brightness", 3);

            if (delta > backlightMax)
                backlight = ++backlight % (backlightMax + 1);
            else
                backlight = Math.Max(Math.Min(backlightMax, backlight + delta), 0);

            if (onBattery)
                AppConfig.Set("keyboard_brightness_ac", backlight);
            else
                AppConfig.Set("keyboard_brightness", backlight);

            var extraForm = Program.settingsForm.extraForm;
            if (extraForm != null && extraForm.Text != "") extraForm.VisualiseBacklight(backlight);

            if (force || !AsusService.IsAsusOptimizationRunning())
            {
                Aura.ApplyBrightness(backlight, "HotKey");
            }

            if (!AsusService.IsOSDRunning())
            {
                string[] backlightNames = new string[] { Properties.Strings.BacklightOff, Properties.Strings.BacklightLow, Properties.Strings.BacklightMid, Properties.Strings.BacklightMax };
                Program.toast.RunToast(backlightNames[backlight], delta > 0 ? ToastIcon.BacklightUp : ToastIcon.BacklightDown);
            }

        }

        public static void ToggleScreenpad()
        {
            int toggle = AppConfig.Is("screenpad_toggle") ? 0 : 1;
            int brightness = toggle == 0 ? -10 : AppConfig.Get("screenpad", 100);

            Debug.WriteLine($"Screenpad toggle = {toggle}");

            ApplyScreenpadAction(brightness, true);

            AppConfig.Set("screenpad_toggle", toggle);

            Program.toast.RunToast($"Screen Pad " + (toggle == 1 ? "On" : "Off"), toggle > 0 ? ToastIcon.BrightnessUp : ToastIcon.BrightnessDown);
        }

        public static void ToggleScreenRate()
        {
            AppConfig.Set("screen_auto", 0);
            ScreenControl.ToggleScreenRate();
        }


        private static string GetAsusPath()
        {
            if (_asusPath == null)
            {
                try
                {
                    using (var searcher = new ManagementObjectSearcher(@"Select * from Win32_SystemDriver WHERE Name='ATKWMIACPIIO'"))
                    {
                        foreach (var driver in searcher.Get())
                        {
                            string path = driver["PathName"].ToString();
                            _asusPath = Path.GetDirectoryName(path);
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.WriteLine(ex.Message);
                }
            }

            return _asusPath;
        }

        public static void ToggleCamera()
        {
            int cameraShutter = Program.acpi.DeviceGet(AsusACPI.CameraShutter);
            Logger.WriteLine("Camera Shutter status: " + cameraShutter);

            int state = cameraShutter & 1;
            int feature = cameraShutter & ~1;

            switch (feature)
            {
                case 0x00000:
                    Program.acpi.DeviceSet(AsusACPI.CameraShutter, state ^ 1,
                        state == 0 ? "CameraShutterOn" : "CameraShutterOff");
                    Program.toast.RunToast(state == 0 ? "Camera Off" : "Camera On");
                    break;
                case 0x40000:
                    Program.toast.RunToast(state == 0 ? "Camera Off" : "Camera On");
                    break;
                case 0xC0000:
                    SetCamera(state ^ 1);
                    break;
                case 0x100000:
                    Program.acpi.DeviceSet(AsusACPI.CameraShutter, 4 | state, "CameraShutter");
                    Program.toast.RunToast(state == 0 ? "Camera On" : "Camera Off");
                    break;
                default:
                    SetCamera(2);
                    break;
            }
        }

        private static void SetCamera(int status, bool toast = true)
        {
            string asusPath = GetAsusPath();

            var cameraStatus = AppConfig.Get("camera_status");
            if (status == 2 && cameraStatus >= 0) status = cameraStatus > 0 ? 0 : 1;

            var result = ProcessHelper.RunCMD($"{asusPath}\\AsusHotkey.exe", $"-MFCameraCommand {status} 1 0", asusPath);
            var cameraLedStatus = Program.acpi.DeviceGet(AsusACPI.CameraLed);
            Logger.WriteLine("Camera LED: " + cameraLedStatus);
            AppConfig.Set("camera_status", status);
            if (toast)
            {
                string statusText = status switch
                {
                    0 => "On",
                    1 => "Off",
                    _ => cameraLedStatus switch
                    {
                        0 => "On",
                        1 => "Off",
                        _ => "Toggled"
                    }
                };
                Program.toast.RunToast($"Camera {statusText}");
            }
        }

        private static void InitCamera()
        {
            var cameraStatus = AppConfig.Get("camera_status");
            if (cameraStatus >= 0) SetCamera(cameraStatus, false);
        }

        private static System.Threading.Timer screenpadActionTimer;
        private static int screenpadBrightnessToSet;
        public static void ApplyScreenpadAction(int brightness, bool instant = true)
        {
            var delay = AppConfig.Get("screenpad_delay", 1500);

            //Action
            Action<int> action = (b) =>
            {
                if (b >= 0) Program.acpi.DeviceSet(AsusACPI.ScreenPadToggle, 1, "ScreenpadOn");
                int[] brightnessValues = [0, 4, 9, 14, 21, 32, 48, 73, 111, 169, 255];
                Program.acpi.DeviceSet(AsusACPI.ScreenPadBrightness, brightnessValues[Math.Min(brightnessValues.Length - 1, Math.Max(0, b / 10))], "Screenpad");
                if (b < 0) Program.acpi.DeviceSet(AsusACPI.ScreenPadToggle, 0, "ScreenpadOff");
            };

            if (delay <= 0 || instant) //instant action
            {
                action(brightness);
            }
            else //delayed action
            {
                //Timer Approach
                if (screenpadActionTimer == null)
                {
                    screenpadActionTimer = new System.Threading.Timer(_ => action(screenpadBrightnessToSet), null, Timeout.Infinite, Timeout.Infinite);
                }
                //Start Timer
                screenpadBrightnessToSet = brightness;
                screenpadActionTimer.Change(delay, Timeout.Infinite);
            }
        }

        public static void SetScreenpad(int delta)
        {
            int brightness = AppConfig.Get("screenpad", 100);

            if (delta == 100)
            {
                if (brightness < 0) brightness = 100;
                else if (brightness >= 100) brightness = 0;
                else brightness = -10;
                ApplyScreenpadAction(brightness, false);
            }
            else
            {
                brightness = Math.Max(Math.Min(100, brightness + delta), 0);
                ApplyScreenpadAction(brightness);
            }

            AppConfig.Set("screenpad", brightness);

            string toast;

            if (brightness < 0) toast = "Off";
            else toast = brightness.ToString() + "%";

            Program.toast.RunToast($"Screen Pad {toast}", delta > 0 ? ToastIcon.BrightnessUp : ToastIcon.BrightnessDown);
        }

        public static void InitScreenpad()
        {
            if (!AppConfig.IsDUO()) return;
            int brightness = AppConfig.Get("screenpad");
            if (brightness != -1) ApplyScreenpadAction(brightness);
        }

        public static void SetStatusLED(bool status)
        {
            Program.acpi.DeviceSet(AsusACPI.StatusLed, status ? 7 : 0, "StatusLED");
        }

        public static void InitStatusLed()
        {
            if (AppConfig.IsAutoStatusLed()) SetStatusLED(true);
        }

        public static void ShutdownStatusLed()
        {
            if (AppConfig.IsAutoStatusLed()) SetStatusLED(false);
        }

        static void LaunchProcess(string command = "")
        {
            if (string.IsNullOrEmpty(command)) return;
            try
            {
                RestrictedProcessHelper.RunAsRestrictedUser(command);
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Failed to run: {command} {ex.Message}");
            }
        }

        static void WatcherEventArrived(object sender, EventArrivedEventArgs e)
        {
            try
            {
                if (e.NewEvent is null) return;
                int EventID = int.Parse(e.NewEvent["EventID"].ToString());
                Logger.WriteLine("WMI event " + EventID);
                if (AppConfig.NoWMI()) return;

                if (EventID == 123) Program.OnChargerEvent();
                if (EventID == 186 || EventID == 194) Program.settingsForm.VisualizeXGM();

                HandleEvent(EventID);
            }
            catch (Exception ex)
            {
                Logger.WriteLine("WMI event error: " + ex.Message);
            }
        }
    }
}
