using GHelper.AnimeMatrix.Communication;
using GHelper.USB;
using System.Drawing;

namespace GHelper.AnimeMatrix
{
    // Compatibility backend that lets the existing Slash GUI —
    // the Settings "Slash Lighting" panel (brightness + running
    // mode) and the Slash settings form — drive the ROG Flow
    // Z13's rear light bar, whose controller is not an AniMatrix
    // device at all: it is the Aura-face controller (PID 0x18C6)
    // whose second USB interface speaks Microsoft LampArray and
    // enumerates the strip lamp by lamp (RearLampArray). The GUI
    // and AniMatrixControl talk to this class through the same
    // SlashDevice surface they use for the real devices; the
    // AniMatrix HID transport is never touched (SetProvider is a
    // no-op and every transport method is overridden), so the
    // packets meant for an AniMatrix controller can never reach
    // the rear device.
    //
    // What the GUI can honestly do on this backend:
    //
    // - The modes AniMatrixControl renders in software work as
    //   rendered: Static with a custom frame (the slash_custom
    //   config), BatteryLevel (the percentage pattern, refreshed
    //   by the control's timer), Audio and AudioSpectrum (the
    //   audio-reactive patterns). Their monochrome frames are
    //   resampled onto the strip's 11 lamps by measured position
    //   (RearLampArray.BuildTintedFrame) and tinted with the
    //   user's configured rear colour — white when none is set,
    //   which is also what the monochrome original shows.
    // - Dark renders an all-black frame (the bar can legitimately
    //   go dark on this path, unlike the rear Synthwave wipe,
    //   whose all-black refusal lives in its own writer in
    //   Aura.cs, not in the shared SetLamps).
    // - An exactly-black stored rear colour is treated as unset
    //   (white) by this backend's tinted renderings — see
    //   EffectiveTint. As a tint, black silently multiplied
    //   every tinted mode to black (the owner's stored picker
    //   black did exactly that, invisibly: the panel showing
    //   the stored colour is hidden on this backend, and the
    //   untinted wipe kept working). Dark mode and brightness
    //   Off remain this backend's honest dark states. The
    //   substitution is scoped to this backend's consumption:
    //   Aura.RearColor is untouched, so the rear Aura face
    //   still honours a picked black exactly as before.
    // - Synthwave (SlashMode.Synthwave, a fork extra appended to
    //   the enum) is the rear Synthwave wipe offered as a Slash
    //   running mode: AniMatrixControl dispatches it straight to
    //   the wipe's own driver (Aura.StartRearSynthwave, scaled
    //   by the Slash brightness level), so it never reaches this
    //   backend's mode path — SetMode / SetOptions / Save never
    //   see it. On real AniMatrix hardware the Settings combo
    //   greys it out; this backend is the only one that runs it.
    // - Seven of the firmware animations — Bounce, Loading,
    //   Flow, Spectrum, Hazard, Ramp, GameOver — are rendered
    //   on the host by SlashRearAnimations, played as per-lamp
    //   frames over the LampArray face. Bounce, Loading,
    //   Spectrum and Ramp are original interpretations of the
    //   named effects for this strip; Flow, Hazard and GameOver
    //   are reproductions of ASUS's published preview GIFs for
    //   those patterns, measured at 7-segment resolution (see
    //   SlashRearAnimations). None of them is the AniMatrix
    //   firmware effect itself.
    // - The remaining modes (Slash, BitStream, Transmission,
    //   Flux, Phantom, Interfacing, Start, Buzzer,
    //   FX1-FX3) are animations computed by the AniMatrix
    //   controller's firmware from a mode-code byte, with no
    //   host-renderable identity on this strip (see
    //   SlashRearAnimations for the per-mode reasoning). They
    //   are NOT silently dead: selecting one renders a static
    //   frame at the chosen brightness and logs the substitution,
    //   and the Settings combo greys them out on this backend.
    //   The mode list itself is shared with the real devices
    //   (its indices are the stored config), so it cannot be
    //   filtered per backend.
    //
    // Which modes this backend runs is defined once, in
    // RunsOnRearBackend below; the Settings combo's greying and
    // selection revert consult it, so support is a property of
    // the backend, not of the combo.
    //
    // Brightness on this backend is one scale — the Slash level
    // (Dim / Medium / Bright) as level / 3 — applied to every
    // host-rendered frame on its way out: the animation player
    // scales its frames, RenderFrame scales the frames that
    // arrive unscaled (Static custom frames and the static
    // substitution), and the frames that arrive pre-scaled by
    // the base class's own generators (the battery percentage
    // pattern and the audio pattern, which bake the same
    // level / 3 factor into their data — generators shared with
    // the real AniMatrix devices, left untouched) are passed
    // through. There is no device-side brightness on the
    // LampArray face to fall back on; before this was unified,
    // a Static custom frame ignored the brightness combo
    // entirely.
    // - The Slash settings form's toggles are AniMatrix
    //   controller NVRAM flags (boot / sleep / battery
    //   animations, lid behaviour) with no equivalent on this
    //   hardware. They read back as off and writes are dropped
    //   (logged once); the form's interval slider still stores
    //   its config and re-applies the running mode, which is
    //   harmless. Two of the form's power settings are the
    //   exception — they are host behaviour, not device
    //   records, so this backend implements them itself (see
    //   SlashRearPower): the power-saving "Dim on low battery"
    //   flag + dim level, and "Disable on battery". The form
    //   un-greys exactly those controls on this backend.
    // - The backlight timeout (Extra's keyboard_timeout /
    //   keyboard_ac_timeout) applies to this backend's
    //   rendering too, host-side, through the same policy
    //   (SlashRearPower): the timeout's device-side register
    //   lives on the controller's Aura face and Aura keeps
    //   writing it exactly as before (the owner's ruling that
    //   the timeout blanks ALL lights), while the backend
    //   additionally pauses and releases the bar on the same
    //   idle policy, so a Slash-driven bar honours the timeout
    //   whether or not the firmware gates LampArray output by
    //   that register. The backend never writes the register.
    //
    // Ownership of the bar is single-writer, by last action:
    // AniMatrixControl stops the rear Synthwave animator before
    // driving this backend, and Aura.ApplyRearLight yields an
    // active session (YieldActive) before applying a rear mode,
    // so whichever the user touched last owns the strip. While
    // a session is live the battery/audio writers in
    // AniMatrixControl keep calling in, but every frame goes
    // through the session check below; once yielded they no-op.
    public class SlashDeviceRear : SlashDevice
    {
        static SlashDeviceRear? current;
        static bool inertLogged;
        static bool blackTintLogged;
        static int? tintLoggedRaw;

