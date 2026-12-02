// AX210_WatchClaude: the time the processors spend in interrupts and deferred procedure calls (DPCs), where drivers do
// their urgent work. A driver that holds a core too long delays everything queued behind it, network packets included,
// so lag can come from a driver (Wi-Fi, graphics, audio, storage) even on a clean Wi-Fi link.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace AX210WatchClaude
{
    /// Windows' per-processor time counters (SystemProcessorPerformanceInformation): the same numbers Task Manager and the
    /// "% DPC Time" performance counter use, without their localized counter names.
    static class CpuTimes
    {
        [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returned);
        const int Entry = 48;   // idle, kernel, user, DPC, interrupt (100 ns each), interrupt count, padding
        /// For each processor: DPC time, interrupt time, and all time (kernel, which includes idle, plus user), or null.
        public static long[][] Read()
        {
            int n = Math.Max(1, Environment.ProcessorCount), size = Entry * n; IntPtr b = Marshal.AllocHGlobal(size);
            try
            {
                int got; if (NtQuerySystemInformation(8, b, size, out got) != 0 || got < Entry) return null;
                var r = new long[Math.Min(n, got / Entry)][];
                for (int i = 0; i < r.Length; i++)
                {
                    IntPtr p = b + i * Entry;
                    r[i] = new[] { Marshal.ReadInt64(p, 24), Marshal.ReadInt64(p, 32), Marshal.ReadInt64(p, 8) + Marshal.ReadInt64(p, 16) };
                }
                return r;
            }
            catch { return null; }
            finally { Marshal.FreeHGlobal(b); }
        }
    }

    partial class Watchdog
    {
        long[][] lastCpu;
        /// Per tick: time, average DPC + interrupt share across processors, the busiest processor's share, a stall in that tick.
        readonly List<Tuple<DateTime, double, double, bool>> dpcHist = new List<Tuple<DateTime, double, double, bool>>();
        public double DpcAvg = -1, DpcPeak = -1;   // the latest tick (%)
        bool dpcOutage;
        void DpcLeaveOut(DateTime from)
        {
            var keep = dpcPending.Where(x => x.Item2 <= from).ToList(); dpcPending.Clear(); foreach (var x in keep) dpcPending.Enqueue(x);
            dpcOutage = true;
        }
        double lastCpuAt; DateTime lastCpuWall;
        readonly Queue<Tuple<DateTime, DateTime, double, double>> dpcPending = new Queue<Tuple<DateTime, DateTime, double, double>>();   // samples (from, to, average, busiest) whose pings haven't all finished
        /// Windows' counters move in steps of about 15 ms, so over a short gap one step can look like a busy driver. Wi-Fi
        /// notifications cause extra ticks right around drops, so a sample needs at least 3 s. A stall counts once, for the
        /// sample its ping was sent in: each sample waits until all of its pings have finished (pingsDone).
        void DpcTick(DateTime now, Func<DateTime, DateTime, int> stallsBetween, DateTime pingsDone)
        {
            if (downSince != null || switchSeen) dpcOutage = true;   // a sample that touches an outage or the app's own switch is left out, even one that ends after it
            double t = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;   // monotonic: a clock change can't upset it
            if (lastCpu != null && t - lastCpuAt < 3) return;
            var cur = CpuTimes.Read(); if (cur == null) return;
            var prev = lastCpu; var from = lastCpuWall; lastCpu = cur; lastCpuAt = t; lastCpuWall = now;
            while (dpcPending.Count > 0 && (dpcPending.Peek().Item2 <= pingsDone || dpcPending.Count > 40))   // 40: the pinger is stuck, so don't pile up
            {
                var done = dpcPending.Dequeue();
                bool stalled = stallsBetween(done.Item1, done.Item2) > 0;
                lock (dpcHist) { dpcHist.Add(Tuple.Create(done.Item2, done.Item3, done.Item4, stalled)); dpcHist.RemoveAll(x => (now - x.Item1).TotalHours > 24); }
            }
            if (prev == null || prev.Length != cur.Length) return;
            double sum = 0, peak = 0; int k = 0;
            for (int i = 0; i < cur.Length; i++)
            {
                long all = cur[i][2] - prev[i][2]; if (all <= 0) continue;
                double pct = 100.0 * ((cur[i][0] - prev[i][0]) + (cur[i][1] - prev[i][1])) / all;
                if (pct < 0 || pct > 100) continue;
                sum += pct; k++; if (pct > peak) peak = pct;
            }
            if (k == 0) return;
            DpcAvg = sum / k; DpcPeak = peak;
            if (!dpcOutage) dpcPending.Enqueue(Tuple.Create(from, now, DpcAvg, DpcPeak));
            dpcOutage = downSince != null || switchSeen;
        }
        /// The busiest processor's driver time over the last 24 h: the typical tick, and the average in ticks with a stall.
        /// False until a few minutes have been sampled.
        public bool DpcSummary(out double typical, out double duringStalls, out int stallTicks)
        {
            List<Tuple<DateTime, double, double, bool>> l; lock (dpcHist) l = dpcHist.ToList();
            typical = duringStalls = -1; stallTicks = 0;
            if (l.Count < 24) return false;
            var peaks = l.Select(x => x.Item3).OrderBy(x => x).ToList(); typical = peaks[peaks.Count / 2];
            var st = l.Where(x => x.Item4).ToList(); stallTicks = st.Count;
            if (st.Count > 0) duringStalls = st.Average(x => x.Item3);
            return true;
        }
        /// Stalls that came with a busy driver: at least 3 of them, at 15% or more of a processor and 3 times the usual.
        public bool DpcSuspect { get { double t, s; int n; return DpcSummary(out t, out s, out n) && n >= 3 && s >= 15 && s >= Math.Max(1, t) * 3; } }
    }
}
