using HidSharp;
using HidSharp.Reports;
using System.Drawing;

namespace GHelper.USB;

// LampArray (Microsoft Dynamic Lighting) face of the rear light
// controller (PID 0x18C6, USB interface 1). The same controller's
// Aura face declares itself single-zone (probe Type 0x04) and takes
// only whole-strip hardware modes, but this interface enumerates the
// strip's lamps individually — 11 on the Flow Z13, with physical
// positions along the lid's slash diagonal — and accepts per-lamp
// colour writes. Driven by the rear Synthwave animator for a true
// spatial chase; rear controllers without this interface simply
// never probe successfully and the animator keeps its Aura
// whole-strip fallback. Deliberately separate from AsusLampArray:
// that class binds the keyboard-side device (MAIN_AURA_PIDS, model
// gated) for Dynamic Lighting and is not touched by this one.
public static class RearLampArray
{
    const byte FLAG_COMPLETE = 0x01;
    const int MULTI_MAX = 8;

    static HidDevice? device;
    static HidStream? stream;
    static byte ridBase;
    static int featLen;
    static bool probed;
    static bool probeFailed; // a device was found but could not be read — worth retrying, unlike an absent device
    static bool broken;
    static bool failLogged;
    static bool controlled;

    // Wall-clock bookkeeping for the two recovery paths below. Wall
    // clock on purpose: it advances across a suspend, which is
    // precisely the gap both paths guard (tick counts do not).
    static DateTime lastFrameUtc; // last SetLamps call
    static DateTime failUtc;      // last write failure
    static DateTime missUtc;      // last probe that found NO device (absent, not failed)
    const int GapRevalidateMs = 2000; // silence after which device-state claims are re-validated
    const int RetryCooldownMs = 5000; // delay before a failed device is re-probed

    // Lamp IDs in physical order along the strip (sorted by the
    // device-reported positions), plus the last frame handed to the
    // device, indexed by lamp ID, for per-lamp change batching.
    static int[] order = Array.Empty<int>();
    static Color[] sent = Array.Empty<Color>();
    static bool[] sentValid = Array.Empty<bool>();

    // The per-lamp intensity level (the multi-update's fourth
    // per-lamp byte) of the last frame handed to the device.
    // Callers that never pass an intensity get the long-standing
    // full level, byte-identical to before; a caller that does
    // (the rear Synthwave writer, with its session intensity) has
    // a change of it treated as a change of every lamp, so an
    // intensity-only change is never swallowed by the colour
    // delta cache above.
    static byte sentIntensity = 0xFF;

    // Normalised position (0..1) of each lamp along the strip,
    // in frame order, projected from the measured positions.
    static double[] stripPos = Array.Empty<double>();

    // Frame positions in up-slash travel order: the order in which
    // a sweep that fills the strip upward visits the lamps, lower
    // end first — frame positions ascending, which on this strip
    // (position order == ascending lamp IDs, as probed) paints
    // lamp 0 first and lamp 10 last. Grounded in the owner's
    // MANIFOLD observation (2026-12-05): the order shipped in
    // PR #26-#28 painted positions descending (lamp 10 -> lamp 0)
    // on the inference, drawn from the LampArray spec's coordinate
    // frame, that lamp 0 sits at the slash's upper end — watched
    // from behind the lid, that order sends the frontier DOWN the
    // slash, so the inference was wrong for the rear view and the
    // owner's observation supersedes it (correction recorded in
    // REAR_USB_INTERFACE_MAP.md). This array is the single
    // definition of the sweep direction; reverse it to flip the
    // sweep.
    static int[] upOrder = Array.Empty<int>();

    static byte RidAttr => (byte)(ridBase + 0x01);
    static byte RidRequest => (byte)(ridBase + 0x02);
    static byte RidResponse => (byte)(ridBase + 0x03);
    static byte RidMulti => (byte)(ridBase + 0x04);
    static byte RidControl => (byte)(ridBase + 0x06);

    public static int LampCount => order.Length;

    // Frame positions in up-slash travel order (see upOrder above).
    public static int[] UpOrder => upOrder;