        bool sessionLive;
        SlashMode? pendingMode;
        bool optionsStatus;
        int optionsBrightness;
        int optionsInterval;
        bool undeliveredLogged;

        // The session's own rendered content, remembered so the
        // power policy (SlashRearPower) can repaint it when a
        // suspension lifts or the battery-dim factor changes:
        // the last committed host-rendered animation, or the
        // last one-shot frame (stored pre-scale, with its
        // level-scale flag, so a repaint applies the scales that
        // are current then). Both null while the session has
        // rendered nothing of its own — e.g. while the content
        // is the Synthwave wipe, which AniMatrixControl
        // dispatches to Aura's driver without involving this
        // backend's rendering at all; the policy is inert for
        // such a session by construction.
        (SlashMode mode, int brightness, int interval)? lastAnimation;
        byte[]? lastFrameMono;
        bool lastFrameLevelScale;

        // The modes this backend can run — the single definition
        // of backend support the Settings combo's greying keys
        // off: the software-rendered modes (Static, BatteryLevel,
        // Audio, AudioSpectrum, Dark), the Synthwave fork extra
        // (dispatched to the wipe driver by AniMatrixControl, so
        // it never reaches this class's mode path), and the
        // host-rendered animation interpretations
        // (SlashRearAnimations). Everything else is an AniMatrix
        // firmware animation this backend cannot reproduce.
        public static bool RunsOnRearBackend(SlashMode mode) =>
            mode is SlashMode.Static or SlashMode.BatteryLevel or SlashMode.Audio
                or SlashMode.AudioSpectrum or SlashMode.Dark or SlashMode.Synthwave
                || SlashRearAnimations.IsAnimation(mode);

