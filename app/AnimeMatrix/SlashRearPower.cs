using System.Windows.Forms;

namespace GHelper.AnimeMatrix
{
    // Host-side power policy for the LampArray rear backend
    // (SlashDeviceRear): the two Slash power features the
    // AniMatrix controller applies in firmware from stored
    // records, which on this backend have to be applied by the
    // host instead, because there is no controller firmware
    // behind the LampArray face to apply them.
    //
    // - Battery dim (the Slash form's "Dim on low battery"
    //   power-saving setting): while the machine runs on
    //   battery, the backend's rendered output is scaled by
    //   slash_dim / 100 on top of the Slash brightness level
    //   scale. The flag is the form's own setting; on this
    //   backend it is persisted host-side (config key
    //   slash_rear_power_saving, written by SlashDeviceRear's
    //   SetPowerSaving / SetFlag(0xA8) overrides) because there
    //   is no device record to hold it. The dim amount is a
    //   pure factor the renderers pull per frame
    //   (BatteryDimFactor), so it engages and releases with the
    //   power state without any repaint bookkeeping here.
    // - "Disable on battery" (the form's matrix_auto setting):
    //   while on battery the backend suspends rendering
    //   entirely — the host equivalent of the controller record
    //   that keeps the slash off on battery.
    // - The backlight timeout (Extra's keyboard_timeout /
    //   keyboard_ac_timeout — G-Helper's inactivity timeout for
    //   the keyboard backlight, whose device-side brightness
    //   register Aura writes to every Aura device, the rear
    //   controller included, on the owner's ruling that the
    //   timeout blanks ALL lights): while a Slash session owns
    //   the bar, the backend applies the same policy to its own
    //   rendering — same config keys and defaults, same
    //   power-line split, same idle seam (NativeMethods.
    //   GetIdleTime, the call InputDispatcher.Timer_Elapsed
    //   makes), same edge semantics (blank when idle exceeds
    //   the timeout, restore when it falls back below, hold at
    //   equality). The blank is a host state, not a frame: the
    //   player is stopped and the bar is RELEASED, mirroring
    //   brightness Off, and rendering resumes on activity. The
    //   backend never writes the device-side register — Aura's
    //   path is untouched and keeps doing whatever the device
    //   does with it, so the two mechanisms cannot fight: the
    //   register path never touches LampArray frames, and this
    //   path never touches the register.
    //
    // Layering: this class exists only for the rear backend.
    // SlashDeviceRear starts and stops the watch with its
    // session and registers the suspend / resume / refresh
    // hooks; the renderers (SlashRearAnimations, SlashDeviceRear.
    // RenderFrame) consult the factor and the suspension state.
    // The one reference from outside the backend is the wipe:
    // Aura's WriteRearSynthwaveFrame pulls BatteryDimFactor per
    // frame (2026-12-17 fix, the rear line's own PR — Synthwave
    // work lives in its own PRs). Nothing here is referenced by
    // SlashDevice or AniMatrixControl, and on real AniMatrix
    // hardware the class is never touched — the controller
    // applies both features itself.
    //
    // Scope note: the policy's suspension gates only the
    // backend's own rendering. A session whose content is the
    // rear Synthwave wipe (dispatched by AniMatrixControl to
    // Aura's driver) has no backend content to gate — the
    // backend never committed a frame or an animation for it —
    // so suspension still takes no action there; gating the
    // wipe (timeout blank / off-on-battery) remains a separate,
    // unmade decision. The dim factor is no longer part of that
    // exclusion: since the 2026-12-17 fix the wipe composes it
    // into its effective intensity, so the battery dim reaches
    // both Synthwave sessions as it reaches the backend's modes.
    public static class SlashRearPower
    {
        public enum Suspension { None, Timeout, BatteryOff }

        static System.Timers.Timer? timer;
        static bool watching;
        static bool dimEngaged;
        static Suspension suspended = Suspension.None;

        // The backend's hooks, registered by SlashDeviceRear for
        // the live session: suspend (stop rendering, release the
        // bar), resume (re-render the session's content), and
        // refresh (re-render a one-shot frame at the new dim
        // factor — the player needs no refresh, it pulls the
        // factor per tick).
        internal static Action<Suspension>? OnSuspend;
        internal static Action? OnResume;
        internal static Action? OnDimRefresh;

        // Whether the backend's rendering is currently suspended
        // (timeout blank or off-on-battery). Renderers check
        // this and drop their frames: a suspended session emits
        // nothing, not even an all-black frame — the blank is
        // the release, not a frame.
        public static bool IsSuspended => suspended != Suspension.None;

        public static Suspension SuspensionReason => suspended;