    // Normalised measured position (0..1) of each lamp along the
    // strip, in frame (physical) order. See ReadLamps.
    public static double[] StripPositions => stripPos;

    public static bool Available
    {
        get
        {
            // A failed device is not failed forever: once the retry
            // cooldown has passed, re-probe. A transient failure —
            // classically the first write after a long suspend, on a
            // stream the USB reset / re-enumeration invalidated —
            // used to latch `broken` for the whole session and
            // collapse the rear Synthwave wipe to its whole-strip
            // temporal fallback (one uniform colour cycling through
            // the frontier fade) until the app restarted: the glitch
            // the owner filmed on MANIFOLD after a long suspend
            // (2026-12-07).
            if (broken && failUtc != default && DateTime.UtcNow - failUtc >= TimeSpan.FromMilliseconds(RetryCooldownMs))
                Reprobe();
            if (!probed)
            {
                if (!Probe())
                {
                    if (probeFailed)
                    {
                        // Present but unreadable: retry on the write-failure
                        // cooldown rather than latching "probed" for the
                        // whole session (the pre-recovery behaviour, which
                        // made a transient probe failure at startup a
                        // permanent one).
                        broken = true;
                        failUtc = DateTime.UtcNow;
                    }
                    else
                    {
                        // Absent: NOT a stable fact, whatever the older
                        // comment on Probe() claimed. A rear controller
                        // that misses its enumeration window at launch —
                        // classically in the re-enumeration churn after a
                        // hibernate, which is exactly how the owner's
                        // MANIFOLD unit lost its bar on 2026-12-29 — used
                        // to latch `probed` for the whole session: the
                        // device could come back a minute later and no
                        // code path ever probed again, so the bar stayed
                        // dark until the app restarted. Arm the same
                        // retry cooldown as the failure paths instead;
                        // the re-probe below picks the device up when
                        // it appears.
                        missUtc = DateTime.UtcNow;
                    }
                }
            }
            else if (!broken && device == null && missUtc != default && DateTime.UtcNow - missUtc >= TimeSpan.FromMilliseconds(RetryCooldownMs))
            {
                // The absent-device retry: re-probe at the cooldown
                // cadence until the device appears. Re-arm BEFORE
                // probing so a still-absent device is retried on the
                // same cadence, not on every Available read.
                missUtc = DateTime.UtcNow;
                probed = false;
                if (Probe())
                {
                    missUtc = default;
                    Logger.WriteLine("RearLampArray: device appeared after an absent probe; available again");
                }
                else if (probeFailed)
                {
                    // It appeared between the two probes but cannot
                    // be read: hand over to the write-failure path.
                    broken = true;
                    failUtc = DateTime.UtcNow;
                }
            }
            return !broken && device != null && order.Length > 0;
        }
    }

    static void Reprobe()
    {
        // Commit only on success. The first recovery attempt
        // (PR #34) cleared `broken` and emptied `order` BEFORE
        // probing, so a single failed re-probe — a transient
        // Open() refusal in the re-enumeration window is all it
        // takes — destroyed the last-known-good geometry AND
        // disarmed the retry latch (a failed probe never sets
        // `broken`), leaving the LampArray path dead for the
        // whole session and the Slash backend rendering nothing:
        // an always-black bar that no UI action could revive.
        // Snapshot the good state, probe, and on failure restore
        // it and re-arm the cooldown so recovery keeps retrying
        // until it lands.
        var keepOrder = order;
        var keepStripPos = stripPos;
        var keepUpOrder = upOrder;
        var keepSent = sent;
        var keepSentValid = sentValid;
        var keepSentIntensity = sentIntensity;
        var keepDevice = device;

        controlled = false;
        try { stream?.Dispose(); } catch { }
        stream = null;
        device = null;
        order = Array.Empty<int>();

        if (Probe())
        {
            broken = false;
        }
        else
        {
            order = keepOrder;
            stripPos = keepStripPos;
            upOrder = keepUpOrder;
            sent = keepSent;
            sentValid = keepSentValid;
            sentIntensity = keepSentIntensity;
            device = keepDevice;
            broken = true;
            failUtc = DateTime.UtcNow;
            Logger.WriteLine("RearLampArray: re-probe failed, will retry");
        }
    }