        public SlashDeviceRear() : base(0x193B)
        {
            // The pattern generators in the base class (battery
            // percentage, audio) work at Length resolution; on
            // this backend that is the strip's own lamp count, so
            // their frames are native and only foreign-resolution
            // frames (an imported 7/35-wide custom pattern, the
            // 7-wide audio-spectrum payload) are resampled.
            Length = RearLampArray.LampCount > 0 ? RearLampArray.LampCount : 11;
        }

        // Called from the base constructor chain, before any
        // instance state exists: it must stay a pure no-op. The
        // AniMatrix HID provider is never created for this
        // backend.
        public override void SetProvider()
        {
        }

        // Safety net: no code path on this backend may emit an
        // AniMatrix packet. All real work goes through the
        // overrides below; anything that still reaches for the
        // packet transport lands here and is dropped.
        public override void Set(Packet packet, string? log = null)
        {
        }

        public override void WakeUp()
        {
            // Nothing to wake: the LampArray face is driven per
            // frame and takes control on the first write.
        }

        public override void Init()
        {
            // No initialisation sequence exists on this backend.
        }

        public override void SetEnabled(bool status = true)
        {
            // Any SetSlash apply supersedes a running animation:
            // the mode being applied restarts the player in Save
            // if it is one of the six, and every other apply —
            // another mode, the Synthwave pick (which SetSlash
            // dispatches to the wipe driver without touching this
            // backend's mode path), brightness Off — must not
            // leave the player painting over it.
            SlashRearAnimations.Stop();
            if (status)
            {
                // Refresh the tint from config at session start,
                // the same read ApplyRearLight performs, so the
                // patterns use the user's current rear colour.
                // Log the resolution (raw stored value -> RGB)
                // whenever it changes: every black-bar report in
                // this stack's history was a guessing game for
                // want of exactly this line.
                int raw = AppConfig.Get("rear_color");
                Aura.SetRearColor(raw);
                if (tintLoggedRaw != raw)
                {
                    tintLoggedRaw = raw;
                    var tint = Aura.RearColor;
                    Logger.WriteLine($"SlashRear: rear tint rear_color={raw} -> RGB({tint.R},{tint.G},{tint.B})");
                }
                blackTintLogged = false;
                sessionLive = true;
                undeliveredLogged = false;
                current = this;
                // Start the power policy's watch for this
                // session (battery dim / off-on-battery /
                // backlight timeout, SlashRearPower). The hooks
                // are registered before the watch starts because
                // its first evaluation runs immediately and can
                // suspend at once.
                SlashRearPower.OnSuspend = PowerSuspend;
                SlashRearPower.OnResume = PowerResume;
                SlashRearPower.OnDimRefresh = PowerDimRefresh;
                SlashRearPower.SessionStarted();
            }
            else if (sessionLive)
            {
                // Brightness Off in the Slash panel: hand the bar
                // back to firmware / the rear Aura face, exactly
                // like the Synthwave animator's stop does.
                SlashRearPower.SessionEnded();
                sessionLive = false;
                lastAnimation = null;
                lastFrameMono = null;
                if (current == this) current = null;
                RearLampArray.Release();
            }
        }

        // Whether a Slash-GUI session currently owns the bar.
        // Aura.ApplyRearLight consults it: while a session is
        // live the Slash panel is the bar's one live UI (the
        // Rear Light panel is hidden on this backend), so an
        // ambient Aura re-apply must not take the bar back —
        // only an explicit rear-light action may, and on this
        // backend there is none while the session is live.
        public static bool SessionLive => current is not null && current.sessionLive;

