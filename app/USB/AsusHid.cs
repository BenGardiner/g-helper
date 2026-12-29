using HidSharp;
using HidSharp.Reports;
using System.Text;

namespace GHelper.USB;
public static class AsusHid
{
    public const int ASUS_ID = 0x0b05;

    public const byte INPUT_ID = 0x5a;
    public const byte AURA_ID = 0x5d;

    public static int[] MAIN_AURA_PIDS = { 0x1a30, 0x1854, 0x1869, 0x1866, 0x19b6, 0x1822, 0x1837, 0x1854, 0x184a, 0x183d, 0x8502, 0x1807, 0x17e0, 0x1abe, 0x1b4c, 0x1b6e, 0x1b2c, 0x8854, 0x1CE7, 0x1ce6, 0x1bf2, 0x1bf3, 0x1cd7, 0x1cd8, 0x4b42 };
    public static int[] REAR_LIGHT_PIDS = { 0x18c6 };
    public static int[] ALL_PIDS = MAIN_AURA_PIDS.Concat(REAR_LIGHT_PIDS).ToArray();

    public static readonly object hidLock = new();

    // F3: the bound on a single HID data transfer. Every stream
    // opened in this class (and in RearLampArray, which shares
    // hidLock) gets these timeouts, so one device that never
    // answers can hold a caller — and, through hidLock, every
    // other HID caller — for at most this long per transfer
    // instead of on the OS HID stack's unbounded schedule (a
    // wedged rear controller cost ~3 s per output write in the
    // 2026-12-29 hibernate hang, and nothing bounded a feature
    // transfer at all). Honest limit: HidSharp applies these to
    // data Read/Write only; SetFeature/GetFeature have no
    // HidSharp timeout, so feature transfers remain bounded only
    // by the OS — which is why F3 also narrows the lock (below)
    // and F2 keeps this work off the UI thread.
    public const int HidStreamTimeoutMs = 1000;

    static HidStream OpenWithTimeout(HidDevice device)
    {
        var stream = device.Open();
        stream.ReadTimeout = HidStreamTimeoutMs;
        stream.WriteTimeout = HidStreamTimeoutMs;
        return stream;
    }

    static HidStream? auraStream;
    static int auraFeatLen;
    static byte[]? auraScratch;

    static void EnsureAuraStream()
    {
        if (auraStream != null) return;
        auraStream = FindHidStream(AURA_ID);
        if (auraStream == null) return;
        auraFeatLen = auraStream.Device.GetMaxFeatureReportLength();
        auraScratch = auraFeatLen > 0 ? new byte[auraFeatLen] : null;
    }

    static void DisposeAuraStream()
    {
        auraStream?.Dispose();
        auraStream = null;
        auraFeatLen = 0;
        auraScratch = null;
    }

    public static IEnumerable<HidDevice>? FindDevices(byte reportId, int[]? pids = null)
    {
        IEnumerable<HidDevice> deviceList;

        try
        {
            var allDevices = DeviceList.Local.GetHidDevices(ASUS_ID);
            var filteredDevices = new List<HidDevice>();

            foreach (var device in allDevices)
            {
                try
                {
                    if ((pids != null ? pids.Contains(device.ProductID) : ALL_PIDS.Contains(device.ProductID)) &&
                        device.CanOpen &&
                        device.GetMaxFeatureReportLength() > 0)
                    {
                        filteredDevices.Add(device);
                    }
                }
                catch (Exception ex)
                {
                    Logger.WriteLine($"Error checking HID device {device.ProductID:X}: {ex.Message}");
                }
            }

            deviceList = filteredDevices;
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"Error enumerating HID devices: {ex.Message}");
            yield break;
        }