    // Returns true when the strip was probed and its lamps read.
    // Sets probeFailed when a device was found but could not be
    // read (transient — worth a retry); an absent device leaves
    // probeFailed false, and the Available getter retries it on
    // the same cooldown (see missUtc there) — absence at one
    // instant, above all in a post-resume enumeration window, is
    // not a lifetime fact about the machine.
    static bool Probe()
    {
        probed = true;
        probeFailed = false;
        device = FindDevice();
        if (device != null && Reopen())
        {
            featLen = device.GetMaxFeatureReportLength();
            ReadLamps(ReadLampCount());
        }

        if (order.Length == 0)
        {
            probeFailed = device != null;
            stream?.Dispose();
            stream = null;
            device = null;
            Logger.WriteLine("RearLampArray: not available");
            return false;
        }

        Logger.WriteLine($"RearLampArray: rid=0x{ridBase:X2} feat={featLen} lamps={order.Length}");
        return true;
    }

    static HidDevice? FindDevice()
    {
        foreach (byte b in new byte[] { 0x00, 0x40 })
            foreach (var dev in AsusHid.FindDevices((byte)(b + 0x04), AsusHid.REAR_LIGHT_PIDS))
                if (dev.GetReportDescriptor().TryGetReport(ReportType.Feature, (byte)(b + 0x06), out _))
                {
                    ridBase = b;
                    return dev;
                }
        return null;
    }

    // F3: every stream this class opens carries the shared
    // timeout bound (see AsusHid.HidStreamTimeoutMs). The class's
    // transfers are feature reports, which HidSharp cannot time
    // out — the bound covers the data paths and documents the
    // intent; the feature path's protection is the narrowed
    // hidLock plus F2 keeping resume work off the UI thread.
    static HidStream OpenStream(HidDevice dev)
    {
        var s = dev.Open();
        s.ReadTimeout = AsusHid.HidStreamTimeoutMs;
        s.WriteTimeout = AsusHid.HidStreamTimeoutMs;
        return s;
    }

    static bool Reopen()
    {
        if (stream != null) return true;
        try
        {
            stream = OpenStream(device!);
            failLogged = false;
            return true;
        }
        catch (Exception ex)
        {
            if (!failLogged) Logger.WriteLine($"RearLampArray: open failed {ex.Message}");
            failLogged = true;
            return false;
        }
    }

    static int ReadLampCount()
    {
        try
        {
            byte[] attr = new byte[featLen];
            attr[0] = RidAttr;
            lock (AsusHid.hidLock) stream!.GetFeature(attr);
            int count = attr[1] | (attr[2] << 8);
            if (count > 0 && count <= 512) return count;
        }
        catch (Exception ex) { Logger.WriteLine($"RearLampArray: attr read error {ex.Message}"); }
        return 0;
    }