        // Called by Aura.ApplyRearLight: a rear light mode is
        // being applied, so an active Slash session hands the
        // bar over. The control's battery/audio writers keep
        // calling in afterwards, but with the session down their
        // frames no-op in RenderFrame.
        public static void YieldActive()
        {
            var c = current;
            if (c is null || !c.sessionLive) return;
            SlashRearAnimations.Stop();
            SlashRearPower.SessionEnded();
            c.sessionLive = false;
            c.lastAnimation = null;
            c.lastFrameMono = null;
            current = null;
            RearLampArray.Release();
            Logger.WriteLine("SlashRear: rear light applied, Slash session yielded the bar");
        }

        // Power-policy hooks (SlashRearPower). The policy owns
        // the state machine; these carry out its transitions on
        // the session's own content. A session with no content
        // of its own (the wipe's) is inert here by construction:
        // there is nothing to stop, release or repaint.

        void PowerSuspend(SlashRearPower.Suspension reason)
        {
            if (!sessionLive) return;
            SlashRearAnimations.Stop();
            // Release only if the backend actually put something
            // on the bar: releasing hands the strip back to its
            // Aura-face state, which is the blank the timeout /
            // off-on-battery state means. With no backend
            // content the bar is not ours to release.
            if (lastAnimation is not null || lastFrameMono is not null)
                RearLampArray.Release();
        }

        void PowerResume()
        {
            if (!sessionLive) return;
            RepaintContent();
        }

        void PowerDimRefresh()
        {
            if (!sessionLive || SlashRearPower.IsSuspended) return;
            // The animation player pulls the dim factor per
            // tick, so only a one-shot frame sitting on the
            // strip needs an explicit repaint at the new factor.
            if (lastAnimation is not null) return;
            RepaintContent();
        }

        void RepaintContent()
        {
            if (lastAnimation is { } anim)
            {
                SlashRearAnimations.Start(anim.mode, anim.brightness, anim.interval);
            }
            else if (lastFrameMono is not null)
            {
                RenderFrame(lastFrameMono, lastFrameLevelScale);
            }
        }

        public override void SetMode(SlashMode mode)
        {
            // Recorded, not rendered: on the device the mode is
            // only committed by the SetOptions + Save that follow
            // in AniMatrixControl.SetSlash, and the static
            // substitution needs the brightness SetOptions carries.
            pendingMode = mode;
        }

        public override void SetOptions(bool status, int brightness = 0, int interval = 0)
        {
            optionsStatus = status;
            optionsBrightness = brightness;
            optionsInterval = interval;
            // The interval is a device-side animation parameter
            // on AniMatrix hardware; the host-rendered animations
            // honour it as their pace control (SlashRearAnimations).
            // The other software-rendered modes pace themselves
            // in AniMatrixControl, so for them there is nothing
            // to apply.
        }

        public override void Save()
        {
            if (pendingMode is null) return;
            var mode = pendingMode.Value;
            pendingMode = null;
            if (!optionsStatus) return;

            if (SlashRearAnimations.IsAnimation(mode))
            {
                // Host-rendered interpretation: the player owns
                // the strip until another apply supersedes it.
                // The commit is remembered either way, so a
                // commit that lands while the power policy has
                // the bar suspended starts on resume instead of
                // painting over the blank.
                lastAnimation = (mode, optionsBrightness, optionsInterval);
                lastFrameMono = null;
                if (!SlashRearPower.IsSuspended)
                    SlashRearAnimations.Start(mode, optionsBrightness, optionsInterval);
                return;
            }
            SlashRearAnimations.Stop();
            lastAnimation = null;

            if (mode != SlashMode.Static)
                Logger.WriteLine($"SlashRear: {mode} is an AniMatrix firmware animation, not available on the LampArray backend; showing Static");

            // A one-sample frame renders as a uniform strip,
            // scaled by the Slash brightness level in RenderFrame
            // like every host-rendered frame on this backend.
            RenderFrame(new byte[] { 255 }, applyLevelScale: true);
        }

