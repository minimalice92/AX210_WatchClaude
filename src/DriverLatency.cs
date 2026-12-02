// AX210_WatchClaude: the "Driver latency" test. A short kernel trace times every deferred procedure call (DPC) and
// interrupt, and each one is matched to the driver file its code is in. Pings to the router run at the same time, so a
// slow ping can be checked against what the drivers were doing at that moment. Nothing on the PC is changed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AX210WatchClaude
{
    /// Starts, stops and reads the trace through Windows' own tracing functions, so nothing depends on the language of a
    /// tool's output. It uses its own system-logger session (Windows 8 and later), so it never touches the shared
    /// "NT Kernel Logger" that other tools may be using. 64-bit only: the structures are read by their x64 offsets.
    static class KernelTrace
    {
        public const string Session = "AX210_WatchClaude driver latency";
        static readonly Guid SessionGuid = new Guid("6f0f3c1e-5b0a-4c55-9d1b-0c8d3f7a2e61");
        static readonly byte[] PerfInfo = new Guid("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc").ToByteArray();   // DPC and interrupt events
        static readonly long PerfA = BitConverter.ToInt64(PerfInfo, 0), PerfB = BitConverter.ToInt64(PerfInfo, 8);
        const int PropsSize = 120, NameBytes = 2048;
        public const double LongUs = 100;       // calls at least this long are kept one by one
        const int LongCap = 200000;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint StartTraceW(out ulong handle, string name, IntPtr props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint ControlTraceW(ulong handle, string name, IntPtr props, uint code);
        [DllImport("advapi32.dll", SetLastError = true)] static extern ulong OpenTraceW(IntPtr logfile);
        [DllImport("advapi32.dll")] static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong handle);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void RecordCallback(IntPtr record);

        public sealed class Routine { public long Count; public double TotalUs, MaxUs; public int OverHalfMs; }
        public struct LongCall { public long Start, End; public ulong Address; }
        public sealed class Result
        {
            public readonly Dictionary<ulong, Routine> Routines = new Dictionary<ulong, Routine>();
            public readonly List<LongCall> Long = new List<LongCall>();
            public long Calls, First = long.MaxValue, Last; public double Freq, Planned; public int ClockType, Lost; public bool LongFull, StopFailed;   // Planned: seconds the trace was meant to run (0: unknown); StopFailed: it wasn't running any more when it should have been stopped
            public double Seconds { get { return Calls > 0 && Last > First ? (Last - First) / Freq : 0; } }
            /// The trace's times can be compared with Stopwatch's (both are the performance counter).
            public bool SameClock { get { return ClockType == 1 && Stopwatch.IsHighResolution; } }
        }

        static void Zero(IntPtr p, int n) { for (int i = 0; i < n; i++) Marshal.WriteByte(p, i, 0); }
        /// EVENT_TRACE_PROPERTIES, with room for both names after it.
        static IntPtr Props(string file)
        {
            int total = PropsSize + 2 * NameBytes; var p = Marshal.AllocHGlobal(total); Zero(p, total);
            Marshal.WriteInt32(p, 0, total); Marshal.Copy(SessionGuid.ToByteArray(), 0, p + 24, 16);
            Marshal.WriteInt32(p, 40, 1);               // clock: the performance counter
            Marshal.WriteInt32(p, 44, 0x00020000);      // WNODE_FLAG_TRACED_GUID
            Marshal.WriteInt32(p, 48, 256); Marshal.WriteInt32(p, 52, 32); Marshal.WriteInt32(p, 56, 128);   // KB per buffer, fewest and most buffers
            Marshal.WriteInt32(p, 60, 512);             // MB: the trace stops growing there
            Marshal.WriteInt32(p, 64, 0x02000001);      // system logger, sequential file
            Marshal.WriteInt32(p, 72, 0x60);            // DPCs (0x20) and interrupts (0x40)
            Marshal.WriteInt32(p, 112, PropsSize + NameBytes); Marshal.WriteInt32(p, 116, PropsSize);
            if (file != null) { var c = (file + "\0").ToCharArray(); if (c.Length * 2 <= NameBytes) Marshal.Copy(c, 0, p + PropsSize + NameBytes, c.Length); }
            return p;
        }

        /// 0 when it started; otherwise the Windows error. A session left over from a crash is stopped first.
        public static uint Start(string file)
        {
#if TESTS
            return Seam.Wifi("trace start") + 5;
#endif
            for (int attempt = 0; ; attempt++)
            {
                var p = Props(file); ulong h; uint rc;
                try { rc = StartTraceW(out h, Session, p); } finally { Marshal.FreeHGlobal(p); }
                int lost; if (rc == 183 && attempt == 0) { Stop(out lost); continue; }   // ERROR_ALREADY_EXISTS
                return rc;
            }
        }
        /// Safe to call when it isn't running. `lost` counts events that didn't fit in the buffers.
        public static uint Stop(out int lost)
        {
#if TESTS
            lost = 0; return 4201;
#endif
            var p = Props(null);
            try { uint rc = ControlTraceW(0, Session, p, 1); lost = rc == 0 ? Marshal.ReadInt32(p, 88) : 0; return rc; }
            finally { Marshal.FreeHGlobal(p); }
        }

        /// Reads a finished trace. Null with the reason when it can't.
        public static Result Read(string file, out string error)
        {
            error = null;
            if (IntPtr.Size != 8) { error = "it needs 64-bit Windows"; return null; }
            if (!File.Exists(file)) { error = "the trace file is missing"; return null; }
            const int size = 448;   // EVENT_TRACE_LOGFILEW; its TRACE_LOGFILE_HEADER starts at 120
            var r = new Result(); IntPtr log = Marshal.AllocHGlobal(size), name = Marshal.StringToHGlobalUni(file); ulong h = ulong.MaxValue;
            RecordCallback cb = rec => Add(r, rec);
            try
            {
                Zero(log, size);
                Marshal.WriteIntPtr(log, 0, name);
                Marshal.WriteInt32(log, 28, 0x10001000);   // event records, with the raw clock instead of file times
                Marshal.WriteIntPtr(log, 424, Marshal.GetFunctionPointerForDelegate(cb));
                h = OpenTraceW(log);
                if (h == ulong.MaxValue) { error = "Windows error " + Marshal.GetLastWin32Error(); return null; }
                r.Lost = Marshal.ReadInt32(log, 120 + 48) + Marshal.ReadInt32(log, 120 + 276);
                r.ClockType = Marshal.ReadInt32(log, 120 + 272);
                long perf = Marshal.ReadInt64(log, 120 + 256); int mhz = Marshal.ReadInt32(log, 120 + 52);
                r.Freq = r.ClockType == 2 ? 1e7 : r.ClockType == 3 ? mhz * 1e6 : perf;
                if (r.Freq <= 0) { error = "its clock can't be read (type " + r.ClockType + ")"; return null; }
                uint rc = ProcessTrace(new[] { h }, 1, IntPtr.Zero, IntPtr.Zero);
                if (rc != 0) { error = "Windows error " + rc; return null; }
                if (r.Calls == 0) { error = "it has no DPC or interrupt events"; return null; }
                return r;
            }
            finally
            {
                if (h != ulong.MaxValue) CloseTrace(h);
                GC.KeepAlive(cb); Marshal.FreeHGlobal(name); Marshal.FreeHGlobal(log);
            }
        }

        /// One EVENT_RECORD. Exceptions must not reach Windows' code, which calls this.
        static void Add(Result r, IntPtr rec)
        {
            try
            {
                if (Marshal.ReadInt64(rec, 24) != PerfA || Marshal.ReadInt64(rec, 32) != PerfB) return;
                byte op = Marshal.ReadByte(rec, 45);
                if (op != 50 && op != 66 && op != 67 && op != 68 && op != 69) return;   // message-signaled interrupt, threaded DPC, interrupt, DPC, timer DPC
                if ((ushort)Marshal.ReadInt16(rec, 86) < 16) return;
                IntPtr d = Marshal.ReadIntPtr(rec, 96); if (d == IntPtr.Zero) return;
                long end = Marshal.ReadInt64(rec, 16), start = Marshal.ReadInt64(d, 0); ulong at = unchecked((ulong)Marshal.ReadInt64(d, 8));
                double us = (end - start) * 1e6 / r.Freq;
                if (us < 0 || us > 1e7) return;   // a clock glitch
                r.Calls++; if (start < r.First) r.First = start; if (end > r.Last) r.Last = end;
                Routine s; if (!r.Routines.TryGetValue(at, out s)) r.Routines[at] = s = new Routine();
                s.Count++; s.TotalUs += us; if (us > s.MaxUs) s.MaxUs = us; if (us >= 500) s.OverHalfMs++;
                if (us >= LongUs) { if (r.Long.Count < LongCap) r.Long.Add(new LongCall { Start = start, End = end, Address = at }); else r.LongFull = true; }
            }
            catch { }
        }
    }

    /// Which driver file an address belongs to.
    sealed class DriverMap
    {
        readonly ulong[] bases; readonly string[] names;
        public DriverMap(IEnumerable<KeyValuePair<ulong, string>> drivers)
        {
            var l = drivers.Where(d => d.Key != 0 && !string.IsNullOrEmpty(d.Value)).OrderBy(d => d.Key).ToList();
            bases = l.Select(d => d.Key).ToArray(); names = l.Select(d => d.Value).ToArray();
        }
        public int Count { get { return bases.Length; } }
        public string Name(ulong address)
        {
            int i = Array.BinarySearch(bases, address); if (i < 0) i = ~i - 1;
            return i >= 0 && address - bases[i] < 0x8000000 ? names[i] : null;   // 128 MB: further than that isn't in this file
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern bool K32EnumDeviceDrivers([Out] IntPtr[] bases, int bytes, out int needed);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int K32GetDeviceDriverBaseNameW(IntPtr b, StringBuilder name, int chars);
        /// The drivers loaded now. Current Windows versions hide their addresses from programs without the debug privilege,
        /// which an administrator has but must turn on; it's turned off again right after.
        public static DriverMap Load()
        {
            var l = new List<KeyValuePair<ulong, string>>(); bool debug = false;
            try
            {
                try { Process.EnterDebugMode(); debug = true; } catch { }
                int need; if (!K32EnumDeviceDrivers(new IntPtr[1], IntPtr.Size, out need)) return new DriverMap(l);
                var a = new IntPtr[need / IntPtr.Size + 16]; if (!K32EnumDeviceDrivers(a, a.Length * IntPtr.Size, out need)) return new DriverMap(l);
                for (int i = 0; i < Math.Min(a.Length, need / IntPtr.Size); i++)
                {
                    if (a[i] == IntPtr.Zero) continue;
                    var sb = new StringBuilder(260); if (K32GetDeviceDriverBaseNameW(a[i], sb, sb.Capacity) > 0) l.Add(new KeyValuePair<ulong, string>(unchecked((ulong)a[i].ToInt64()), sb.ToString()));
                }
            }
            catch { }
            finally { if (debug) try { Process.LeaveDebugMode(); } catch { } }
            return new DriverMap(l);
        }

        static readonly string[][] Known =
        {
            new[] { @"^netwtw|^netwbw|^netwlv|^netwns|^netwew", "Intel Wi-Fi" }, new[] { @"^nvlddmkm", "NVIDIA graphics" }, new[] { @"^amdkmdag|^atikmdag", "AMD graphics" },
            new[] { @"^igdkmd", "Intel graphics" }, new[] { @"^nvhda|^rtkvhd|^hdaudio|^hdaudbus|^portcls|^usbaudio|^intelaud", "audio" }, new[] { @"^stornvme|^storahci|^iastor|^storport", "storage" },
            new[] { @"^usbxhci|^usbhub|^ucx01000", "USB" }, new[] { @"^bth|^ibt", "Bluetooth" }, new[] { @"^rt[0-9]|^e1[a-z0-9]|^e2f|^e2fn", "Ethernet" },
            new[] { @"^acpi\.", "power and firmware (ACPI)" }, new[] { @"^ndis\.", "Windows networking" }, new[] { @"^tcpip\.", "Windows TCP/IP" }, new[] { @"^dxgkrnl|^dxgmms", "Windows graphics" },
            new[] { @"^wdf01000", "Windows driver framework" }, new[] { @"^ntoskrnl", "the Windows kernel" },
        };
        /// What a driver file is, in words, or "".
        public static string What(string file) { var k = Known.FirstOrDefault(x => Regex.IsMatch(file ?? "", x[0], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)); return k == null ? "" : k[1]; }
        /// Windows' shared parts, which also run other drivers' code: the one behind a long call may be another driver.
        public static bool Shared(string file) { return Regex.IsMatch(file ?? "", @"^(ndis|dxgkrnl|dxgmms\d?|wdf01000|ntoskrnl|storport|portcls|hdaudbus|usbxhci|ucx01000|tcpip)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
    }

    /// A ping sent during the trace, in performance-counter ticks. Ms is Windows' own round-trip time (-1 when it was lost).
    /// Wait is how much longer the call took than that: time this program spent waiting for the processor, not the network.
    struct PingSpan { public long Sent, Back; public double Ms, Wait; }

    static class DriverLatency
    {
        static string Ms(double us) { return (us / 1000).ToString(us < 10000 ? "0.00" : "0.0", System.Globalization.CultureInfo.InvariantCulture) + " ms"; }
        static string Label(string file) { var w = DriverMap.What(file); return w == "" ? file : file + " (" + w + ")"; }

        sealed class Row { public string File; public long Count; public double TotalUs, MaxUs; public int OverHalfMs; }

        /// The result text: what it means first, then the drivers, then the slow pings.
        public static string Report(KernelTrace.Result r, DriverMap map, List<PingSpan> pings, int lost)
        {
            var rows = r.Routines.GroupBy(x => map.Name(x.Key) ?? "unknown").Select(g => new Row
            {
                File = g.Key, Count = g.Sum(x => x.Value.Count), TotalUs = g.Sum(x => x.Value.TotalUs), MaxUs = g.Max(x => x.Value.MaxUs), OverHalfMs = g.Sum(x => x.Value.OverHalfMs)
            }).OrderByDescending(x => x.MaxUs).ToList();
            var sb = new StringBuilder(); var top = rows[0]; double secs = Math.Max(0.001, r.Seconds);
            string who = map.Count == 0 ? "a driver" : Label(top.File);
            int missing = Math.Max(lost, r.Lost);
            bool early = r.StopFailed || (r.Planned > 0 && r.Seconds < r.Planned - 2);   // at its size limit or with a full disk, a trace can end without reporting lost events
            if (top.MaxUs < 1000)
                sb.AppendLine((early ? "The trace ended early, so this can't rule a driver out. The longest call it recorded took " : missing > 0 ? "No long driver call was recorded, but Windows dropped some events, so one may be missing. The longest recorded call took " : "No driver held a processor for long: the longest call took ") + Ms(top.MaxUs) + (map.Count == 0 ? "" : " in " + who) + ". Calls under 1 ms are rarely noticeable.");
            else
                sb.AppendLine(who + " held a processor for " + Ms(top.MaxUs) + (top.MaxUs >= 4000 ? ", long enough to hold up games, sound and network traffic." : ", which can cause small hitches or sound crackles.") +
                    (map.Count == 0 || top.File == "unknown" ? "" : DriverMap.Shared(top.File) ? " It's part of Windows that also runs other drivers' code, so another driver may be behind it." : " Try updating that driver, or going back to an older version if this started after an update."));
            sb.AppendLine();
            sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "Driver latency test, {0:0} s, {1:N0} driver calls (DPCs and interrupts).", secs, r.Calls));
            if (map.Count == 0) sb.AppendLine("Windows didn't give the app the driver list, so the drivers can't be named.");
            else
            {
                sb.AppendLine("Longest call · calls of 0.5 ms or more · all calls · time in all (share of one processor):");
                foreach (var x in rows.Take(10))
                    sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  {0}: {1} · {2:N0} · {3:N0} · {4:0} ms ({5:0.0}%)", Label(x.File), Ms(x.MaxUs), x.OverHalfMs, x.Count, x.TotalUs / 1000, x.TotalUs / 1e4 / secs));
            }
            PingText(sb, r, map, pings, early || missing > 0 || r.LongFull);
            if (early) sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "The trace covers {0:0} s", r.Seconds) + (r.Planned > 0 ? string.Format(System.Globalization.CultureInfo.InvariantCulture, " of the planned {0:0} s", r.Planned) : "") + ". It may have reached its size limit, or the disk may be full.");
            if (missing > 0) sb.AppendLine("Windows dropped " + missing.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " events, so a long call may be missing.");
            sb.AppendLine("It only covers these seconds, so run it while the lag is happening. It can't see ordinary programs or inside the Wi-Fi card's own firmware.");
            return sb.ToString().TrimEnd();
        }

        /// unsure: some calls may be missing from the trace, so finding none proves nothing.
        static void PingText(StringBuilder sb, KernelTrace.Result r, DriverMap map, List<PingSpan> pings, bool unsure)
        {
            var ok = (pings ?? new List<PingSpan>()).Where(p => p.Ms >= 0).Select(p => p.Ms).OrderBy(v => v).ToList();
            if (pings == null || pings.Count == 0) { sb.AppendLine("The router wasn't pinged (no Wi-Fi gateway)."); return; }
            int gone = pings.Count - ok.Count; double med = ok.Count > 0 ? ok[ok.Count / 2] : 0;
            sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "Router pings meanwhile: {0} sent, {1} lost, {2}", pings.Count, gone, ok.Count > 0 ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "median {0:0} ms, slowest {1:0} ms.", med, ok[ok.Count - 1]) : "none came back."));
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string notDriver = unsure ? ", but the trace is incomplete, so that doesn't rule a driver out." : ", so a slow DPC or interrupt didn't cause it.";
            Func<PingSpan, bool> covered = p => p.Sent >= r.First && p.Back <= r.Last;   // the trace ran the whole time the ping was out
            var held = pings.Where(p => p.Ms >= 0 && p.Wait >= 15).OrderByDescending(p => p.Wait).ToList();
            if (held.Count > 0)
            {
                string line = "  " + held.Count + (held.Count == 1 ? " ping was" : " pings were") + string.Format(inv, " also held up on this PC for 15 ms or more (longest {0:0} ms). That isn't network delay, so it isn't counted as ping time.", held[0].Wait);
                if (r.SameClock)
                {
                    // a driver call can hold the test's thread up as well as another program can
                    KernelTrace.LongCall worst = default(KernelTrace.LongCall); double worstUs = 0;
                    foreach (var p in held.Where(covered)) { KernelTrace.LongCall c; double us = Longest(r, p, out c); if (us > worstUs) { worstUs = us; worst = c; } }
                    string f = worstUs > 0 ? map.Name(worst.Address) : null;
                    if (worstUs >= 1000) line += " A driver call that took " + Ms(worstUs) + (f == null ? "" : " in " + Label(f)) + " ran during one of them, so it may be why.";
                    else if (!held.All(covered)) line += " The trace doesn't cover all of them, so a driver can't be ruled out.";
                    else line += " No driver call of 1 ms or more " + (unsure ? "was recorded" : "ran") + " during them" + notDriver;
                }
                sb.AppendLine(line);
            }
            if (!r.SameClock) { sb.AppendLine("Their times can't be lined up with the trace on this PC."); return; }
            double limit = Math.Max(15, 3 * med);
            var slowAll = pings.Where(p => p.Ms < 0 || p.Ms >= limit).ToList(); int outside = slowAll.Count(p => !covered(p));
            var slow = slowAll.Where(covered).OrderByDescending(p => p.Ms < 0 ? double.MaxValue : p.Ms).Take(3).ToList();
            foreach (var p in slow)
            {
                string what = p.Ms < 0 ? "A lost ping" : string.Format(inv, "A {0:0} ms ping", p.Ms);
                if (p.Ms >= 0 && p.Wait >= 5)   // before it was sent or after the reply? unknown, so a call meanwhile proves nothing
                {
                    sb.AppendLine("  " + what + string.Format(inv, ": it was also held up on this PC for {0:0} ms, so it can't be matched to a driver call.", p.Wait));
                    continue;
                }
                // the longest call that ran at any point while the ping was out
                KernelTrace.LongCall call; double us = Longest(r, p, out call);
                string file = us > 0 ? map.Name(call.Address) : null;
                sb.AppendLine("  " + what + ": " + (us <= 0 ? "no driver call of 0.1 ms or more " + (unsure ? "was recorded" : "ran") + " during it" + notDriver
                    : "the longest " + (unsure ? "recorded " : "") + "driver call during it took " + Ms(us) + (file == null ? "" : " in " + Label(file)) + (us < 1000 ? notDriver : p.Ms > 0 && us >= p.Ms * 300 ? ", a large part of the delay." : ", so it may have added to the delay.")));
            }
            if (outside > 0) sb.AppendLine("  " + outside + (outside == 1 ? " slow or lost ping wasn't" : " slow or lost pings weren't") + " fully covered by the trace, so " + (outside == 1 ? "it" : "they") + " can't be matched to a driver call.");
            if (slowAll.Count == 0) sb.AppendLine(string.Format(inv, held.Count > 0 ? "  None were slow on the network ({0:0} ms or more)." : "  None were slow ({0:0} ms or more), so there was no lag to explain.", limit));
        }

        /// The longest recorded driver call that overlapped the ping, in microseconds (0: none).
        static double Longest(KernelTrace.Result r, PingSpan p, out KernelTrace.LongCall call)
        {
            call = default(KernelTrace.LongCall); long best = 0;
            foreach (var c in r.Long) if (c.Start <= p.Back && c.End >= p.Sent && c.End - c.Start > best) { best = c.End - c.Start; call = c; }
            return best * 1e6 / r.Freq;
        }

        /// Pings the host about 20 times a second, with each ping's performance-counter times.
        public static List<PingSpan> PingFor(string host, int seconds)
        {
            // on its own thread at top priority: the app runs below normal priority, and a busy game would hold it up
            var l = new List<PingSpan>();
            var t = new Thread(() => { try { PingLoop(host, seconds, l); } catch { } }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "driver latency pings" };
            t.Start(); t.Join();
            return l;
        }
        static void PingLoop(string host, int seconds, List<PingSpan> l)
        {
            var sw = Stopwatch.StartNew();
            using (var p = new Ping())
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    long t0 = sw.ElapsedMilliseconds;
                    if (string.IsNullOrEmpty(host)) { Thread.Sleep(200); continue; }
                    var s = new PingSpan { Sent = Stopwatch.GetTimestamp(), Ms = -1 };
                    long rtt = -1;
                    try { var reply = p.Send(host, 1000); if (reply.Status == IPStatus.Success) rtt = reply.RoundtripTime; } catch { }
                    s.Back = Stopwatch.GetTimestamp();
                    if (rtt >= 0) { s.Ms = rtt; s.Wait = Math.Max(0, (s.Back - s.Sent) * 1000.0 / Stopwatch.Frequency - rtt); }
                    l.Add(s);
                    int wait = 50 - (int)(sw.ElapsedMilliseconds - t0); if (wait > 0) Thread.Sleep(wait);
                }
        }

        public static string StartError(uint rc)
        {
            return rc == 5 ? "Windows refused to start the trace: it needs administrator rights." :
                rc == 1450 ? "Windows couldn't start the trace: too many system traces are running. Close other tracing tools and try again." :
                "Windows couldn't start the trace (error " + rc + ").";
        }
    }

    partial class Watchdog
    {
        static string LatencyTrace { get { return Path.Combine(Paths.Data, "driver-latency.etl"); } }
        /// Read-only: times every driver call for 30 s while pinging the router, and deletes the trace afterwards.
        public string DriverLatencyTest()
        {
            const int secs = 30;
            if (!CanAct) return "The driver latency test needs administrator rights.";
            if (IntPtr.Size != 8) return "The driver latency test needs 64-bit Windows.";
            var file = LatencyTrace; int lost = 0;
            try
            {
                SetProgress("timing every driver", secs + 5);
                uint rc = KernelTrace.Start(file);
                if (rc != 0) return DriverLatency.StartError(rc);
                List<PingSpan> pings; uint stopped = 0;
                try { pings = DriverLatency.PingFor(Adapter.Gateway(), secs); } finally { stopped = KernelTrace.Stop(out lost); }
                SetProgress("reading the results", 5);
                string err; var r = KernelTrace.Read(file, out err);
                if (r != null) { r.Planned = secs; r.StopFailed = stopped != 0; }
                return r == null ? "The trace couldn't be read: " + err + "." : DriverLatency.Report(r, DriverMap.Load(), pings, lost);
            }
            finally { try { File.Delete(file); } catch { } }
        }
        /// At start-up, when the app exits and when it's updated or uninstalled: stops a test's trace that's still running.
        internal static void DriverLatencyCleanup()
        {
            try { int lost; if (KernelTrace.Stop(out lost) == 0) Log.Write("INFO", "Stopped a driver latency trace that was still running"); } catch { }
            try { if (File.Exists(LatencyTrace)) File.Delete(LatencyTrace); } catch { }
        }
    }
}