    static void ReadLamps(int count)
    {
        var found = new List<(int Id, int X, int Y)>();
        for (int i = 0; i < count; i++)
        {
            try
            {
                byte[] req = new byte[featLen];
                req[0] = RidRequest; req[1] = (byte)i; req[2] = (byte)(i >> 8);
                byte[] resp = new byte[featLen];
                resp[0] = RidResponse;
                lock (AsusHid.hidLock)
                {
                    stream!.SetFeature(req);
                    stream.GetFeature(resp);
                }
                // Same field anchors as AsusLampArray's reader:
                // X at [3], Y at [7] in the attributes response.
                found.Add((i, BitConverter.ToInt32(resp, 3), BitConverter.ToInt32(resp, 7)));
            }
            catch { }
        }

        // A lamp whose attributes read fails must not vanish
        // silently: the attributes count is the device's own
        // declaration, so a short enumeration is a fault, not a
        // fact. Left silent, every consumer downstream — frame
        // builders, the Slash backend's geometry — would ship a
        // strip shorter than the device declares and nothing
        // anywhere would say so. (The owner's unit reads all 11;
        // the catch is wrong regardless of whether it fires.)
        if (count > 0 && found.Count < count)
            Logger.WriteLine($"RearLampArray: lamp enumeration short - attributes declare {count} lamps, only {found.Count} read; the short count is a fault, not a fact");

        // Physical order along the strip: positions rise monotonically
        // along the slash diagonal, so sorting by X (then Y) walks the
        // strip from one end to the other.
        found.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        order = found.Select(l => l.Id).ToArray();

        // Normalised position of each lamp along the strip, in
        // frame order: the projection of the measured (X, Y) onto
        // the segment from the first lamp to the last, scaled to
        // 0..1. Consumers resampling a foreign-resolution frame
        // onto this strip (the Slash GUI backend) interpolate
        // against these measured positions rather than assuming
        // even spacing.
        stripPos = new double[found.Count];
        if (found.Count > 1)
        {
            double x0 = found[0].X, y0 = found[0].Y;
            double dx = found[found.Count - 1].X - x0, dy = found[found.Count - 1].Y - y0;
            double len2 = dx * dx + dy * dy;
            for (int i = 0; i < found.Count; i++)
                stripPos[i] = len2 > 0 ? Math.Clamp(((found[i].X - x0) * dx + (found[i].Y - y0) * dy) / len2, 0, 1) : 0;
        }
        // Up-slash travel order (see the upOrder field comment):
        // frame positions ascending — lamp 0 is painted first and
        // the frontier climbs the slash as seen from behind.
        upOrder = Enumerable.Range(0, order.Length).ToArray();
        sent = new Color[count];
        sentValid = new bool[count];
    }