        foreach (var device in deviceList)
        {
            bool isValid = false;
            try
            {
                isValid = device.GetReportDescriptor().TryGetReport(ReportType.Feature, reportId, out _);
            }
            catch (Exception)
            {
                //Logger.WriteLine($"Error getting report descriptor for device {device.ProductID.ToString("X")}: {ex.Message}");
            }
            if (isValid) yield return device;
        }
    }

    public static HidStream? FindHidStream(byte reportId)
    {
        try
        {
            var devices = FindDevices(reportId);
            if (devices is null) return null;

            if (AppConfig.IsZ13())
            {
                var z13 = devices.Where(device => device.ProductID == 0x1a30).FirstOrDefault();
                if (z13 is not null) return z13.Open();
            }

            if (AppConfig.IsS17() && reportId == INPUT_ID)
            {
                var s17 = devices.Where(device => device.ProductID == 0x18c6).FirstOrDefault();
                if (s17 is not null) return s17.Open();
            }

            if (AppConfig.IsDUO())
            {
                var duo = devices.Where(device => device.ProductID == 0x1cd7 || device.ProductID == 0x1cd8).FirstOrDefault();
                if (duo is not null) return duo.Open();
            }

            foreach (var device in devices)
                Logger.WriteLine($"Input available: {device.DevicePath} {device.ProductID.ToString("X")} {device.GetMaxFeatureReportLength()}");

            return devices.FirstOrDefault()?.Open();
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"Error accessing HID device: {ex.Message}");
        }

        return null;
    }

    public static void WriteInput(byte[] data, string? log = "USB")
    {
        // F3: enumeration and open happen OUTSIDE hidLock; the lock
        // covers only the transfer itself. This used to hold the
        // lock across the whole enumerate-open-write loop, so one
        // slow device stalled every other HID caller behind its
        // enumeration as well as its transfer.
        var devices = FindDevices(INPUT_ID)?.ToList();
        if (devices is null) return;
        foreach (var device in devices)
        {
            try
            {
                using (var stream = OpenWithTimeout(device))
                {
                    var payload = new byte[device.GetMaxFeatureReportLength()];
                    Array.Copy(data, payload, data.Length);
                    lock (hidLock) stream.SetFeature(payload);
                    if (log is not null) Logger.WriteLine($"{log} {device.ProductID.ToString("X")}|{device.GetMaxFeatureReportLength()}: {BitConverter.ToString(data)}");
                }
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"Error setting feature {device.GetMaxFeatureReportLength()} {device.DevicePath}: {BitConverter.ToString(data)} {ex.Message}");

            }
        }
    }

    public static void InitInput(string? log = "Input Init")
    {
        WriteInput([INPUT_ID, .. Encoding.ASCII.GetBytes("ASUS Tech.Inc.")], log);
    }

    public static void Write(byte[] data, string log = "USB")
    {
        Write(new List<byte[]> { data }, log);
    }

    public static void Write(List<byte[]> dataList, string log = "USB", int[]? pids = null)
    {
        var devices = FindDevices(AURA_ID, pids);
        if (devices is null) return;

        // F3: as in WriteInput — the device is opened outside
        // hidLock and the lock covers each transfer only, instead
        // of the whole enumerate-open-write sequence for every
        // device in the list.
        foreach (var device in devices)
            try
            {
                using (var stream = OpenWithTimeout(device))
                    foreach (var data in dataList)
                        try
                        {
                            lock (hidLock) stream.Write(data);
                            if (log is not null) Logger.WriteLine($"{log} {device.ProductID.ToString("X")}: {BitConverter.ToString(data)}");
                        }
                        catch (Exception ex)
                        {
                            if (log is not null) Logger.WriteLine($"Error writing {log} {device.ProductID.ToString("X")}: {ex.Message} {BitConverter.ToString(data)} ");
                        }
            }
            catch (Exception ex)
            {
                if (log is not null) Logger.WriteLine($"Error opening {log} {device.ProductID.ToString("X")}: {ex.Message}");
            }
    }

    public static void SetFeatureAura(byte[] data, bool retry = true)
    {
        EnsureAuraStream();
        if (auraStream == null)
        {
            Logger.WriteLine("Aura stream not found");
            return;
        }

        try
        {
            byte[] payload = data;
            if (auraScratch != null && data.Length < auraFeatLen)
            {
                Array.Clear(auraScratch, 0, auraFeatLen);
                Array.Copy(data, auraScratch, data.Length);
                payload = auraScratch;
            }
            lock (hidLock) auraStream.SetFeature(payload);
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"Error setting feature on HID device: {ex.Message} {BitConverter.ToString(data, 0, Math.Min(16, data.Length))}");
            DisposeAuraStream();
            if (retry) SetFeatureAura(data, false);
        }
    }

    // Cached stream for the rear light's Aura face, used by the rear
    // Synthwave whole-strip fallback (Aura.WriteRearSynthwaveFrame).
    // The fallback writes at animation frame rate; the generic Write
    // path enumerates and opens the device on every call, and driving
    // HidSharp enumeration at frame rate is the prime suspect in the
    // 2026-12-16 USER-object exhaustion crash (Win32Exception 1158).
    // This path opens the device once and reuses the stream; a failed
    // write drops the cache, and re-open attempts are throttled to one
    // per RearStreamRetryMs, so a missing or broken device cannot spin
    // the enumeration either. Nothing is logged per write here — the
    // caller logs fallback state transitions only.
    static HidStream? rearStream;
    static long rearStreamRetryAfter = 0;
    const int RearStreamRetryMs = 5000;

    static void DisposeRearStream()
    {
        rearStream?.Dispose();
        rearStream = null;
    }

    public static bool WriteRearCached(List<byte[]> dataList)
    {
        lock (hidLock)
        {
            if (rearStream == null)
            {
                if (Environment.TickCount64 < rearStreamRetryAfter) return false;
                rearStreamRetryAfter = Environment.TickCount64 + RearStreamRetryMs;
                try
                {
                    var device = FindDevices(AURA_ID, REAR_LIGHT_PIDS)?.FirstOrDefault();
                    if (device == null) return false;
                    rearStream = OpenWithTimeout(device);
                }
                catch (Exception)
                {
                    rearStream = null;
                    return false;
                }
                if (rearStream == null) return false;
                rearStreamRetryAfter = 0;
            }

            try
            {
                foreach (var data in dataList) rearStream.Write(data);
                return true;
            }
            catch (Exception)
            {
                DisposeRearStream();
                rearStreamRetryAfter = Environment.TickCount64 + RearStreamRetryMs;
                return false;
            }
        }
    }

    public static void DebugScanAllAsusDevices()
    {
        try
        {
            var devices = DeviceList.Local.GetHidDevices(ASUS_ID).Where(d => d.CanOpen).ToList();
            Logger.WriteLine($"HID Scan: {devices.Count} openable ASUS device(s) (VID 0x{ASUS_ID:X4})");

            foreach (var device in devices)
            {
                int featLen = -1, outLen = -1, inLen = -1;
                bool hasAura = false, hasInput = false;
                string err = "";

                try { featLen = device.GetMaxFeatureReportLength(); } catch (Exception e) { err += $" feat={e.Message}"; }
                try { outLen = device.GetMaxOutputReportLength(); } catch { }
                try { inLen = device.GetMaxInputReportLength(); } catch { }

                try
                {
                    var desc = device.GetReportDescriptor();
                    hasAura = desc.TryGetReport(ReportType.Feature, AURA_ID, out _);
                    hasInput = desc.TryGetReport(ReportType.Feature, INPUT_ID, out _);
                }
                catch (Exception e) { err += $" desc={e.Message}"; }

                string tag;
                if (MAIN_AURA_PIDS.Contains(device.ProductID)) tag = "[AURA ]";
                else if (REAR_LIGHT_PIDS.Contains(device.ProductID)) tag = "[REAR ]";
                else tag = "[?????]";

                Logger.WriteLine($"HID Scan {tag} PID={device.ProductID:X4} feat={featLen} out={outLen} in={inLen} aura5D={hasAura} input5A={hasInput} path={device.DevicePath}{err}");
            }
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"HID Scan failed: {ex.Message}");
        }
    }

    public static byte[]? AuraProbe(bool query, string log = "Aura Probe")
    {
        var device = FindDevices(AURA_ID)?.FirstOrDefault();
        if (device == null)
        {
            Logger.WriteLine($"{log}: no device");
            return null;
        }

        int featLen = device.GetMaxFeatureReportLength();

        byte[][] primers = [
            [AURA_ID, 0xB9],
            [AURA_ID, .. Encoding.ASCII.GetBytes("ASUS Tech.Inc.")],
        ];
        byte[] queryBytes = [AURA_ID, 0x05, 0x20, 0x31, 0x00, 0x20];

        try
        {
            using var stream = device.Open();

            foreach (var primer in primers)
                stream.Write(primer);
            stream.Write(queryBytes);

            if (!query) return null;

            var response = new byte[featLen];
            response[0] = AURA_ID;
            stream.GetFeature(response);

            for (int i = 0; i < 4; i++)
                if (response[i] != queryBytes[i]) return null;

            Logger.WriteLine($"{log}: {BitConverter.ToString(response)}");
            return response;
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"{log} error: {ex.Message}");
            return null;
        }
    }

}

