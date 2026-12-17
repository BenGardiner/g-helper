using GHelper.Helpers;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace GHelper.Gpu.AMD;

// Task Manager-path GPU telemetry fallback (WDDM channel).
//
// When neither the SMU PM table (PawnIO, needs elevation) nor ADL
// (breaks when Adrenalin is uninstalled) can serve the iGPU sensors,
// the readings Task Manager shows are still available unelevated,
// because they come from the WDDM kernel graphics stack rather than
// from a vendor user-mode library:
//
//   * Load %  — the PDH performance counters "\GPU Engine(*)\
//     Utilization Percentage": every engine instance of an adapter is
//     summed and the total capped at 100, the same aggregation the
//     Z13-SMU-Telemetry-Run.ps1 sampler proved against Task Manager
//     on hardware (IDLE 0.2% / LOAD 30.3% avg, 95.2% peak).
//   * Temp °C — D3DKMTQueryAdapterInfo with
//     KMTQAITYPE_ADAPTERPERFDATA (gdi32): the display miniport fills
//     DXGK_ADAPTER_PERFDATA, whose Temperature member is documented
//     by Microsoft as deci-Celsius (1 = 0.1 C). This is the value
//     Task Manager displays (ZenTalk report of 73 C via "D3DKMT
//     adapter perf data, the source Task Manager uses" on a Radeon
//     8060S; Microsoft PowerToys issue #46434 proposes the same).
//   * Memory — the PDH counters "\GPU Adapter Memory(*)\Shared
//     Usage" + "\Dedicated Usage" for the target adapter: the sum
//     Task Manager shows as GPU memory used. The total comes from
//     the object's own limit counters, chosen by enumerating what
//     the object actually offers (the assumed "Shared Limit" /
//     "Dedicated Limit" names do not exist on every Windows build);
//     when no measured total exists at all, total physical RAM is
//     the last-resort total (see GetMemoryInfo). ADL's
//     dedicated-VRAM usage reads 0 on an iGPU — its allocations
//     live in shared memory — so without ADL the memory figure
//     needs this channel too.
//
// Everything here is best-effort: any failure (counter set missing,
// access denied — a restricted account on NFORM was denied the GPU
// Engine counters — driver without perf data, implausible value) is
// logged at most once, and the getters return null instead of
// throwing. Adapter resolution and D3DKMT enumeration failures are
// NOT latched: both are retried on a slow cadence, because a failed
// enumeration at startup (seen on the main Z13 after the Adrenalin
// uninstall, where ADL was already dead) must not silently disable
// the last remaining temperature source for the whole session. The
// all-adapters-failed temperature latch is time-bound for the same
// reason (a transient all-fail in the seconds after resume from
// suspend, while the adapters re-enumerate, latched it for the
// session), and a resolved adapter LUID that the PDH sums no longer
// contain — LUIDs change across suspend/resume — is dropped and
// re-resolved instead of being trusted forever.
internal static class WddmGpuFallback
{
    private static readonly object Lock = new();

    // Poll at the same cadence as the SMU cache in AmdGpuControl.
    private const int CacheMs = 2000;

    // ------------------------------------------------------------------
    // Adapter selection. PDH instance names and D3DKMT both key
    // adapters by LUID, so one resolved target LUID serves both
    // sources. Resolution order: the only D3DKMT adapter; else the
    // first D3DKMT adapter that also owns PDH engine instances; else,
    // when D3DKMT enumeration fails entirely, a lone PDH adapter.
    //
    // A failed resolution is NOT latched (the original code latched
    // the first failure for the whole session, silently: no log line,
    // no readings, no recovery). Resolution is retried at most once
    // per ResolveRetryMs; the failure is logged once per session with
    // the counts that produced it, and a success after a failure is
    // logged once as well.
    // ------------------------------------------------------------------
    private const int ResolveRetryMs = 30000;

    private static bool _adapterResolved;
    private static ulong? _targetLuid;
    private static long _resolveAttemptTime = -ResolveRetryMs;
    private static bool _resolveFailureLogged;
    private static bool _resolveFailedBefore;
    private static bool _luidMissLogged;