    static void Send(byte[] data)
    {
        var s = stream;
        if (s == null) return;
        byte[] buf = new byte[featLen];
        Array.Copy(data, buf, Math.Min(data.Length, featLen));
        try
        {
            lock (AsusHid.hidLock) s.SetFeature(buf);
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"RearLampArray: write error {ex.Message}");
            stream = null;
            controlled = false;
            broken = true; // animator falls back to the Aura path until the retry cooldown in Available re-probes
            failUtc = DateTime.UtcNow;
            // Whatever the device shows now is unknown; a recovered
            // driver must repaint in full, not delta against this cache.
            for (int i = 0; i < sentValid.Length; i++) sentValid[i] = false;
            s.Dispose();
        }
    }

    // Take host control of the strip, mirroring AsusLampArray.Control:
    // autonomous on, then off (host control). The keyboard-stream
    // messages that class also sends (0xC0 mode set, ApplyPower) are
    // keyboard-specific and are not sent to the rear device.
    static void Control()
    {
        Send(new byte[] { RidControl, 0x01 });
        Send(new byte[] { RidControl, 0x00 });
        controlled = stream != null;
    }

    // Hand the strip back to firmware (autonomous mode). The caller
    // re-applies the configured rear mode on the Aura face, which is
    // what owns the strip whenever the animator is not running.
    //
    // Unconditional on purpose: `controlled` is this process's
    // memory of having taken control, but the device's latch
    // outlives the process — an instance that died mid-session
    // (an exe swap on install, a crash, a kill) leaves the strip
    // in host-control mode, and a fresh process whose flag reads
    // "not controlled" would otherwise never hand the strip back,
    // stranding it dark while the Aura face writes to a device
    // that is not the output owner. Sending the autonomous-on
    // report to a strip that is already autonomous is harmless,
    // so release whenever the device can be reached at all.
    public static void Release()
    {
        if (device == null) device = FindDevice();
        if (device != null)
        {
            if (featLen == 0) featLen = device.GetMaxFeatureReportLength();
            if (Reopen()) Send(new byte[] { RidControl, 0x01 });
        }
        controlled = false;
        for (int i = 0; i < sentValid.Length; i++) sentValid[i] = false;
        sentIntensity = 0xFF;
    }

    // frame: one colour per lamp, in physical (strip) order.
    // lampIntensity: the per-lamp intensity level written into
    // every lamp's update alongside its colour — the LampArray
    // face's second, independent brightness channel. The default
    // is the full level every caller has always sent; only the
    // rear Synthwave writer passes its session intensity, so a
    // dimmed session reaches the lamps on both channels.
    // Returns false when the frame could not be handed to the device
    // at all, so the caller can fall back for this frame.
    public static bool SetLamps(Color[] frame, byte lampIntensity = 0xFF)
    {
        if (!Available || frame.Length != order.Length) return false;

        // A long silence between frames — a suspend, a locked
        // session, a stalled timer — voids every host-side claim
        // about the device: while the host was away the controller
        // may have lost power, reset, or re-enumerated, taking its
        // lamp state and host-control mode with it, and the open
        // stream may be stale. Re-validate before trusting the
        // change cache: drop the stream (Reopen reopens it against
        // the device as it now enumerates), re-take control below,
        // and repaint in full. In normal running frames arrive
        // every 50 ms, so this never fires spuriously; the single
        // full repaint after a genuine gap is the sanctioned
        // exception to delta-only writes.
        var now = DateTime.UtcNow;
        if (lastFrameUtc != default && (now - lastFrameUtc).TotalMilliseconds > GapRevalidateMs)
        {
            Logger.WriteLine("RearLampArray: frame gap, re-validating device state");
            // Re-validate on a CANDIDATE stream: the pre-gap
            // stream is disposed only once its replacement is
            // open. The first version of this recovery disposed
            // the working stream first, so a transient Open()
            // refusal in the re-enumeration window dropped the
            // frame outright — on a one-shot write (a Slash
            // static pick, a battery-level tick, both of which
            // always arrive after a gap) the strip simply never
            // changed. Now a failed reopen degrades to the
            // pre-gap stream and the frame is attempted anyway;
            // if that stream is truly dead, Send's own failure
            // path latches `broken` and the cooldown recovery
            // takes over. Either way the change cache is void:
            // repaint in full.
            var fresh = FindDevice();
            HidStream? candidate = null;
            if (fresh != null)
            {
                try { candidate = OpenStream(fresh); }
                catch (Exception ex) { Logger.WriteLine($"RearLampArray: revalidation open failed {ex.Message}"); }
            }
            if (candidate != null)
            {
                try { stream?.Dispose(); } catch { }
                stream = candidate;
                device = fresh;
                controlled = false;
            }
            for (int i = 0; i < sentValid.Length; i++) sentValid[i] = false;
        }
        lastFrameUtc = now;

        if (!Reopen()) return false;
        if (!controlled) Control();
        if (!controlled) return false;

        // Collect the lamps whose colour actually changed this
        // tick. A change of the frame's intensity level counts as
        // a change of every lamp: the intensity byte rides in
        // every lamp's update, and a lamp whose colour truncated
        // to the same byte at the new level (a frontier lamp at
        // fade value 1 scales to 0 at both 1/3 and 2/3) would
        // otherwise never be re-sent at the new intensity.
        bool intensityChanged = lampIntensity != sentIntensity;
        var changed = new List<int>();
        for (int pos = 0; pos < order.Length; pos++)
        {
            int id = order[pos];
            if (intensityChanged || !sentValid[id] || sent[id] != frame[pos]) changed.Add(id);
        }
        if (changed.Count == 0) return true;

        var byId = new Color[sent.Length];
        for (int pos = 0; pos < order.Length; pos++) byId[order[pos]] = frame[pos];

        // Multi-update report, in this device's descriptor order:
        // report ID, update flags (0x55), lamp count (0x03), up to 8
        // lamp IDs (0x21, 16-bit), then per-lamp R/G/B/intensity
        // levels (0x54/0x53/0x52/0x51), lamp-major. Note the flags
        // byte comes FIRST here — the rear descriptor declares
        // 0x55 before 0x03 — unlike AsusLampArray's keyboard-side
        // layout. FLAG_COMPLETE is set only on the frame's last
        // report, so the device applies a frame atomically.
        for (int start = 0; start < changed.Count; start += MULTI_MAX)
        {
            int n = Math.Min(MULTI_MAX, changed.Count - start);
            bool last = start + n >= changed.Count;

            byte[] report = new byte[3 + MULTI_MAX * 2 + MULTI_MAX * 4];
            report[0] = RidMulti;
            report[1] = last ? FLAG_COMPLETE : (byte)0;
            report[2] = (byte)n;
            int idOff = 3, colOff = 3 + MULTI_MAX * 2;
            for (int i = 0; i < n; i++)
            {
                int id = changed[start + i];
                report[idOff + i * 2] = (byte)(id & 0xFF);
                report[idOff + i * 2 + 1] = (byte)(id >> 8);
                Color c = byId[id];
                report[colOff + i * 4] = c.R;
                report[colOff + i * 4 + 1] = c.G;
                report[colOff + i * 4 + 2] = c.B;
                report[colOff + i * 4 + 3] = lampIntensity;
            }
            Send(report);
            if (broken) return false;
        }

        foreach (int id in changed)
        {
            sent[id] = byId[id];
            sentValid[id] = true;
        }
        sentIntensity = lampIntensity;
        return true;
    }

    // Resample a monochrome brightness frame of any resolution
    // (one byte per position, positions spread evenly over 0..1)
    // onto this strip and tint it: each lamp takes the brightness
    // interpolated at its measured normalised position, scaled
    // into the tint colour's channels. Returns null when the
    // strip is unavailable or the input is empty. This is the
    // frame mapping the Slash GUI backend (SlashDeviceRear)
    // renders through; it lives here because the strip's
    // geometry does.
    public static Color[]? BuildTintedFrame(byte[] mono, Color tint)
    {
        if (!Available || mono.Length == 0) return null;
        var frame = new Color[order.Length];
        for (int j = 0; j < order.Length; j++)
        {
            double t = stripPos.Length == order.Length ? stripPos[j]
                : order.Length == 1 ? 0 : (double)j / (order.Length - 1);
            double v = SampleMono(mono, t);
            frame[j] = Color.FromArgb(
                (int)(tint.R * v / 255.0),
                (int)(tint.G * v / 255.0),
                (int)(tint.B * v / 255.0));
        }
        return frame;
    }

    // Linear interpolation of the source frame at normalised
    // position t: source sample i sits at i / (Length - 1).
    static double SampleMono(byte[] mono, double t)
    {
        if (mono.Length == 1) return mono[0];
        double x = Math.Clamp(t, 0, 1) * (mono.Length - 1);
        int i = (int)Math.Floor(x);
        if (i >= mono.Length - 1) return mono[mono.Length - 1];
        double f = x - i;
        return mono[i] + (mono[i + 1] - mono[i]) * f;
    }
}