        public override void SetCustom(byte[] data, string? log = "Static Data")
        {
            SlashRearAnimations.Stop();
            lastAnimation = null;
            // The battery percentage pattern arrives through
            // here with a null log, pre-scaled by the base
            // generator (it bakes the brightness level into the
            // pattern); a logged frame is a raw custom frame
            // (the Static pick, SetEmpty) that nothing has
            // scaled yet.
            RenderFrame(data, applyLevelScale: log is not null);
        }

        public override void ContinueCustom(byte[] data, string? log)
        {
            SlashRearAnimations.Stop();
            lastAnimation = null;
            // The audio pattern arrives pre-scaled by its
            // generator; nothing to apply.
            RenderFrame(data, applyLevelScale: false);
        }

        public override void SetFlag(byte region, bool status)
        {
            // Region 0xAB is the one flag AniMatrixControl itself
            // drives outside the settings form: SlashMode.Dark
            // sets it to switch the strip off. On this backend
            // "off" is a rendered all-black frame.
            if (region == 0xAB)
            {
                SlashRearAnimations.Stop();
                lastAnimation = null;
                RenderFrame(new byte[] { 0 }, applyLevelScale: false);
                return;
            }
            // Region 0xA8 is the power-saving flag the Slash
            // form mirrors next to SetPowerSaving. On this
            // backend the flag is host state (SlashRearPower),
            // persisted in config — the same store SetPowerSaving
            // writes, so the form's two calls can never disagree.
            if (region == 0xA8)
            {
                AppConfig.Set("slash_rear_power_saving", status ? 1 : 0);
                SlashRearPower.SettingsChanged();
                return;
            }
            LogInert();
        }

        public override byte[]? GetRecord(byte region)
        {
            // No device records exist on this backend; the
            // settings form reads every flag as off.
            return null;
        }

        public override bool GetFlag(byte region)
        {
            // The power-saving flag is host state on this
            // backend (see SetFlag 0xA8): the form reads it back
            // from the same store, so the checkbox shows the
            // truth instead of the inert path's blanket "off".
            if (region == 0xA8) return AppConfig.Is("slash_rear_power_saving");
            return false;
        }

        public override void SetRecordByte(byte region, int index, byte value)
        {
            LogInert();
        }

        public override void SetBatteryAnimation(bool status)
        {
            // The device-side battery indicator flag; the
            // BatteryLevel running mode is software-rendered and
            // unaffected.
            LogInert();
        }

        public override void SetPowerSaving(bool status, int percentage = 20)
        {
            // Host-implemented on this backend (SlashRearPower):
            // the flag and the dim level are persisted in config
            // (there is no controller record to hold them), and
            // the policy re-evaluates at once. The level is the
            // form's slash_dim value; writing it here as well
            // keeps the pair in one store whichever of the
            // form's two handlers fired.
            AppConfig.Set("slash_rear_power_saving", status ? 1 : 0);
            AppConfig.Set("slash_dim", percentage);
            Logger.WriteLine($"SlashRear: power saving {(status ? "on" : "off")}, dim level {percentage}% (host-side on this backend)");
            SlashRearPower.SettingsChanged();
        }

        public override void SetLightingOnBattery(bool status)
        {
            // Host-implemented on this backend (SlashRearPower):
            // "lighting on battery" is the inverse of the form's
            // matrix_auto config, which the form itself has
            // already written before calling this — the setting
            // of record is the config; this call is the trigger
            // to apply it now. Nothing is persisted here.
            Logger.WriteLine($"SlashRear: lighting on battery {(status ? "allowed" : "off")} (host-side on this backend)");
            SlashRearPower.SettingsChanged();
        }