    private static ulong? TargetLuid()
    {
        if (_adapterResolved) return _targetLuid;

        long now = Environment.TickCount64;
        if (now - _resolveAttemptTime < ResolveRetryMs) return null;
        _resolveAttemptTime = now;

        List<ulong> adapters = Kmt.EnumAdapterLuids();
        int pdhCount = 0;
        if (adapters.Count == 1)
        {
            _targetLuid = adapters[0];
        }
        else if (adapters.Count > 1)
        {
            HashSet<ulong> pdhLuids = Pdh.PeekAdapterLuids();
            pdhCount = pdhLuids.Count;
            foreach (ulong luid in adapters)
                if (pdhLuids.Contains(luid))
                {
                    _targetLuid = luid;
                    break;
                }
            _targetLuid ??= adapters[0];
        }
        else
        {
            HashSet<ulong> only = Pdh.PeekAdapterLuids();
            pdhCount = only.Count;
            if (only.Count == 1)
                foreach (ulong luid in only)
                    _targetLuid = luid;
        }

        if (_targetLuid is not null)
        {
            _adapterResolved = true;
            if (_resolveFailedBefore)
            {
                _resolveFailedBefore = false;
                Logger.WriteLine($"GPU fallback: display adapter resolved on retry (LUID 0x{_targetLuid:X16})");
            }
            if (_luidMissLogged)
            {
                _luidMissLogged = false;
                Logger.WriteLine($"GPU fallback: display adapter re-resolved after PDH miss (LUID 0x{_targetLuid:X16})");
            }
            return _targetLuid;
        }

        _resolveFailedBefore = true;
        if (!_resolveFailureLogged)
        {
            _resolveFailureLogged = true;
            Logger.WriteLine($"GPU fallback: no display adapter resolved (D3DKMT enumeration returned {adapters.Count}, PDH adapters {pdhCount}); will retry");
        }
        return null;
    }

    // Drops the latched adapter resolution (see GetLoadPercent):
    // the next TargetLuid call re-resolves against the current
    // adapter set, throttled by ResolveRetryMs as usual, so a
    // stale LUID cannot spin re-resolution on every poll.
    private static void InvalidateTargetLuid(ulong staleLuid)
    {
        _adapterResolved = false;
        _targetLuid = null;
        if (!_luidMissLogged)
        {
            _luidMissLogged = true;
            Logger.WriteLine($"GPU fallback: resolved adapter (LUID 0x{staleLuid:X16}) absent from PDH GPU Engine sums; will re-resolve");
        }
    }

    // ------------------------------------------------------------------
    // Load % via PDH GPU Engine counters
    // ------------------------------------------------------------------
    private static int? _load;
    private static long _loadTime = -CacheMs;

    public static int? GetLoadPercent()
    {
        lock (Lock)
        {
            if (Environment.TickCount64 - _loadTime < CacheMs) return _load;
            _loadTime = Environment.TickCount64;
            _load = null;

            ulong? luid = TargetLuid();
            if (luid is null) return null;

            Dictionary<ulong, double>? sums = Pdh.CollectAdapterSums();
            if (sums is null) return null;

            if (!sums.TryGetValue((ulong)luid, out double total))
            {
                // The sums were read but hold no instance for the
                // resolved adapter: its LUID went stale. Adapter
                // LUIDs change across suspend/resume, so after a
                // resume the PDH instances are keyed by LUIDs the
                // latched resolution predates, and trusting it
                // returned null for the rest of the session. Drop
                // the resolution and retry once against the sums
                // already collected; if re-resolution is throttled
                // or also misses, the next poll tries again.
                InvalidateTargetLuid((ulong)luid);
                ulong? reresolved = TargetLuid();
                if (reresolved is null || !sums.TryGetValue((ulong)reresolved, out total))
                    return null;
            }
            _load = (int)Math.Round(Math.Clamp(total, 0, 100));
            return _load;
        }
    }

    // ------------------------------------------------------------------
    // Temperature via D3DKMT adapter perf data
    // ------------------------------------------------------------------
    private static int? _temp;
    private static long _tempTime = -CacheMs;