// Frame generator for the rear Synthwave wipe, cross-checked
// from the owner's two badge-era codebases:
//
// (1) The wipe itself: WS2812FX mode_color_wipe() / color_wipe()
// in BenGardiner/nsec-badge, branch workshop_badge_2019
// (nrf52/src/drivers/ws2812fx.c), with the defaults his commit
// 9a274b4a ("set aesthetic LED pattern defaults", 2021-05-13)
// stored in nrf52/src/app/persistency.c: mode
// FX_MODE_COLOR_WIPE, speed SUPER_SLOW_SPEED = 50000
// (nrf52/src/app/nsec_led_settings.h), brightness MAX_BRIGHTNESS
// (not applied here — G-Helper's own brightness control governs),
// colors[0] = BLUE 0x0000FF, colors[1] = RED 0xFF0000,
// colors[2] = GREEN 0x00FF00, reverse = false. mode_color_wipe
// reads only colors[0] and colors[1]; per the owner's ruling the
// port's cycle is BLUE -> RED only and GREEN is excluded.
// color_wipe() paints ONE lamp per step: steps 0..L-1 fill the
// segment with colors[0], steps L..2L-1 fill it again, in the
// SAME direction, with colors[1]; the step counter wraps modulo
// 2L and the per-step delay is SEGMENT.speed / (SEGMENT_LENGTH
// * 2) — integer division, no fade, no inter-pass pause in the
// original. Later commits on workshop_badge_2019 (6c82ac02,
// 7f205c56, d65bccc, 995d619) touch only the strip length and
// build files, so 9a274b4a's defaults are his latest.
//
// (2) The frontier fade: the wipe's hard frontier switch is the
// weaker of the two sources. The owner's Tomu code
// (BenGardiner/blink1mk3, branch for_tomu_fume_exxtractor,
// firmware/firmware-v30x/main.c + color_funcs.h) fades every
// colour change through the rgbfader: rgb_setDestN() splits
// (dest - curr) into per-tick increments in 100x fixed point
// (step100x = (dest100x - curr100x) / steps, stepcnt = steps + 1)
// and rgb_updateCurrent() advances one increment per
// led_update_millis (10 ms) tick, snapping to dest on the final
// tick. The pattern player hands the fader the line's own
// duration as the step count (pattern_update_next += ttmp * 10),
// so in that code a fade always spans the FULL step interval —
// fade/step ratio 1.0, linear. His pattern there (commit
// d76716d2) is a single line fading all LEDs to white over
// 100 x 10 ms. The port applies that fade model to the wipe's
// frontier lamp: each lamp the wipe paints interpolates
// linearly, in 100x fixed point, from its current colour to the
// phase colour over the full wipe step interval — so the
// frontier sweeps as a moving gradient edge instead of a hard
// jump, and a lamp reaches full colour just as the next step
// fires. The fader's tick here is 50 ms, not the blink1's 10 ms:
// the animator emits frames on a 50 ms timer, so a 10 ms tick
// computed five fade states per emitted frame and four of them
// could never be displayed. At a 50 ms tick a fade still spans
// the full step (68 steps per lamp at 11 lamps) and the frontier
// moves ~3.7 units per tick, at one fifth of the fader work a
// 10 ms tick would cost.
//
// Timing. The badge derivation (the owner's rule of
// 2026-12-05): one colour's frontier crossing of the slash
// takes the same total time as the wipe crossing the badge's
// full strip, from his badge code at 9a274b4a. There the strip
// is NEOPIXEL_COUNT 17 and the per-step delay is
// speed / (2 * LENGTH) = 50000 / 34 = 1470 ms, so the badge
// crossing is 17 x 1470 = 24,990 ms — the formula makes a
// one-colour crossing speed / 2 = 25 s at any strip length, up
// to integer-division residue, and a full two-colour cycle
// equals the speed base itself (2L steps x base / (2L)). Over
// the slash's 11 lamps the badge base gave step =
// (50000 / 2) / 11 in 50 ms ticks = 45 ticks = 2250 ms per
// lamp, crossing 24,750 ms, cycle ~49.5 s — within rounding
// the crossing PR #28 had already shipped (2270 ms per step in
// 10 ms ticks), as recorded in PR #29; his brief 30%-slower
// instruction from the same day was superseded by the badge
// rule before it landed and was not applied.
//
// The owner then ran the PR #29 build on MANIFOLD: the flicker
// was gone and the direction was right (bottom to top), but
// the ~50 s cycle was too fast — his explicit target
// (2026-12-05): the full cycle should take around 75 s. Since
// the cycle equals the speed base under the formula, the
// port's base is now 75000 ms (the badge's own 50000 stays
// recorded above as the derivation's origin; 75000 is the
// owner's direct retime, not a badge value). Over the slash's
// 11 lamps: step = (75000 / 2) / 11 in 50 ms ticks =
// 1500 / 2 / 11 = 68 ticks = 3400 ms per lamp, crossing
// 68 x 11 x 50 = 37,400 ms, full cycle 74,800 ms — around
// 75 s at Normal; Aura speed scales time as before
// (Slow ~149.6 s, Fast ~37.4 s).
public sealed class RearSynthwaveWipe
{
    const int TickMs = 50;       // emission cadence (see the fade note above)
    const int CycleTicks = 1500; // port speed base 75000 ms in 50 ms ticks (owner's 75 s cycle; see the timing note above)

