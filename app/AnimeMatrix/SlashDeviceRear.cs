using GHelper.AnimeMatrix.Communication;
using GHelper.USB;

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
    // - Synthwave (SlashMode.Synthwave, a fork extra appended to
    //   the enum) is the rear Synthwave wipe offered as a Slash
    //   running mode: AniMatrixControl dispatches it straight to
    //   the wipe's own driver (Aura.StartRearSynthwave, scaled
    //   by the Slash brightness level), so it never reaches this
    //   backend's mode path — SetMode / SetOptions / Save never
    //   see it. On real AniMatrix hardware the Settings combo
    //   greys it out; this backend is the only one that runs it.
    // - The remaining modes (Bounce, Slash, Loading, BitStream,
    //   Transmission, Flow, Flux, Phantom, Spectrum, Hazard,
    //   Interfacing, Ramp, GameOver, Start, Buzzer, FX1-FX3 and
    //   modeless Static) are animations computed by the AniMatrix
    //   controller's firmware from a mode-code byte; the app
    //   carries no frame data for them and the LampArray face
    //   has no animation engine, so they cannot be reproduced.
    //   They are NOT silently dead: selecting one renders a
    //   static frame at the chosen brightness and logs the
    //   substitution. The mode list itself is shared with the
    //   real devices (its indices are the stored config), so it
    //   cannot be filtered per backend.
    // - The Slash settings form's toggles are AniMatrix
    //   controller NVRAM flags (boot / sleep / battery
    //   animations, dim-on-low-battery, lid and battery
    //   behaviour) with no equivalent on this hardware. They
    //   read back as off and writes are dropped (logged once);
    //   the form's interval slider still stores its config and
    //   re-applies the running mode, which is harmless.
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

        bool sessionLive;
        SlashMode? pendingMode;
        bool optionsStatus;
        int optionsBrightness;
        bool undeliveredLogged;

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
            if (status)
            {
                // Refresh the tint from config at session start,
                // the same read ApplyRearLight performs, so the
                // patterns use the user's current rear colour.
                Aura.SetRearColor(AppConfig.Get("rear_color"));
                sessionLive = true;
                undeliveredLogged = false;
                current = this;
            }
            else if (sessionLive)
            {
                // Brightness Off in the Slash panel: hand the bar
                // back to firmware / the rear Aura face, exactly
                // like the Synthwave animator's stop does.
                sessionLive = false;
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
            c.sessionLive = false;
            current = null;
            RearLampArray.Release();
            Logger.WriteLine("SlashRear: rear light applied, Slash session yielded the bar");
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
            // The interval is a device-side animation parameter;
            // the software-rendered modes pace themselves in
            // AniMatrixControl, so there is nothing to apply.
        }

        public override void Save()
        {
            if (pendingMode is null) return;
            var mode = pendingMode.Value;
            pendingMode = null;
            if (!optionsStatus) return;

            if (mode != SlashMode.Static)
                Logger.WriteLine($"SlashRear: {mode} is an AniMatrix firmware animation, not available on the LampArray backend; showing Static");

            // A one-sample frame renders as a uniform strip at
            // the SetOptions brightness (the device scale is
            // brightness * 85.333, as in the base class).
            RenderFrame(new byte[] { (byte)(optionsBrightness * 85.333) });
        }

        public override void SetCustom(byte[] data, string? log = "Static Data")
        {
            RenderFrame(data);
        }

        public override void ContinueCustom(byte[] data, string? log)
        {
            RenderFrame(data);
        }

        public override void SetFlag(byte region, bool status)
        {
            // Region 0xAB is the one flag AniMatrixControl itself
            // drives outside the settings form: SlashMode.Dark
            // sets it to switch the strip off. On this backend
            // "off" is a rendered all-black frame.
            if (region == 0xAB)
            {
                RenderFrame(new byte[] { 0 });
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
            LogInert();
        }

        public override void SetLightingOnBattery(bool status)
        {
            LogInert();
        }

        public override void SetLightingOnLidClose(bool status)
        {
            LogInert();
        }

        static void LogInert()
        {
            if (inertLogged) return;
            inertLogged = true;
            Logger.WriteLine("SlashRear: device settings (boot/sleep/battery animations, power saving, lid/battery behaviour) do not exist on the LampArray backend and are ignored");
        }

        void RenderFrame(byte[] mono)
        {
            if (!sessionLive) return;
            var frame = RearLampArray.BuildTintedFrame(mono, Aura.RearColor);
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