    public static int? GetTemperatureC()
    {
        lock (Lock)
        {
            if (Environment.TickCount64 - _tempTime < CacheMs) return _temp;
            _tempTime = Environment.TickCount64;
            _temp = null;

            // A previous all-adapters-failed latch expires on its
            // cooldown; clearing it here gives this poll one fresh
            // query round (see Kmt.ClearTempLatchIfCooldownElapsed).
            Kmt.ClearTempLatchIfCooldownElapsed();

            // The resolved target adapter goes first; if it yields no
            // plausible temperature, every other enumerated adapter is
            // tried in order — perf data can live on an adapter that
            // adapter selection did not pick.
            var tried = new HashSet<ulong>();
            ulong? target = TargetLuid();
            if (target is not null)
            {
                tried.Add((ulong)target);
                _temp = Kmt.QueryTemperatureC((ulong)target);
                if (_temp is not null) return _temp;
            }

            foreach (ulong luid in Kmt.EnumAdapterLuids())
            {
                if (!tried.Add(luid)) continue;
                _temp = Kmt.QueryTemperatureC(luid);
                if (_temp is not null) return _temp;
            }

            // Every adapter we know about hard-failed: latch the
            // temperature source off (with one log line) instead of
            // re-querying broken adapters on every poll. The latch
            // is time-bound (Kmt.TempRetryMs), not a session
            // sentence — see ClearTempLatchIfCooldownElapsed. An
            // adapter that answered with no sensor (temperature 0)
            // is not a failure and does not count towards the latch.
            if (tried.Count > 0)
            {
                bool allFailed = true;
                foreach (ulong luid in tried)
                    if (!Kmt.IsTempAdapterFailed(luid)) { allFailed = false; break; }
                if (allFailed) Kmt.LatchTempFailed();
            }
            return _temp;
        }
    }

    // ------------------------------------------------------------------
    // Memory via PDH GPU Adapter Memory counters: Shared Usage +
    // Dedicated Usage of the target adapter (the figure Task Manager
    // shows as GPU memory used). Total preference order: the PDH
    // limit total when the object offers one, else total physical
    // RAM as the last resort — so a non-null return always carries a
    // total > 0 alongside the used figure. (The consumer gates on
    // totalMb > 0; a valid used reading with no total anywhere was
    // silently dropped before this.) Null when the counters cannot
    // be read or the adapter has no instance in the set.
    // ------------------------------------------------------------------
    private static (long usedMb, long totalMb)? _memory;
    private static long _memoryTime = -CacheMs;

    public static (long usedMb, long totalMb)? GetMemoryInfo()
    {
        lock (Lock)
        {
            if (Environment.TickCount64 - _memoryTime < CacheMs) return _memory;
            _memoryTime = Environment.TickCount64;
            _memory = null;

            ulong? luid = TargetLuid();
            if (luid is null) return null;

            (double usedBytes, double totalBytes)? mem = Pdh.CollectMemory((ulong)luid);
            if (mem is null) return null;

            long usedMb = (long)Math.Round(mem.Value.usedBytes / (1024.0 * 1024.0));
            long totalMb = (long)Math.Round(mem.Value.totalBytes / (1024.0 * 1024.0));
            if (totalMb <= 0) totalMb = TotalPhysicalRamMb();
            _memory = (usedMb, totalMb);
            return _memory;
        }
    }

    // Last-resort memory total: total physical RAM. A shared-memory
    // iGPU's allocations are bounded by system RAM, so the used
    // figure (the headline number) stays exact and the percentage
    // reads conservative rather than fabricated. Used ONLY when no
    // measured total exists (no ADL total, no PDH limit counters);
    // logged once when it first engages.
    private static long _ramTotalMb = -1;
    private static bool _ramTotalLogged;