        // The battery-dim factor for the current power state:
        // slash_dim / 100 while the power-saving flag is on and
        // the machine is on battery, else 1. Read live from
        // config on every call, the way RenderFrame reads the
        // brightness level live, so a form change takes effect
        // on the next frame without bookkeeping.
        public static double BatteryDimFactor
        {
            get
            {
                if (!AppConfig.Is("slash_rear_power_saving")) return 1.0;
                if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online) return 1.0;
                int level = AppConfig.Get("slash_dim", 20);
                return Math.Clamp(level, 0, 100) / 100.0;
            }
        }

        // Called by SlashDeviceRear when a Slash session takes
        // the bar: reset the policy state and start the 1 s
        // watch (InputDispatcher's backlight timer cadence).
        // The first evaluation runs immediately, so a session
        // started while already idle past the timeout — or on
        // battery with off-on-battery set — starts suspended
        // rather than flashing the bar for a second.
        internal static void SessionStarted()
        {
            // SetEnabled(true) fires on every SetSlash apply, not
            // just the first: an apply that lands mid-session
            // (including mid-suspension, when the user picks a
            // new mode while the bar is blanked) must not reset
            // the policy state — it just re-evaluates.
            if (watching) { Poll(); return; }
            dimEngaged = false;
            suspended = Suspension.None;
            watching = true;
            Poll();
            if (timer is null)
            {
                timer = new System.Timers.Timer(1000);
                timer.Elapsed += (_, _) => Poll();
            }
            timer.Start();
        }

        // Called when the session ends (brightness Off, or the
        // session yields the bar to a rear light apply): the
        // watch stops and the policy state resets. No resume
        // repaint — the ending path has already released the
        // bar itself.
        internal static void SessionEnded()
        {
            watching = false;
            timer?.Stop();
            dimEngaged = false;
            suspended = Suspension.None;
        }

        // Called by SlashDeviceRear's settings overrides when
        // the user changes the power settings in the Slash form,
        // so the change applies at once instead of within the
        // watch's second.
        internal static void SettingsChanged() => Poll();

        // One policy evaluation: read the seams, work out the
        // desired state, act on transitions. The timer calls
        // this every second; the simulation harness calls it
        // directly, the same way it calls the player's Tick.
        public static void Poll()
        {
            if (!watching) return;
            try
            {
                bool online = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
                double idle = NativeMethods.GetIdleTime().TotalSeconds;
                Evaluate(online, idle);
            }
            catch (Exception ex)
            {
                Logger.WriteLine("SlashRearPower: " + ex.Message);
            }
        }

        // The state machine, seam-free: Poll feeds it the seam
        // values, the harness feeds it the same values. Dim is
        // evaluated before suspension, so a resume repaints at
        // the factor that is current when it happens.
        internal static void Evaluate(bool online, double idleSeconds)
        {
            bool dim = AppConfig.Is("slash_rear_power_saving") && !online;
            if (dim != dimEngaged)
            {
                dimEngaged = dim;
                Logger.WriteLine(dim
                    ? $"SlashRear: battery dim engaged (on battery, slash_dim {AppConfig.Get("slash_dim", 20)}%)"
                    : "SlashRear: battery dim released (AC power)");
                if (suspended == Suspension.None) OnDimRefresh?.Invoke();
            }

            Suspension want = DesiredSuspension(online, idleSeconds);
            if (want == suspended) return;

            if (want != Suspension.None)
            {
                suspended = want;
                Logger.WriteLine(want == Suspension.Timeout
                    ? "SlashRear: bar suspended (backlight timeout) - rendering paused, bar released"
                    : "SlashRear: bar suspended (slash lighting off on battery) - rendering paused, bar released");
                OnSuspend?.Invoke(want);
            }
            else
            {
                var was = suspended;
                suspended = Suspension.None;
                Logger.WriteLine(was == Suspension.Timeout
                    ? "SlashRear: bar resumed (activity after the backlight timeout)"
                    : "SlashRear: bar resumed (AC power)");
                OnResume?.Invoke();
            }
        }

        // The desired suspension for the current inputs, with
        // InputDispatcher's edge semantics for the timeout leg:
        // blank when idle exceeds the timeout, restore when idle
        // falls back below it, and at exact equality hold the
        // current state (its two comparisons leave equality
        // untouched, and so does this).
        static Suspension DesiredSuspension(bool online, double idleSeconds)
        {
            if (!online && AppConfig.Is("matrix_auto")) return Suspension.BatteryOff;

            int timeout = online
                ? AppConfig.Get("keyboard_ac_timeout", 0)
                : AppConfig.Get("keyboard_timeout", 60);
            if (timeout <= 0) return Suspension.None;
            if (idleSeconds > timeout) return Suspension.Timeout;
            if (idleSeconds < timeout) return Suspension.None;
            return suspended == Suspension.Timeout ? Suspension.Timeout : Suspension.None;
        }
    }
}
