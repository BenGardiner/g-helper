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
    static bool broken;
    static bool failLogged;
    static bool controlled;

    // Lamp IDs in physical order along the strip (sorted by the
    // device-reported positions), plus the last frame handed to the
    // device, indexed by lamp ID, for per-lamp change batching.
    static int[] order = Array.Empty<int>();
    static Color[] sent = Array.Empty<Color>();
    static bool[] sentValid = Array.Empty<bool>();

    // Frame positions in up-slash travel order: the order in which
    // a sweep that fills the strip upward visits the lamps, lower
    // end first. Lamp IDs ascend from the strip's UPPER end — lamp
    // 0 sits at (126.3, 42.3) mm, the origin-near end of the slash
    // diagonal — and positions rise with ID along the slash, so
    // position order reversed walks the strip upward: on the Z13
    // the sweep visits lamp 10 first and lamp 0 last. This array is
    // the single definition of the sweep direction; reverse it to
    // flip the sweep.
    static int[] upOrder = Array.Empty<int>();

    static byte RidAttr => (byte)(ridBase + 0x01);
    static byte RidRequest => (byte)(ridBase + 0x02);
    static byte RidResponse => (byte)(ridBase + 0x03);
    static byte RidMulti => (byte)(ridBase + 0x04);
    static byte RidControl => (byte)(ridBase + 0x06);

    public static int LampCount => order.Length;

    // Frame positions in up-slash travel order (see upOrder above).
    public static int[] UpOrder => upOrder;

    public static bool Available
    {
        get
        {
            if (!probed) Probe();
            return !broken && device != null && order.Length > 0;
        }
    }

    static void Probe()
    {
        probed = true;
        device = FindDevice();
        if (device != null && Reopen())
        {
            featLen = device.GetMaxFeatureReportLength();
            ReadLamps(ReadLampCount());
        }

        if (order.Length == 0)
        {
            stream?.Dispose();
            stream = null;
            device = null;
            Logger.WriteLine("RearLampArray: not available");
        }
        else
        {
            Logger.WriteLine($"RearLampArray: rid=0x{ridBase:X2} feat={featLen} lamps={order.Length}");
        }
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

    static bool Reopen()
    {
        if (stream != null) return true;
        try
        {
            stream = device!.Open();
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

        // Physical order along the strip: positions rise monotonically
        // along the slash diagonal, so sorting by X (then Y) walks the
        // strip from one end to the other.
        found.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        order = found.Select(l => l.Id).ToArray();
        upOrder = new int[order.Length];
        for (int i = 0; i < order.Length; i++) upOrder[i] = order.Length - 1 - i;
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
            broken = true; // animator falls back to the Aura path for the rest of the session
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
    public static void Release()
    {
        if (!controlled) return;
        if (Reopen()) Send(new byte[] { RidControl, 0x01 });
        controlled = false;
        for (int i = 0; i < sentValid.Length; i++) sentValid[i] = false;
    }

    // frame: one colour per lamp, in physical (strip) order.
    // Returns false when the frame could not be handed to the device
    // at all, so the caller can fall back for this frame.
    public static bool SetLamps(Color[] frame)
    {
        if (!Available || frame.Length != order.Length) return false;
        if (!Reopen()) return false;
        if (!controlled) Control();
        if (!controlled) return false;

        // Collect the lamps whose colour actually changed this tick.
        var changed = new List<int>();
        for (int pos = 0; pos < order.Length; pos++)
        {
            int id = order[pos];
            if (!sentValid[id] || sent[id] != frame[pos]) changed.Add(id);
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
                report[colOff + i * 4 + 3] = 0xFF;
            }
            Send(report);
            if (broken) return false;
        }

        foreach (int id in changed)
        {
            sent[id] = byId[id];
            sentValid[id] = true;
        }
        return true;
    }
}

// Frame generator for the rear Synthwave chase, ported from the
// WS2812FX C library in the owner's NorthSec badge fork
// (BenGardiner/nsec-badge, branch workshop_badge,
// nrf52/ws2812fx.c): mode_chase_blackout_rainbow(), chase() and
// color_wheel(), with the defaults his commit d2276bac ("set the
// LEDs mode defaults to the kid's favorite") stored in
// nrf52/nsec_storage.c — mode FX_MODE_CHASE_BLACKOUT_RAINBOW,
// speed SUPER_SLOW_SPEED = 5000 (nrf52/nsec_led_settings.h). The
// badge strip had 40 lamps; every formula is written in terms of
// this strip's lamp count exactly as the C code writes it in terms
// of SEGMENT_LENGTH, so the port is the same effect at 11 lamps:
// one full head pass per 5000 ms cycle, colour separation
// 256 / count, step delay 5000 / count ms (the C integer
// divisions). Like the original there is no frontier fade and no
// pause between passes — colours switch hard, one lamp per step.
public sealed class RearSynthwaveChase
{
    const int CycleMs = 5000; // SUPER_SLOW_SPEED

    readonly int count;
    readonly int[] travel; // frame positions in sweep visit order
    readonly Color[] frame; // last frame, indexed by frame position
    int step;  // counter_mode_step: position within the pass
    long call; // counter_mode_call: steps since the effect started

    // travelOrder: frame positions in the order the sweep visits
    // them (RearLampArray.UpOrder on the spatial path); null walks
    // the frame in plain position order.
    public RearSynthwaveChase(int count, int[]? travelOrder)
    {
        this.count = count;
        travel = travelOrder ?? Enumerable.Range(0, count).ToArray();
        frame = new Color[count];
        for (int i = 0; i < count; i++) frame[i] = Color.Black;
    }

    // Milliseconds per chase step: SEGMENT.speed / SEGMENT_LENGTH.
    public double StepMs => (double)CycleMs / count;

    // The colour the frontier painted on the most recent step —
    // what the whole-strip Aura fallback shows for that step.
    public Color CurrentPaint { get; private set; } = Color.Black;

    public Color[] Frame => (Color[])frame.Clone();

    // One chase() call: the lamp the head just vacated takes the
    // step's rainbow colour, the two head lamps go black. Lamps
    // ahead of the head keep the previous pass's colours, so the
    // strip stays lit rainbow with a two-lamp dark gap travelling
    // across it, repainting the gradient — rotated, because the
    // colour index keeps counting across passes — as it goes.
    public void Step()
    {
        int colorSep = 256 / count;
        Color paint = Wheel(((step * colorSep) + (int)(call & 0xFF)) & 0xFF);
        frame[travel[step]] = paint;
        frame[travel[(step + 1) % count]] = Color.Black;
        frame[travel[(step + 2) % count]] = Color.Black;
        CurrentPaint = paint;
        step = (step + 1) % count;
        call++;
    }

    // color_wheel() from the badge source, verbatim: the wheel
    // cycles red -> green -> blue -> red over 256 positions.
    static Color Wheel(int pos)
    {
        pos = 255 - (pos & 0xFF);
        if (pos < 85)
            return Color.FromArgb(255 - pos * 3, 0, pos * 3);
        if (pos < 170)
        {
            pos -= 85;
            return Color.FromArgb(0, pos * 3, 255 - pos * 3);
        }
        pos -= 170;
        return Color.FromArgb(pos * 3, 255 - pos * 3, 0);
    }
}