    private static long TotalPhysicalRamMb()
    {
        if (_ramTotalMb < 0)
        {
            _ramTotalMb = 0;
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
                _ramTotalMb = (long)(status.ullTotalPhys / (1024UL * 1024UL));
        }
        if (_ramTotalMb > 0 && !_ramTotalLogged)
        {
            _ramTotalLogged = true;
            Logger.WriteLine("GPU fallback: no measured memory total available; using system RAM as the total");
        }
        return _ramTotalMb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    // ==================================================================
    // PDH: one query per counter set (GPU Engine, GPU Adapter
    // Memory), each opened once and reused; wildcard counters whose
    // formatted arrays are re-read on every collect.
    // ==================================================================
    private static class Pdh
    {
        private const uint PDH_FMT_DOUBLE = 0x00000200;
        private const uint PDH_MORE_DATA = 0x800007D2;

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(string? szDataSource, nint dwUserData, out nint phQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(nint hQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArrayW(nint hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, nint ItemBuffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(nint hQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhExpandWildCardPathW(string? szDataSource, string szWildCardPath, nint mszExpandedPathList, ref uint pcchPathListLength, uint dwFlags);

        [StructLayout(LayoutKind.Explicit)]
        private struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double doubleValue;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PDH_FMT_COUNTERVALUE_ITEM
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string? szName;
            public PDH_FMT_COUNTERVALUE FmtValue;
        }

        // Instance names look like:
        // pid_1234_luid_0x00000000_0x00ABCDEF_phys_0_eng_0_engtype_3D
        private static readonly Regex LuidPattern = new(@"luid_0x([0-9a-fA-F]+)_0x([0-9a-fA-F]+)", RegexOptions.Compiled);

        private static nint _query;
        private static nint _counter;
        private static bool _failed;

        private static bool EnsureQuery()
        {
            if (_counter != nint.Zero) return true;
            if (_failed) return false;

            try
            {
                // English counter path: the counter set name is
                // localized on non-English Windows installs.
                if (PdhOpenQuery(null, nint.Zero, out _query) != 0 ||
                    PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", nint.Zero, out _counter) != 0)
                {
                    Disable("counter set unavailable");
                    return false;
                }
                // Rate counters need a priming collect before the
                // first formatted read returns valid data.
                PdhCollectQueryData(_query);
                return true;
            }
            catch (Exception ex)
            {
                Disable(ex.Message);
                return false;
            }
        }

        private static void Disable(string reason)
        {
            _failed = true;
            if (_query != nint.Zero)
            {
                try { PdhCloseQuery(_query); } catch { }
                _query = nint.Zero;
                _counter = nint.Zero;
            }
            Logger.WriteLine($"GPU fallback: PDH GPU Engine counters unavailable ({reason}); load fallback disabled");
        }

        // Adapter LUIDs that own at least one engine instance; used
        // only for adapter selection, so an empty set is not an error.
        public static HashSet<ulong> PeekAdapterLuids()
        {
            Dictionary<ulong, double>? sums = CollectAdapterSums();
            return sums is null ? new HashSet<ulong>() : new HashSet<ulong>(sums.Keys);
        }

        // One formatted-array read of a wildcard counter: the valid
        // (instance name, value) pairs, values clamped at 0. Null when
        // the array cannot be read at all.
        private static List<(string Name, double Value)>? ReadCounterArray(nint counter)
        {
            uint bufferSize = 0, itemCount = 0;
            uint status = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, nint.Zero);
            if (status != PDH_MORE_DATA || bufferSize == 0) return null;

            nint buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                status = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, buffer);
                if (status != 0) return null;

                int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                var items = new List<(string Name, double Value)>();
                for (int i = 0; i < itemCount; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(buffer + i * itemSize);
                    // 0 = valid data, 1 = new data; anything else
                    // (no data, invalid data) is skipped.
                    if (item.FmtValue.CStatus > 1 || item.szName is null) continue;
                    items.Add((item.szName, Math.Max(0, item.FmtValue.doubleValue)));
                }
                return items;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static ulong? ParseLuid(string instanceName)
        {
            Match m = LuidPattern.Match(instanceName);
            if (!m.Success) return null;
            return (Convert.ToUInt64(m.Groups[1].Value, 16) << 32)
                 | Convert.ToUInt64(m.Groups[2].Value, 16);
        }

        // Sum of every engine instance per adapter LUID, or null when
        // the counters cannot be read at all.
        public static Dictionary<ulong, double>? CollectAdapterSums()
        {
            if (!EnsureQuery()) return null;

            try
            {
                uint status = PdhCollectQueryData(_query);
                if (status != 0)
                {
                    Disable($"collect failed 0x{status:X8}");
                    return null;
                }

                var items = ReadCounterArray(_counter);
                if (items is null) return null;

                var sums = new Dictionary<ulong, double>();
                foreach (var (name, value) in items)
                {
                    if (ParseLuid(name) is not ulong luid) continue;
                    sums[luid] = sums.GetValueOrDefault(luid) + value;
                }
                return sums;
            }
            catch (Exception ex)
            {
                Disable(ex.Message);
                return null;
            }
        }

        // --------------------------------------------------------------
        // GPU Adapter Memory: a second query with its own failure
        // latch, so a denied or missing memory counter set never takes
        // the engine counters down with it (and vice versa). Instance
        // names are "luid_0x00000000_0x00ABCDEF_phys_0"; the usage and
        // limit values are raw byte counts.
        // --------------------------------------------------------------
        private static nint _memQuery;
        private static nint _memSharedUsage;
        private static nint _memDedicatedUsage;
        private static readonly List<nint> _memLimits = new();
        private static bool _memFailed;
        private static bool _memCountersLogged;
        private static bool _memLimitUnavailableLogged;
        private static bool _memTotalUnavailableLogged;

        private static bool EnsureMemoryQuery()
        {
            if (_memSharedUsage != nint.Zero) return true;
            if (_memFailed) return false;

            try
            {
                uint status = PdhOpenQuery(null, nint.Zero, out _memQuery);
                if (status != 0)
                {
                    DisableMemory($"query open failed 0x{status:X8}");
                    return false;
                }

                // Counters are added INDIVIDUALLY. The usage counters
                // are REQUIRED — without either there is no used
                // figure at all — and a failure names the exact
                // counter and PDH status. (The original all-or-nothing
                // setup reported a generic "counter set unavailable"
                // and let one missing counter kill the whole tier.)
                status = PdhAddEnglishCounterW(_memQuery, @"\GPU Adapter Memory(*)\Shared Usage", nint.Zero, out _memSharedUsage);
                if (status != 0)
                {
                    _memSharedUsage = nint.Zero;
                    DisableMemory($"Shared Usage add failed 0x{status:X8}");
                    return false;
                }
                status = PdhAddEnglishCounterW(_memQuery, @"\GPU Adapter Memory(*)\Dedicated Usage", nint.Zero, out _memDedicatedUsage);
                if (status != 0)
                {
                    _memDedicatedUsage = nint.Zero;
                    DisableMemory($"Dedicated Usage add failed 0x{status:X8}");
                    return false;
                }

                // The limit counters are OPTIONAL: they only supply
                // the total, and GetVramInfo prefers the ADL total
                // when ADL knows one. Their names are NOT assumed:
                // on the user's main Z13 neither "Shared Limit" nor
                // "Dedicated Limit" exists, so the total counters
                // are chosen from the counters the object actually
                // offers (enumerated once, logged) — preferring
                // those two names, accepting any name containing
                // "Limit". If enumeration itself fails, the two
                // assumed names are tried as before. When no limit
                // counter can be added the PDH total is 0, and
                // GetMemoryInfo's last-resort total applies.
                List<string>? present = EnumerateMemoryCounterNames();
                List<string> limitNames;
                if (present is not null)
                {
                    limitNames = present.Where(n => n == "Shared Limit" || n == "Dedicated Limit").ToList();
                    if (limitNames.Count == 0)
                        limitNames = present.Where(n => n.Contains("Limit", StringComparison.OrdinalIgnoreCase)).ToList();
                }
                else
                {
                    limitNames = new List<string> { "Shared Limit", "Dedicated Limit" };
                }
                foreach (string name in limitNames)
                {
                    if (PdhAddEnglishCounterW(_memQuery, $@"\GPU Adapter Memory(*)\{name}", nint.Zero, out nint handle) == 0
                        && handle != nint.Zero)
                        _memLimits.Add(handle);
                }
                if (_memLimits.Count == 0)
                    NoteMemLimitUnavailable();

                // Usage/limit counters are raw values, not rates, but
                // a collect is still needed before the first read.
                PdhCollectQueryData(_memQuery);
                return true;
            }
            catch (Exception ex)
            {
                DisableMemory(ex.Message);
                return false;
            }
        }

        // The distinct counter names the "GPU Adapter Memory"
        // object actually offers on this Windows, from expanding the
        // wildcard path (every instance, every counter). Logged once
        // per session — names only, one line — so the next machine
        // whose total is missing shows exactly what its object
        // provides. Null when the expansion itself fails; the caller
        // then falls back to the assumed counter names.
        private static List<string>? EnumerateMemoryCounterNames()
        {
            try
            {
                uint chars = 0;
                uint status = PdhExpandWildCardPathW(null, @"\GPU Adapter Memory(*)\*", nint.Zero, ref chars, 0);
                if (status != PDH_MORE_DATA || chars == 0) return null;

                nint buffer = Marshal.AllocHGlobal((int)chars * sizeof(char));
                try
                {
                    status = PdhExpandWildCardPathW(null, @"\GPU Adapter Memory(*)\*", buffer, ref chars, 0);
                    if (status != 0) return null;

                    // The result is a multi-string: NUL-separated
                    // paths, closed by an empty string. Read it whole
                    // (embedded NULs survive as '\0') and split.
                    string all = Marshal.PtrToStringUni(buffer, (int)chars) ?? string.Empty;
                    var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string path in all.Split('\0'))
                    {
                        if (path.Length == 0) continue;
                        int cut = path.LastIndexOf('\\');
                        if (cut >= 0 && cut + 1 < path.Length)
                            names.Add(path.Substring(cut + 1));
                    }
                    if (names.Count == 0) return null;

                    if (!_memCountersLogged)
                    {
                        _memCountersLogged = true;
                        Logger.WriteLine($"GPU fallback: PDH GPU Adapter Memory counters present: {string.Join(", ", names)}");
                    }
                    return names.ToList();
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return null;
            }
        }

        private static void NoteMemLimitUnavailable()
        {
            if (_memLimitUnavailableLogged) return;
            _memLimitUnavailableLogged = true;
            Logger.WriteLine("GPU fallback: PDH GPU Adapter Memory limit counters unavailable; memory total will come from ADL when available");
        }

        private static void NoteMemTotalUnavailable()
        {
            if (_memTotalUnavailableLogged) return;
            _memTotalUnavailableLogged = true;
            Logger.WriteLine("GPU fallback: PDH GPU Adapter Memory total unavailable (no limit counter values); memory total will come from ADL when available");
        }

        private static void DisableMemory(string reason)
        {
            _memFailed = true;
            if (_memQuery != nint.Zero)
            {
                try { PdhCloseQuery(_memQuery); } catch { }
                _memQuery = nint.Zero;
                _memSharedUsage = nint.Zero;
                _memDedicatedUsage = nint.Zero;
                _memLimits.Clear();
            }
            Logger.WriteLine($"GPU fallback: PDH GPU Adapter Memory counters unavailable ({reason}); memory fallback disabled");
        }

        private static double? ValueForAdapter(nint counter, ulong targetLuid)
        {
            var items = ReadCounterArray(counter);
            if (items is null) return null;
            foreach (var (name, value) in items)
                if (ParseLuid(name) == targetLuid) return value;
            return null;
        }

        // (used, total) byte counts for one adapter, or null when the
        // counters cannot be read or the adapter has neither a shared
        // nor a dedicated usage instance.
        public static (double usedBytes, double totalBytes)? CollectMemory(ulong targetLuid)
        {
            if (!EnsureMemoryQuery()) return null;

            try
            {
                uint status = PdhCollectQueryData(_memQuery);
                if (status != 0)
                {
                    DisableMemory($"collect failed 0x{status:X8}");
                    return null;
                }

                double? sharedUsage = ValueForAdapter(_memSharedUsage, targetLuid);
                double? dedicatedUsage = ValueForAdapter(_memDedicatedUsage, targetLuid);
                if (sharedUsage is null && dedicatedUsage is null) return null;

                double used = (sharedUsage ?? 0) + (dedicatedUsage ?? 0);
                // The total is the sum of whichever limit counters
                // setup could add (see EnsureMemoryQuery); an empty
                // list — no limit counter exists on this Windows —
                // leaves it 0, and GetMemoryInfo's last-resort total
                // takes over.
                double total = 0;
                foreach (nint limit in _memLimits)
                    total += ValueForAdapter(limit, targetLuid) ?? 0;
                if (used > 0 && total <= 0) NoteMemTotalUnavailable();
                return (used, total);
            }
            catch (Exception ex)
            {
                DisableMemory(ex.Message);
                return null;
            }
        }
    }

    // ==================================================================
    // D3DKMT (gdi32): adapter enumeration + ADAPTERPERFDATA temperature
    // ==================================================================
    private static class Kmt
    {
        // KMTQUERYADAPTERINFOTYPE.KMTQAITYPE_ADAPTERPERFDATA.
        // d3dkmthk.h does not assign the number in the public docs;
        // 62 is the value in the WDK header order and in shipping
        // open-source readers (see notes). The output struct is 64
        // bytes with Temperature (deci-Celsius) at offset 56, per
        // Microsoft's DXGK_ADAPTER_PERFDATA documentation.
        private const int KmtqAdapterPerfData = 62;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ENUMADAPTERS
        {
            public uint NumAdapters;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public D3DKMT_ADAPTERINFO[] Adapters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ADAPTERINFO
        {
            public uint hAdapter;
            public LUID AdapterLuid;
            public uint NumOfSources;
            public int bPresent;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_OPENADAPTERFROMLUID
        {
            public LUID AdapterLuid;
            public uint hAdapter;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_CLOSEADAPTER
        {
            public uint hAdapter;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_QUERYADAPTERINFO
        {
            public uint hAdapter;
            public int Type;
            public nint pPrivateDriverData;
            public uint PrivateDriverDataSize;
        }

        // User-mode twin of DXGK_ADAPTER_PERFDATA (d3dkmdt.h):
        // Temperature is "the main temperature sensors reading in
        // decimal Celsius. 1 = 0.1C".
        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ADAPTER_PERFDATA
        {
            public uint PhysicalAdapterIndex;
            public ulong MemoryFrequency;
            public ulong MaxMemoryFrequency;
            public ulong MaxMemoryFrequencyOC;
            public ulong MemoryBandwidth;
            public ulong PCIEBandwidth;
            public uint FanRPM;
            public uint Power;
            public uint Temperature;
            public byte PowerStateOverride;
        }

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTEnumAdapters(ref D3DKMT_ENUMADAPTERS pEnumAdapters);

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTOpenAdapterFromLuid(ref D3DKMT_OPENADAPTERFROMLUID pOpenAdapter);

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER pCloseAdapter);

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO pQueryAdapterInfo);

        // A failed enumeration is retried on the same slow cadence as
        // adapter resolution, not latched for the session; the failure
        // is logged once. (A successful call that returns zero
        // adapters is not a failure here — adapter resolution logs
        // that case with its counts.)
        private const int EnumRetryMs = 30000;

        private static bool _enumFailed;
        private static long _enumFailTime = -EnumRetryMs;
        private static bool _enumFailureLogged;
        private static bool _tempFailed;
        private static readonly HashSet<ulong> _tempFailedAdapters = new();

        // The all-adapters-failed latch (LatchTempFailed) is
        // time-bound on the same slow cadence as the other retries
        // here, NOT a session latch: in the seconds after resume
        // from suspend the adapters are still re-enumerating and
        // every perf-data query hard-fails, and the permanent
        // latch turned that one transient moment into no GPU
        // temperature until the next restart (owner's main Z13,
        // 2026-12-17). When the cooldown elapses, the latch and
        // the per-adapter failures that produced it are cleared
        // and one fresh query round is allowed; if that round
        // fails on every adapter again, the latch re-arms for
        // another cooldown, so genuinely broken adapters are
        // still not re-queried on every poll. Permanent failures
        // — the perf-data layout mismatch and unexpected
        // exceptions in QueryTemperatureC — set _tempFailed
        // instead and are never cleared.
        private const int TempRetryMs = 30000;

        private static bool _tempLatched;
        private static long _tempLatchTime = -TempRetryMs;

        public static List<ulong> EnumAdapterLuids()
        {
            var luids = new List<ulong>();
            if (_enumFailed && Environment.TickCount64 - _enumFailTime < EnumRetryMs) return luids;

            try
            {
                var enumeration = new D3DKMT_ENUMADAPTERS
                {
                    NumAdapters = 16,
                    Adapters = new D3DKMT_ADAPTERINFO[16]
                };
                if (D3DKMTEnumAdapters(ref enumeration) != 0)
                {
                    NoteEnumFailure();
                    return luids;
                }
                _enumFailed = false;
                uint count = Math.Min(enumeration.NumAdapters, 16u);
                for (int i = 0; i < count; i++)
                {
                    LUID l = enumeration.Adapters[i].AdapterLuid;
                    luids.Add(((ulong)(uint)l.HighPart << 32) | l.LowPart);
                }
            }
            catch
            {
                NoteEnumFailure();
            }
            return luids;
        }

        private static void NoteEnumFailure()
        {
            _enumFailed = true;
            _enumFailTime = Environment.TickCount64;
            if (!_enumFailureLogged)
            {
                _enumFailureLogged = true;
                Logger.WriteLine("GPU fallback: D3DKMT adapter enumeration failed; will retry");
            }
        }

        // True when this adapter's temperature query hard-failed
        // (open or perf-data query failed), as opposed to answering
        // with no sensor reading.
        public static bool IsTempAdapterFailed(ulong luid)
            => _tempFailed || _tempLatched || _tempFailedAdapters.Contains(luid);

        public static void LatchTempFailed()
        {
            if (_tempFailed || _tempLatched) return;
            _tempLatched = true;
            _tempLatchTime = Environment.TickCount64;
            Logger.WriteLine("GPU fallback: D3DKMT temperature failed on every adapter; temperature fallback disabled");
        }

        // Clears the time-bound latch (and the per-adapter
        // failures that produced it) once TempRetryMs has elapsed,
        // so the caller's next query round starts fresh. Called
        // from GetTemperatureC before it consults the failure
        // state. Logs the recovery once per latch episode.
        public static void ClearTempLatchIfCooldownElapsed()
        {
            if (!_tempLatched) return;
            if (Environment.TickCount64 - _tempLatchTime < TempRetryMs) return;
            _tempLatched = false;
            _tempFailedAdapters.Clear();
            Logger.WriteLine("GPU fallback: D3DKMT temperature retry after failure cooldown");
        }

        public static int? QueryTemperatureC(ulong luid)
        {
            // A hard failure disables only the adapter that produced
            // it; the caller moves on to the next one. The global
            // all-failed latch is set by LatchTempFailed once every
            // known adapter has failed (time-bound, see
            // TempRetryMs); _tempFailed is set directly, below, for
            // the permanent failures that are not adapter-specific.
            if (_tempFailed || _tempLatched || _tempFailedAdapters.Contains(luid)) return null;

            uint hAdapter = 0;
            try
            {
                // The documented struct is 64 bytes; refuse to query
                // with a mismatched layout rather than read garbage.
                if (Marshal.SizeOf<D3DKMT_ADAPTER_PERFDATA>() != 64)
                {
                    _tempFailed = true;
                    Logger.WriteLine("GPU fallback: D3DKMT perf-data layout mismatch; temperature fallback disabled");
                    return null;
                }

                var open = new D3DKMT_OPENADAPTERFROMLUID
                {
                    AdapterLuid = new LUID { LowPart = (uint)luid, HighPart = (int)(luid >> 32) }
                };
                if (D3DKMTOpenAdapterFromLuid(ref open) != 0 || open.hAdapter == 0)
                {
                    _tempFailedAdapters.Add(luid);
                    Logger.WriteLine($"GPU fallback: D3DKMT adapter open failed (LUID 0x{luid:X16}); adapter skipped");
                    return null;
                }
                hAdapter = open.hAdapter;

                var perf = new D3DKMT_ADAPTER_PERFDATA { PhysicalAdapterIndex = 0 };
                nint buffer = Marshal.AllocHGlobal(64);
                try
                {
                    Marshal.StructureToPtr(perf, buffer, false);
                    var query = new D3DKMT_QUERYADAPTERINFO
                    {
                        hAdapter = hAdapter,
                        Type = KmtqAdapterPerfData,
                        pPrivateDriverData = buffer,
                        PrivateDriverDataSize = 64
                    };
                    if (D3DKMTQueryAdapterInfo(ref query) != 0)
                    {
                        _tempFailedAdapters.Add(luid);
                        Logger.WriteLine($"GPU fallback: D3DKMT perf-data query failed (LUID 0x{luid:X16}); adapter skipped");
                        return null;
                    }
                    perf = Marshal.PtrToStructure<D3DKMT_ADAPTER_PERFDATA>(buffer);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }

                // 0 = the driver reports no sensor; anything beyond
                // 150.0 C is not a plausible die temperature.
                if (perf.Temperature == 0 || perf.Temperature > 1500) return null;
                return (int)Math.Round(perf.Temperature / 10.0);
            }
            catch (Exception ex)
            {
                _tempFailed = true;
                Logger.WriteLine($"GPU fallback: D3DKMT temperature unavailable ({ex.Message}); temperature fallback disabled");
                return null;
            }
            finally
            {
                if (hAdapter != 0)
                {
                    var close = new D3DKMT_CLOSEADAPTER { hAdapter = hAdapter };
                    try { D3DKMTCloseAdapter(ref close); } catch { }
                }
            }
        }
    }
}