        public override void SetLightingOnLidClose(bool status)
        {
            LogInert();
        }

        static void LogInert()
        {
            if (inertLogged) return;
            inertLogged = true;
            Logger.WriteLine("SlashRear: device settings (boot/sleep/battery animations, lid behaviour) do not exist on the LampArray backend and are ignored");
        }

        // The tint this backend's tinted renderings use: the
        // stored rear colour (Aura.RearColor, refreshed from
        // config at session start), except that an exactly-black
        // stored colour — RGB (0,0,0) under any alpha — is
        // treated as unset and renders white. As a tint, black
        // is never an honest choice on this backend: Dark mode
        // and brightness Off already express "dark", while a
        // black tint multiplies every tinted mode (the six
        // animations, Static, BatteryLevel, Audio) to black
        // with no trace anywhere — which is how the owner's
        // stored picker black blacked out the whole Slash panel
        // while the untinted wipe kept working. Scoped to this
        // backend's consumption only: Aura.RearColor itself is
        // not modified, so the rear Aura face still honours a
        // picked black exactly as before, and the wipe (which
        // never reads the tint) is untouched. The substitution
        // is logged once per session.
        public static Color EffectiveTint
        {
            get
            {
                var tint = Aura.RearColor;
                if (tint.R != 0 || tint.G != 0 || tint.B != 0) return tint;
                if (!blackTintLogged)
                {
                    blackTintLogged = true;
                    Logger.WriteLine("SlashRear: stored rear colour is black (RGB 0,0,0) - treating it as unset (white) for tinted Slash modes; Dark and brightness Off remain the dark states on this backend");
                }
                return Color.White;
            }
        }

        // applyLevelScale: the frame carries no brightness yet,
        // so the Slash level (level / 3, read live from config —
        // the same value AniMatrixControl dispatches on) is
        // applied to the mono data before tinting. Frames the
        // base generators pre-scale (battery, audio) pass false.
        // The battery-dim factor (SlashRearPower) composes on
        // top of either path: it is this backend's own policy,
        // so it applies to pre-scaled frames too — the shared
        // generators are not touched.
        void RenderFrame(byte[] mono, bool applyLevelScale)
        {
            if (!sessionLive) return;
            // Remember the frame (pre-scale) even while the
            // power policy has the bar suspended: a pick that
            // lands during a timeout blank is what the resume
            // repaints.
            lastFrameMono = (byte[])mono.Clone();
            lastFrameLevelScale = applyLevelScale;
            // Suspended (timeout blank / off on battery): the
            // blank is a state, not a frame — nothing is
            // emitted, not even an all-black frame.
            if (SlashRearPower.IsSuspended) return;
            double scale = applyLevelScale ? AppConfig.Get("matrix_brightness", 0) / 3.0 : 1.0;
            double dim = SlashRearPower.BatteryDimFactor;
            if (scale < 1.0 || dim < 1.0)
            {
                mono = (byte[])mono.Clone();
                if (scale < 1.0)
                    for (int i = 0; i < mono.Length; i++)
                        mono[i] = (byte)(mono[i] * scale);
                if (dim < 1.0)
                    for (int i = 0; i < mono.Length; i++)
                        mono[i] = (byte)(mono[i] * dim);
            }
            var frame = RearLampArray.BuildTintedFrame(mono, EffectiveTint);
            if (frame is null)
            {
                // The LampArray path is down (probe failed or the
                // driver is in its recovery cooldown): the frame
                // goes nowhere and the bar keeps whatever it had.
                // Log it once per session — a Slash pick that
                // renders nothing must not be silent in the log.
                if (!undeliveredLogged)
                {
                    undeliveredLogged = true;
                    Logger.WriteLine("SlashRear: frame not delivered — the LampArray strip is unavailable (driver recovery may still be pending)");
                }
                return;
            }
            RearLampArray.SetLamps(frame);
        }
    }
}