    static readonly Color Blue = Color.FromArgb(0, 0, 255);   // colors[0] 0x0000FF
    static readonly Color Red = Color.FromArgb(255, 0, 0);    // colors[1] 0xFF0000

    readonly int count;
    readonly int[] travel; // frame positions in sweep visit order

    // Per-lamp rgbfader state, indexed by frame position, in
    // 100x fixed point (curr100x / dest100x / step100x / stepcnt),
    // mirroring color_funcs.h field for field.
    readonly int[] currR, currG, currB;
    readonly int[] destR, destG, destB;
    readonly int[] stepR, stepG, stepB;
    readonly int[] stepCnt;

    int step;       // color_wipe counter_mode_step, in [0, 2L)
    int tickInStep; // ticks since the current wipe step fired
    int lastPos;    // frame position the most recent step painted
    double msCarry; // sub-tick remainder from Advance()

    // travelOrder: frame positions in the order the wipe visits
    // them (RearLampArray.UpOrder on the spatial path — lamp 0
    // first, lamp 10 last, so the fill climbs the slash as seen
    // from behind); null walks the frame in plain position order.
    public RearSynthwaveWipe(int count, int[]? travelOrder)
    {
        this.count = count;
        travel = travelOrder ?? Enumerable.Range(0, count).ToArray();
        currR = new int[count]; currG = new int[count]; currB = new int[count];
        destR = new int[count]; destG = new int[count]; destB = new int[count];
        stepR = new int[count]; stepG = new int[count]; stepB = new int[count];
        stepCnt = new int[count];
        FireStep(); // the first wipe step fires as the effect starts
    }

    // Ticks per wipe step: the badge crossing (CycleTicks / 2 —
    // a one-colour crossing is speed / 2 at any strip length)
    // spread over this strip's lamps, integer division as in the C.
    public int StepTicks => (CycleTicks / 2) / count;

    // Milliseconds per wipe step (3400 at 11 lamps).
    public int StepMs => StepTicks * TickMs;

    // The frontier lamp's current interpolated colour — what the
    // whole-strip Aura fallback shows (the one-zone analogue of
    // the frontier fade).
    public Color CurrentPaint => LampColor(lastPos);

    public Color[] Frame
    {
        get
        {
            var f = new Color[count];
            for (int i = 0; i < count; i++) f[i] = LampColor(i);
            return f;
        }
    }

    Color LampColor(int pos) => Color.FromArgb(currR[pos] / 100, currG[pos] / 100, currB[pos] / 100);

    // One color_wipe() call: paint the step's lamp — phase 1
    // (steps 0..L-1) with colors[0], phase 2 (steps L..2L-1)
    // with colors[1], both phases in the same travel direction
    // (his segment reverse = false). Painting means handing the
    // lamp's fader a new destination, per the blink1 model.
    void FireStep()
    {
        int pos = travel[step % count];
        lastPos = pos;
        SetDest(pos, step < count ? Blue : Red, StepTicks);
        step = (step + 1) % (2 * count);
    }

    // rgb_setDestN(): split (dest - curr) into per-tick
    // increments in 100x fixed point; stepcnt = steps + 1.
    void SetDest(int pos, Color color, int steps)
    {
        destR[pos] = color.R * 100;
        destG[pos] = color.G * 100;
        destB[pos] = color.B * 100;
        stepCnt[pos] = steps + 1;
        stepR[pos] = (destR[pos] - currR[pos]) / steps;
        stepG[pos] = (destG[pos] - currG[pos]) / steps;
        stepB[pos] = (destB[pos] - currB[pos]) / steps;
    }

    // rgb_updateCurrent(): one increment per tick; on the final
    // tick snap current to destination exactly.
    void FadeTick()
    {
        for (int i = 0; i < count; i++)
        {
            if (stepCnt[i] == 0) continue;
            stepCnt[i]--;
            if (stepCnt[i] != 0)
            {
                currR[i] += stepR[i];
                currG[i] += stepG[i];
                currB[i] += stepB[i];
            }
            else
            {
                currR[i] = destR[i];
                currG[i] = destG[i];
                currB[i] = destB[i];
            }
        }
    }

    // Advance the effect by elapsed wall time (already scaled by
    // the Aura speed factor at the call site). Time is consumed
    // in 50 ms ticks; each tick advances every active fader, and
    // every StepTicks ticks the next wipe step fires.
    public void Advance(double elapsedMs)
    {
        msCarry += elapsedMs;
        while (msCarry >= TickMs)
        {
            msCarry -= TickMs;
            FadeTick();
            if (++tickInStep >= StepTicks)
            {
                tickInStep = 0;
                FireStep();
            }
        }
    }
}
