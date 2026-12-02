// AX210_WatchClaude: unit tests (run them with tests\run.ps1).
//
// They're compiled together with the app's sources into a separate console program, with TESTS defined. Under TESTS, what
// the app would run or change on the PC goes to the stand-ins in Seam below, which only record it: programs, PowerShell,
// Wi-Fi calls, the Wi-Fi service, the kernel trace. It still reads some of the PC's real data (such as the registry, network
// adapters and CPU counters). Its data folder is a temporary one, so the real settings, log and history are never read
// or written. Installing a driver or stopping the running app throws. The tests refuse to run as administrator.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;

namespace AX210WatchClaude
{
    /// The stand-ins the app's sources use when TESTS is defined.
    static class Seam
    {
        public static readonly string Data = Path.Combine(Path.GetTempPath(), "AX210_WatchClaude.Tests", Process.GetCurrentProcess().Id.ToString());
        const string TestCard = @"PCI\VEN_8086&DEV_2725&TEST\1";
        static readonly object L = new object(); static readonly List<string> calls = new List<string>();
        public static string Card, Cable, Plan; public static int PnpCode; public static bool Battery, ServiceRunning;
        public static Func<string, int> ExeResult; public static Action OnHarden;
        /// The Wi-Fi Direct adapters, which of them Windows doesn't list right now (one comes back a minute or two late, or
        /// never), and whether the restore gets no answer at all. A game turns off only the listed ones.
        public static string WfdAdapters; public static HashSet<string> WfdStillOff; public static bool WfdNoAnswer;
        /// Listed adapters that won't turn on when asked, and how many other Wi-Fi Direct adapters Windows lists (not the app's).
        public static HashSet<string> WfdStuck; public static int WfdOther;
        /// A power plan's battery value for Wi-Fi power saving: what was last written to it here, else PlanValue. PlansGone:
        /// plans that no longer exist.
        public static string PlanValue; public static Dictionary<string, string> PlanWritten; public static HashSet<string> PlansGone;
        public static string PlanNow(string plan) { lock (L) { string v; return plan != null && PlanWritten.TryGetValue(plan, out v) ? v : PlanValue; } }

        public static void Reset() { lock (L) calls.Clear(); Card = TestCard; Cable = null; Plan = null; PnpCode = 0; Battery = false; ServiceRunning = true; ExeResult = null; OnHarden = null; Adapter.cutOffTicks = 0;
                                     WfdAdapters = "Test Wi-Fi Direct Adapter"; WfdStillOff = new HashSet<string>(); WfdNoAnswer = false; WfdStuck = new HashSet<string>(); WfdOther = 0;
                                     PlanValue = null; lock (L) PlanWritten = new Dictionary<string, string>(); PlansGone = new HashSet<string>(); }
        static string WfdListed() { lock (WfdStillOff) return string.Join("|", WfdAdapters.Split('|').Where(a => !WfdStillOff.Contains(a))); }
        static void Record(string s) { lock (L) calls.Add(s); }
        public static int Count(string part) { lock (L) return calls.Count(c => c.Contains(part)); }
        public static List<string> All(string part) { lock (L) return calls.Where(c => c.Contains(part)).ToList(); }
        public static int Total { get { lock (L) return calls.Count; } }
        public static string Last(string part) { lock (L) return calls.LastOrDefault(c => c.Contains(part)) ?? ""; }

        public static int Exe(string file, string args, out string output)
        {
            output = ""; Record("exe " + Path.GetFileName(file) + " " + args); var f = ExeResult; int rc = f == null ? 0 : f(args);
            var a = args.Split(' ');
            if (rc == 0 && a.Length == 5 && a[0] == "/setdcvalueindex") lock (L) PlanWritten[a[1] == "SCHEME_CURRENT" ? Plan ?? "" : a[1]] = a[4];
            return rc;
        }
        public static bool Ps(string script, out string stdout, out string stderr)
        {
            Record("ps " + script); stderr = ""; stdout = "";
            if (script.Contains("Disable-NetAdapter")) lock (WfdStillOff) stdout = "WFD:" + string.Join("|", WfdListed().Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).Where(a => !WfdStuck.Contains(a)));   // only ones that are on
            else if (script.Contains("'WFDUP:'") && !WfdNoAnswer)
            {
                var l = WfdListed().Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries); string up; lock (WfdStillOff) up = string.Join("|", l.Where(a => !WfdStuck.Contains(a)));
                stdout = "WFDUP:" + up + "\nWFDSEEN:" + string.Join("|", l) + "\nWFDANY:" + (l.Length + WfdOther);
            }
            foreach (Match dc in Regex.Matches(script, @"/setdcvalueindex (\S+) \S+ \S+ (\d+)")) lock (L) PlanWritten[dc.Groups[1].Value == "SCHEME_CURRENT" ? Plan ?? "" : dc.Groups[1].Value] = dc.Groups[2].Value;
            Thread.Sleep(1); return true;
        }
        public static uint Wifi(string what) { Record("wifi " + what); return 0; }
        public static void Block(string what) { throw new InvalidOperationException("not allowed in the tests: " + what); }
    }

    static class TestProgram
    {
        static int Main()
        {
            if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) { Console.WriteLine("FAIL don't run the tests as administrator"); return 2; }
            if (!Paths.Data.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("FAIL the data folder isn't the temporary one"); return 2; }
            Paths.Ensure();
            try { return Watchdog.UnitTests.RunAll(); }
            finally { try { Directory.Delete(Paths.Data, true); } catch { } }
        }
    }

    partial class Watchdog
    {
        /// Inside Watchdog, so the tests can use its private members directly.
        internal static class UnitTests
        {
            static int passed, failed;
            static void Group(string name) { Console.WriteLine("--- " + name); Seam.Reset(); }
            static void Check(string name, bool ok, object got = null)
            {
                if (ok) passed++; else failed++;
                Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok || got == null ? "" : "   got: " + got));
            }
            static void Is(string name, object got, object want) { Check(name, Equals(got, want), got + ", want: " + want); }
            static bool Wait(Func<bool> f, int ms = 4000) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { if (f()) return true; Thread.Sleep(5); } return f(); }
            /// Until nothing new has been recorded for a while: the queued work has finished.
            static void Quiet(int ms = 300) { int n = -1; while (n != Seam.Total) { n = Seam.Total; Thread.Sleep(ms); } }

            const string Me = "02:00:00:00:00:01", Extender = "02:00:00:00:00:99";
            static Watchdog New()
            {
                var w = new Watchdog { Cfg = new Config(), St = new State(), Wlan = new WlanClient(), IsAdmin = true };
                w.Cfg.HomeSsid = "home"; w.Cfg.AutoActions = true; w.Cfg.BandOrder = new List<string> { "5", "6", "2.4" };
                w.Cfg.SuspendWifiDirectWhileGaming = true; w.Cfg.BatteryAware = true;
                w.Cfg.AvoidBssids.Clear(); w.Cfg.AvoidBssids.Add(Extender); w.Cfg.AvoidChannels5.Clear(); w.Cfg.AvoidChannels5.Add(44);
                w.St.CurrentMode = "5"; w.St.OriginalSystem["wifiDC"] = "0x00000002";   // this PC's own battery setting before the app: medium power saving
                return w;
            }
            static ConnInfo On(string ssid = "home", string bssid = Me, string band = "5", int channel = 157) { return new ConnInfo { Connected = true, Ssid = ssid, Bssid = bssid, Band = band, Channel = channel }; }
            static string Order(Watchdog w, string current, out string why) { return string.Join(">", w.FallbackOrder(current, out why)); }
            static string Order(Watchdog w, string current) { string why; return Order(w, current, out why); }
            static void Crash(Watchdog w, string key, double hoursAgo, string card = null) { w.St.Incidents.Add(new IncidentRec { Time = DateTime.UtcNow.AddHours(-hoursAgo), Kind = "crash", Key = key, Card = card }); }
            static void Rank(Watchdog w, string key, double seconds, int stalls, string net = "home", string card = null, int daysAgo = 0)
            {
                w.St.RankStats[(card ?? Seam.Card) + "\n" + net + "\n" + key + "\n" + RankDay(DateTime.UtcNow.AddDays(-daysAgo))] = new ChannelStat { Seconds = seconds, Stalls = stalls };
            }

            public static int RunAll()
            {
                foreach (var t in new Action[] { AfterPause, AfterPauseRace, StepDown, BusyRouter, DriverReport, Stretches, OutagesAndSwitches, DriverCpu, RankingData, BandScores, PartialBandTest, BandChecks, GameChanges, GameChangesStress, WifiDirectLate, PowerShellErrors, BatterySaving, BatteryPlans, BatteryOwnPlan, BatteryOtherPlans, BatteryLeftovers, BatteryRestore, BatteryErrors, LowLatency, TrafficRules, DisabledCard, WifiService, SettingsMessages })
                    try { t(); } catch (Exception ex) { Check(t.Method.Name + " ran to the end", false, ex); }
                Console.WriteLine("passed: " + passed + ", failed: " + failed);
                return failed == 0 ? 0 : 1;
            }

            static void AfterPause()
            {
                Group("What waits for the end of a pause (round 3 #1)");
                int hardened = 0; Seam.OnHarden = () => Interlocked.Increment(ref hardened);
                var w = New(); w.Paused = true;
                Is("a battery change says it waits", w.HardenForSettings(true), " (applies when actions resume)");
                Check("  and needs automatic fixes", w.hardenAfterPause && !w.settingsAfterPause);
                w.HardenForSettings(false); Check("a traffic-priority change doesn't", w.settingsAfterPause);
                w.RestoreOriginal();
                Check("Restore original cancels both", !w.hardenAfterPause && !w.settingsAfterPause);
                w.Resume(); Quiet(); Is("  so resuming doesn't tune the PC again", hardened, 0);

                w = New(); w.Paused = true; w.HardenForSettings(false); w.Cfg.AutoActions = false; w.Resume();
                Check("a traffic-priority change applies even if automatic fixes were turned off", Wait(() => Seam.Count("game traffic priority:") == 1));
                Quiet(); Check("  but only the traffic rules, not the power settings", hardened == 0 && Seam.Count("/setacvalueindex") == 0, hardened);
                w = New(); w.Paused = true; w.HardenForSettings(true); w.Cfg.AutoActions = false; w.Resume(); Quiet();
                Is("a battery change doesn't", hardened, 0);
                w = New(); w.Paused = true; w.HardenForSettings(true); w.Resume();
                Check("  but does with them on", Wait(() => hardened == 1), hardened);
            }

            static void AfterPauseRace()
            {
                Group("A setting saved just as the pause ends (round 4 #8)");
                int hardened = 0; Seam.OnHarden = () => Interlocked.Increment(ref hardened);
                int missed = 0, left = 0, app = 0; const int Runs = 300;
                for (int i = 0; i < Runs; i++)
                {
                    var w = New(); w.Paused = true; int before = Volatile.Read(ref hardened); var go = new ManualResetEventSlim();
                    bool appAsks = i % 3 == 0; if (appAsks) app++;
                    var a = new Thread(() => { go.Wait(); if (appAsks) w.HardenSoon(); else w.HardenForSettings(i % 2 == 0); });
                    var b = new Thread(() => { go.Wait(); w.Resume(); });
                    a.Start(); b.Start(); go.Set(); a.Join(); b.Join();
                    if (!Wait(() => Volatile.Read(ref hardened) > before, 2000)) missed++;
                    if (w.hardenAfterPause || w.settingsAfterPause) left++;
                }
                Is("in " + Runs + " tries (" + app + " of them the app's own), none was missed", missed, 0);
                Is("  and nothing was left waiting", left, 0);
            }

            static void StepDown()
            {
                Group("Stepping down from a band with a problem (round 3 #2, round 4 #10)");
                var w = New(); Crash(w, "5|157", 24); string why;
                Is("the ranking puts the band that crashed last", Order(w, "6"), "2.4>5");
                Is("but the first choice is tried first", string.Join(">", w.StepDownOrder("6", out why)), "5>2.4");
                Check("  and the reason says so", why.StartsWith("5 GHz is your first choice"), why);
                Is("on the first choice: just the ranking", string.Join(">", w.StepDownOrder("5", out why)), Order(w, "5"));
                w.St.ModeFailedUntil["5"] = DateTime.UtcNow.AddHours(1);
                Is("a blocked first choice isn't moved to the front", string.Join(">", w.StepDownOrder("6", out why)), "2.4>5");
                Check("  or given as the reason", !why.Contains("first choice"), why);
            }

            static void BusyRouter()
            {
                Group("Router busy, or a hung card? (round 3 #3 and #5)");
                var w = New(); var now = DateTime.Now; w.Conn = On();
                var heard = new List<Bss> { new Bss { Bssid = Me, Ssid = "home", Rssi = -50, Seen = DateTime.UtcNow } };
                w.downSince = now.AddMinutes(-10); w.ladderFrom = now.AddSeconds(-60);
                Check("down for 10 minutes, but recovery started a minute ago: waits", w.RouterBusy(heard, "home"));
                w.ladderFrom = now.AddSeconds(-185); Check("over 3 minutes of recovery: doesn't", !w.RouterBusy(heard, "home"));
                w.ladderFrom = DateTime.MinValue; w.downSince = now.AddMinutes(-2); Check("down for 2 minutes without a pause: waits", w.RouterBusy(heard, "home"));
                w.downSince = now.AddMinutes(-10); w.ladderFrom = now.AddSeconds(-60); Crash(w, "5|157", 9 / 60.0);
                Check("a crash earlier in the same outage: doesn't", !w.RouterBusy(heard, "home"));
                w.St.Incidents.Clear();
                Check("on another network than the one being recovered: doesn't", !w.RouterBusy(heard, "other"));
                w.Cfg.AvoidBssids.Add(Me); Check("on an avoided access point: doesn't", !w.RouterBusy(heard, "home"));
                w.Cfg.AvoidBssids.Remove(Me); Check("not avoided any more: waits again", w.RouterBusy(heard, "home"));
            }

            // a 30 s trace at 10 MHz: 30 quick pings from second 1, plus the given ones (sent, back, ms, wait in ms)
            static string Report(double lastSecond, int lost, double planned, bool stopFailed, double callMs, params double[][] extra)
            {
                var r = new KernelTrace.Result { Freq = 1e7, ClockType = 1, Calls = 10, First = 1, Last = (long)(lastSecond * 1e7), Planned = planned, StopFailed = stopFailed };
                r.Routines[5000] = new KernelTrace.Routine { Count = 10, TotalUs = 100, MaxUs = Math.Max(50, callMs * 1000) };
                if (callMs > 0) r.Long.Add(new KernelTrace.LongCall { Start = (long)5e7, End = (long)(5e7 + callMs * 1e4), Address = 5000 });
                var map = new DriverMap(new[] { new KeyValuePair<ulong, string>(4096, "nvlddmkm.sys") });
                var pings = Enumerable.Range(0, 30).Select(i => new[] { 1 + i * 0.05, 1.003 + i * 0.05, 3, 0 }).Concat(extra)
                    .Select(x => new PingSpan { Sent = (long)(x[0] * 1e7), Back = (long)(x[1] * 1e7), Ms = x[2], Wait = x[3] }).ToList();
                return DriverLatency.Report(r, map, pings, lost);
            }
            static void DriverReport()
            {
                Group("The driver latency report on an incomplete trace (round 3 #6, round 4 #2 and #3, round 5 #1)");
                var slow = new[] { 10.0, 10.05, 50, 0 }; var held = new[] { 10.0, 10.03, 2, 28 };
                var t = Report(30, 0, 30, false, 0, slow);
                Check("complete: rules a driver out", t.StartsWith("No driver held a processor for long") && t.Contains("A 50 ms ping: no driver call of 0.1 ms or more ran during it, so a slow DPC or interrupt didn't cause it."), t);
                t = Report(30, 500, 30, false, 0, slow);
                Check("dropped events: neither the headline nor the ping does", t.StartsWith("No long driver call was recorded, but Windows dropped some events") && !t.Contains("didn't cause it"), t);
                t = Report(30, 500, 30, false, 0, held);
                Check("  nor a ping held up on this PC", t.Contains("held up on this PC") && !t.Contains("didn't cause it"), t);
                t = Report(20, 0, 30, false, 0, slow);
                Check("ended early (20 of 30 s): neither does, even for a ping it covers", t.StartsWith("The trace ended early, so this can't rule a driver out") && !t.Contains("didn't cause it"), t);
                Check("  and it says how much it covers", t.Contains("The trace covers 20 s of the planned 30 s"), t);
                t = Report(30, 0, 30, true, 0, slow); Check("couldn't be stopped normally: counts as ended early", t.StartsWith("The trace ended early"), t);
                t = Report(8, 0, 30, false, 5, new[] { 4.99, 5.19, 200, 0 }, new[] { 9.0, 10.0, -1, 0 }, new[] { 11.0, 12.0, -1, 0 }, new[] { 13.0, 14.0, -1, 0 });
                Check("pings after the trace don't hide one it can explain", t.Contains("A 200 ms ping: the longest recorded driver call during it took 5.00 ms in nvlddmkm.sys"), t);
                Check("  they're only counted", t.Contains("3 slow or lost pings weren't fully covered by the trace") && !t.Contains("None were slow"), t);
                t = Report(8, 0, 30, false, 0, held); Check("a held-up ping after the trace can't rule a driver out", t.Contains("The trace doesn't cover all of them, so a driver can't be ruled out."), t);
            }

            static void Step(Watchdog w, ConnInfo c, DateTime at, bool own = false) { w.MeasureStretch(c, at, (at - w.lastTick).TotalSeconds, own); w.lastTick = at; }
            static int Stalls(Watchdog w, string key) { ChannelStat s; return w.St.Channels.TryGetValue(key, out s) ? s.Stalls : 0; }
            static void Stretches()
            {
                Group("Time and stalls per channel (round 3 #7 and #9, round 4 #6, round 5 #3 and #4, round 6 #3)");
                var t0 = DateTime.Now.AddMinutes(-10); var w = New(); w.lastTick = t0.AddSeconds(-5);
                Step(w, On(channel: 36), t0); Step(w, On(channel: 36), t0.AddSeconds(5));
                Is("a stretch needs the same place at both ends", w.stallSpans.Count, 1);
                w.Pinger.AddForTest(t0.AddSeconds(2), 250); w.CountStalls(t0.AddSeconds(4));
                Check("while a ping from it may still be out, it isn't counted", Stalls(w, "5|36") == 0 && w.stallSpans.Count == 1);
                w.Pinger.AddForTest(t0.AddSeconds(4.8), -1);   // sent just before the drop, finished long after it
                Step(w, new ConnInfo(), t0.AddSeconds(10)); Step(w, On(), t0.AddSeconds(15)); Step(w, On(), t0.AddSeconds(20));
                w.CountStalls(t0.AddSeconds(12));
                Is("after the drop, both stalls before it still count for channel 36", Stalls(w, "5|36"), 2);
                Is("  with its 5 seconds", w.St.Channels["5|36"].Seconds, 5.0);
                w.CountStalls(t0.AddSeconds(30)); Is("the next channel doesn't get them", Stalls(w, "5|157"), 0);
                var key = Seam.Card + "\nhome\n5|36\n" + RankDay(t0.AddSeconds(5).ToUniversalTime());
                Check("the ranking gets the same time and stalls, by card, network and day", w.St.RankStats.ContainsKey(key) && w.St.RankStats[key].Stalls == 2 && w.St.RankStats[key].Seconds == 5, string.Join(" | ", w.St.RankStats.Keys));

                Action<string, Func<Watchdog, ConnInfo>, bool, bool> place = (name, conn, span, ranked) =>
                {
                    var x = New(); x.lastTick = t0.AddSeconds(-5); Step(x, conn(x), t0); Step(x, conn(x), t0.AddSeconds(5));
                    Check(name, x.stallSpans.Count == (span ? 1 : 0) && (!span || (x.stallSpans[0].Item4 != null) == ranked), x.stallSpans.Count + " stretches");
                };
                place("on the router at home: counts for the ranking", x => On(), true, true);
                place("on the extender: not for the ranking", x => On(bssid: Extender), true, false);
                place("on another network: not for the ranking", x => On("cafe"), true, false);
                place("with Ethernet in use (even with stand-down off): not for the ranking", x => { x.Cfg.EthernetStandDown = false; x.onCable = true; return On(); }, true, false);
                place("disconnected: nothing", x => new ConnInfo(), false, false);

                w = New(); w.lastTick = t0.AddSeconds(-5); Step(w, On(), t0); Step(w, On(bssid: Extender), t0.AddSeconds(5));
                Is("a move between access points on the same channel: not counted", w.stallSpans.Count, 0);
                w = New(); w.lastTick = t0.AddSeconds(-5); Step(w, On(), t0); Step(w, On(), t0.AddSeconds(5)); Step(w, On(), t0.AddSeconds(10));
                w.onCable = true; Step(w, On(), t0.AddSeconds(38));
                Check("Ethernet noticed: the last 30 s leave the ranking, older time stays", w.stallSpans.Count == 3 && w.stallSpans[0].Item4 != null && w.stallSpans[1].Item4 == null && w.stallSpans[2].Item4 == null, string.Join(", ", w.stallSpans.Select(s => s.Item4 == null ? "out" : "in")));
                for (int i = 0; i < 260; i++) w.stallSpans.Add(Tuple.Create("5|157", t0, t0, (string)null));
                w.CountStalls(DateTime.MinValue); Check("if the pinger is stuck, they don't pile up", w.stallSpans.Count <= 200, w.stallSpans.Count);
            }

            static void OutagesAndSwitches()
            {
                Group("Outages and the app's own switches don't count (round 4 #7, round 6 #4)");
                var t0 = DateTime.Now.AddMinutes(-10);
                Func<Watchdog> settled = () => { var x = New(); x.lastTick = t0.AddSeconds(-5); Step(x, On(), t0); Step(x, On(), t0.AddSeconds(5)); Step(x, On(), t0.AddSeconds(10)); return x; };
                var w = settled(); Is("two normal stretches", w.stallSpans.Count, 2);
                w.Pinger.LastGwOk = t0.AddSeconds(6); w.Pinger.LastNetOk = t0.AddSeconds(4); w.LeaveOutOutage();
                Check("an outage drops what was measured after the last reply, and keeps the rest", w.stallSpans.Count == 1 && w.stallSpans[0].Item3 == t0.AddSeconds(5), w.stallSpans.Count);
                w.downSince = t0.AddSeconds(10); Step(w, On(), t0.AddSeconds(15)); Is("nothing counts during an outage", w.stallSpans.Count, 1);
                w.downSince = null; Step(w, On(), t0.AddSeconds(20)); Is("  but it does afterwards", w.stallSpans.Count, 2);

                w = settled(); w.Pinger.LastGwOk = t0.AddSeconds(10);
                Step(w, On(), t0.AddSeconds(15), own: true); Is("the app's own switch: that stretch doesn't count", w.stallSpans.Count, 2);
                Step(w, On(), t0.AddSeconds(20)); Is("  nor does the next one, which starts in the switch", w.stallSpans.Count, 2);
                Step(w, On(), t0.AddSeconds(25)); Is("  then counting goes on", w.stallSpans.Count, 3);
                w = settled(); w.Pinger.LastGwOk = t0.AddSeconds(7); Step(w, On(), t0.AddSeconds(15), own: true);
                Is("pings lost just before the switch was noticed are dropped too", w.stallSpans.Count, 1);
                w = settled(); w.Pinger.AddForTest(t0.AddSeconds(7), 140); w.CountStalls(t0.AddSeconds(11));
                Is("a short stall that doesn't become an outage still counts", Stalls(w, "5|157"), 1);
            }

            static void DriverCpu()
            {
                Group("Driver CPU samples and stalls (round 3 #7, round 4 #7, round 6 #4)");
                var t0 = DateTime.Now.AddMinutes(-10); var w = New(); var stalls = new List<DateTime>();
                Action<double, double> tick = (at, done) => { Thread.Sleep(80); w.lastCpuAt -= 10; w.DpcTick(t0.AddSeconds(at), (a, b) => stalls.Count(s => s > a && s <= b), t0.AddSeconds(done)); };
                tick(0, 0); tick(5, 0); tick(10, 4);
                Check("a sample waits while one of its pings is still out", w.dpcHist.Count == 0 && w.dpcPending.Count == 2, w.dpcHist.Count + "/" + w.dpcPending.Count);
                stalls.Add(t0.AddSeconds(4.8)); tick(15, 12);
                Check("when it finishes, the stall goes to the sample it was sent in, and no other", w.dpcHist.Count == 2 && w.dpcHist[0].Item4 && !w.dpcHist[1].Item4, w.dpcHist.Count);
                int n = w.dpcPending.Count; w.downSince = t0.AddSeconds(17); tick(20, 12); Is("a sample in an outage isn't kept", w.dpcPending.Count, n);
                w.downSince = null; tick(25, 12); Is("  nor the one it ends in", w.dpcPending.Count, n);
                tick(30, 12); Is("  but the next one is", w.dpcPending.Count, n + 1);
                w.DpcLeaveOut(t0.AddSeconds(16)); Check("samples after an outage's start are dropped", w.dpcPending.All(x => x.Item2 <= t0.AddSeconds(16)), w.dpcPending.Count);
                tick(35, 12); n = w.dpcPending.Count; w.switchSeen = true; tick(40, 12); w.switchSeen = false; tick(45, 12);
                Is("the app's own switch is left out the same way", w.dpcPending.Count, n);
            }

            static void RankingData()
            {
                Group("What the ranking uses (round 4 #6, round 5 #6 and #8)");
                var w = New(); Rank(w, "6|197", 7200, 100); Rank(w, "2.4|6", 7200, 4); string why;
                Is("stalls per hour decide", Order(w, "5", out why), "2.4>6");
                Check("  and are the reason", why == "stalls per hour: 2.4 GHz 2, 6 GHz 50", why);
                w = New(); Rank(w, "6|197", 7200, 100, card: "USB\\OTHER\\9"); Rank(w, "2.4|6", 7200, 4); Is("another card's history doesn't count", Order(w, "5"), "6>2.4");
                w = New(); Rank(w, "6|197", 7200, 100, net: "cafe"); Rank(w, "2.4|6", 7200, 4); Is("nor another network's", Order(w, "5"), "6>2.4");
                w = New(); Rank(w, "6|197", 7200, 100, daysAgo: 31); Rank(w, "2.4|6", 7200, 4); Is("nor anything over 30 days old", Order(w, "5"), "6>2.4");
                w = New(); Rank(w, "6|197", 7200, 100, daysAgo: 29); Rank(w, "2.4|6", 7200, 4); Is("29 days old still counts", Order(w, "5"), "2.4>6");
                w = New(); w.Cfg.HomeSsid = "home-5"; w.Cfg.OtherHomeNetworks.AddRange(new[] { "home-6", "home-2", "cabin" });
                Rank(w, "6|197", 7200, 100, "home-6"); Rank(w, "2.4|6", 7200, 4, "home-2");
                Is("separate names, with nothing to link them: your band order", Order(w, "5"), "6>2.4");
                w.St.BandScoresHome = "home-5\nhome-6\nhome-2"; Is("  names from one Band test belong together", Order(w, "5"), "2.4>6");
                w = New(); Rank(w, "6|197", 7200, 100, "cabin"); Rank(w, "2.4|6", 7200, 4); w.Cfg.OtherHomeNetworks.Add("cabin"); w.St.BandScoresHome = "cabin";
                Is("  but not with another place's Band test", Order(w, "5"), "6>2.4");

                w = New(); Crash(w, "6|197", 24, Seam.Card); Is("a crash on this card counts", Order(w, "5"), "2.4>6");
                w = New(); Crash(w, "6|197", 24, "USB\\OTHER\\9"); Is("a crash on another card doesn't", Order(w, "5"), "6>2.4");
                w = New(); Crash(w, "6|197", 24); Is("an older crash without a card still does", Order(w, "5"), "2.4>6");
                w = New(); Crash(w, "6|197", 24 * 8); Is("  until it's a week old", Order(w, "5"), "6>2.4");
                w = New(); w.OnIncident(new Incident { Kind = "crash", Time = DateTime.Now, Title = "test", Plain = "", Detail = "", Known = "" });
                Is("a new crash is saved with its card", w.St.Incidents.Last().Card, Seam.Card);

                w = New(); Rank(w, "5|157", 10, 0); Rank(w, "5|157", 10, 0, daysAgo: 29); Rank(w, "5|157", 10, 0, daysAgo: 40); w.St.RankStats["old\nformat\n5|157"] = new ChannelStat();
                w.PruneRankStats(); Is("clearing old history keeps 30 days, and drops entries without a day", w.St.RankStats.Count, 2);
            }

            static bool Save(Watchdog w, Dictionary<string, double> scores, params string[] nets) { DateTime? kept; return w.SaveBandScores(scores, nets, out kept); }
            static void PartialBandTest()
            {
                Group("A Band test that can't rank every band (round 7 #1)");
                Func<Dictionary<string, double>> full = () => new Dictionary<string, double> { { "5", 15 }, { "6", 90 }, { "2.4", 20 } }, part = () => new Dictionary<string, double> { { "5", 14 }, { "2.4", 25 } };
                DateTime? kept; var w = New(); Save(w, full(), "home");
                Check("a partial result doesn't replace a fuller one", w.SaveBandScores(part(), new[] { "home" }, out kept) && kept != null && w.St.BandScores.Count == 3);
                Is("  so the measured order stays", Order(w, "5"), "2.4>6");
                Check("a full result does", w.SaveBandScores(new Dictionary<string, double> { { "5", 15 }, { "6", 10 }, { "2.4", 20 } }, new[] { "home" }, out kept) && kept == null && Order(w, "5") == "6>2.4");
                w = New(); Save(w, part(), "home"); Check("the same number of bands replaces it too", w.SaveBandScores(part(), new[] { "home" }, out kept) && kept == null);
                w = New(); Save(w, full(), "home"); w.St.BandScoresAt = DateTime.UtcNow.AddDays(-31);
                Check("one over 30 days old is replaced", w.SaveBandScores(part(), new[] { "home" }, out kept) && kept == null && w.St.BandScores.Count == 2);
                w = New(); Save(w, full(), "home"); Seam.Card = "USB\\OTHER\\9"; Check("another card's is replaced", w.SaveBandScores(part(), new[] { "home" }, out kept) && kept == null); Seam.Reset();
                w = New(); w.Cfg.OtherHomeNetworks.Add("cabin"); Save(w, full(), "cabin"); Check("another home's is replaced", w.SaveBandScores(part(), new[] { "home" }, out kept) && kept == null);
                w = New(); Save(w, new Dictionary<string, double> { { "5", 15 }, { "6", 10 }, { "2.4", 20 } }, "home");
                Check("a partial result that contradicts the fuller one replaces it (final review #4)",
                      w.SaveBandScores(new Dictionary<string, double> { { "5", 60 }, { "2.4", 20 } }, new[] { "home" }, out kept) && kept == null && w.St.BandScores.Count == 2);
                Is("  so the fresh order is used", Order(w, "6"), "2.4>5");
                w = New(); Save(w, new Dictionary<string, double> { { "5", 15.2 }, { "6", 10 }, { "2.4", 15.0 } }, "home");
                Check("near-equal scores swapping places is noise: the fuller result stays (round 9 #9)",
                      w.SaveBandScores(new Dictionary<string, double> { { "5", 14.9 }, { "2.4", 15.1 } }, new[] { "home" }, out kept) && kept != null && w.St.BandScores.Count == 3);
            }

            static void BandScores()
            {
                Group("Band test scores (round 3 #10, round 4 #1)");
                Func<Dictionary<string, double>> scores = () => new Dictionary<string, double> { { "5", 15 }, { "6", 90 }, { "2.4", 20 } };
                var w = New(); Check("measured at home: saved", Save(w, scores(), "home")); Is("  and used", Order(w, "5"), "2.4>6");
                Seam.Card = "USB\\OTHER\\9"; Is("ignored with another card", Order(w, "5"), "6>2.4"); Seam.Reset();
                w.Cfg.OtherHomeNetworks.Add("cabin"); w.Conn = On("cabin"); Is("ignored on another home network", Order(w, "5"), "6>2.4");
                w = New(); Check("measured somewhere else: not saved", !Save(w, scores(), "hotel") && w.St.BandScores.Count == 0);
                Check("one band measured somewhere else: not saved", !Save(w, scores(), "home", "hotspot") && w.St.BandScores.Count == 0);
                w.Cfg.OtherHomeNetworks.Add("home-2"); Check("a separate home name for each band: saved", Save(w, scores(), "home", "home-2"));
                w.Conn = On("home-2"); Is("  and used on each of them", Order(w, "5"), "2.4>6");
            }

            static void BandChecks()
            {
                Group("What keeps a band out of the Band test's ranking (round 4 #1, round 5 #9, round 6 #1, #5 and #8)");
                Func<ConnInfo, ConnInfo[], string> run = (first, later) => { var w = New(); var s = new BandWatch { Band = "5", First = first }; w.CheckBand(s, first); foreach (var c in later) w.CheckBand(s, c); return s.Problem; };
                Is("the same router throughout: nothing", run(On(), new[] { On(), On() }), null);
                Is("a network change, even there and back", run(On(), new[] { On("guest"), On() }), "the PC changed networks");
                Is("a drop and back is a drop", run(On(), new[] { new ConnInfo(), On() }), "the card didn't stay on 5 GHz");
                Is("disconnected at the start is a drop, not a network change", run(new ConnInfo(), new[] { On() }), "the card didn't stay on 5 GHz");
                Is("another band", run(On(), new[] { On(band: "2.4", channel: 6) }), "the card didn't stay on 5 GHz");
                Is("the extender", run(On(), new[] { On(bssid: Extender), On() }), "the card was on an avoided access point or channel");
                Is("an avoided channel", run(On(), new[] { On(channel: 44) }), "the card was on an avoided access point or channel");
                Seam.Cable = "Ethernet"; Is("Ethernet", run(On(), new ConnInfo[0]), "Ethernet carried the traffic");
                var text = New().BandTest();
                Check("with Ethernet in use, the Band test doesn't start", text.StartsWith("Band test not run: Ethernet"), text);
            }

            static bool Off(Watchdog w) { lock (w.StLock) return w.St.WifiDirectDisabled.Count > 0; }
            static Config Copy(Config c) { return Json.S().Deserialize<Config>(Json.S().Serialize(c)); }
            static void GameChanges()
            {
                Group("A game's Wi-Fi Direct change (round 3 #8, round 4 #5, round 5 #5 and #7, round 6 #6)");
                Seam.OnHarden = () => { };
                var w = New(); w.OnGameStarted("A", false); Check("a game starts: off", Wait(() => Off(w)));
                w.Pause(TimeSpan.FromHours(1)); Check("paused: restored", Wait(() => !Off(w)));
                w.Resume(); Check("resumed: off again", Wait(() => Off(w)));
                w.session.Streaming = true; w.GameChangesSoon("stream"); Check("a stream starts: restored", Wait(() => !Off(w)));
                w.OnGameEnded("A", true); w.OnGameStarted("B", false); Check("a new game, not streamed: off", Wait(() => Off(w)));
                Quiet(); int on = Seam.Count("Enable-NetAdapter");
                w.OnGameEnded("B", true); Quiet();
                Check("straight from one game to another: not turned on in between, even if the next one is slow to start", Off(w) && Seam.Count("Enable-NetAdapter") == on);
                w.OnGameStarted("C", false); Quiet(); Check("  or once it has started", Off(w) && Seam.Count("Enable-NetAdapter") == on);
                w.OnGameEnded("C"); Check("the game closes: restored", Wait(() => !Off(w)));
                w.Pause(TimeSpan.FromHours(1)); w.OnGameStarted("D", false); Quiet(); Check("a game starts while paused: stays on", !Off(w));
                w.InGame = false; w.Resume(); Check("resumed before the game is marked as running: off", Wait(() => Off(w)));
                w.OnGameEnded("D", true); w.Pause(TimeSpan.FromHours(1)); w.OnGameStarted("E", false); Quiet();
                Check("paused during a game change: restored", !Off(w)); w.Resume(); Check("  and off again after resuming", Wait(() => Off(w)));

                var n = Copy(w.Cfg); n.AutoActions = false; w.ApplySettings(n); Check("automatic fixes turned off: restored", Wait(() => !Off(w)));
                n = Copy(w.Cfg); n.AutoActions = true; w.ApplySettings(n); Check("  and on again: off", Wait(() => Off(w)));
                Seam.Cable = "Ethernet"; w.lastWired = DateTime.MinValue; w.CheckCable(DateTime.Now); Check("Ethernet noticed: restored", Wait(() => !Off(w)) && w.onCable);
                Seam.Cable = null; w.CheckCable(DateTime.Now.AddMinutes(1)); Check("  unplugged: off again", Wait(() => Off(w)) && !w.onCable);
                n = Copy(w.Cfg); n.EthernetStandDown = false; w.ApplySettings(n); Seam.Cable = "Ethernet"; w.CheckCable(DateTime.Now.AddMinutes(2));
                Check("with stand-down off, Ethernet is still noticed for the measurements", w.onCable && w.WiredName == null);
                w.Closing = true; w.RestoreWifiDirect("app exited"); w.GameChangesSoon("late"); Quiet(); Check("on exit: restored, and nothing turns it off again", !Off(w));
            }

            static void GameChangesStress()
            {
                Group("Game changes in any order, all at once (round 5 #5 and #7)");
                int wrong = 0;
                for (int round = 0; round < 8; round++)
                {
                    var w = New();
                    var threads = Enumerable.Range(0, 4).Select(k => new Thread(() =>
                    {
                        var r = new Random(round * 10 + k);
                        for (int i = 0; i < 60; i++)
                        {
                            switch (r.Next(5))
                            {
                                case 0: w.session = new GameSession { Game = "x", Streaming = r.Next(3) == 0 }; break;
                                case 1: w.session = null; break;
                                case 2: lock (w.pauseLock) w.Paused = true; break;
                                case 3: lock (w.pauseLock) w.Paused = false; break;
                                case 4: w.WiredName = r.Next(2) == 0 ? null : "Ethernet"; break;
                            }
                            w.GameChangesSoon("stress");
                        }
                    })).ToList();
                    threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join()); Quiet();
                    if (Off(w) != w.WifiDirectOffWanted) wrong++;
                }
                Is("8 rounds of 240 random events: it always ends as it should", wrong, 0);
            }

            static List<string> Held(Watchdog w) { lock (w.StLock) return w.St.WifiDirectDisabled.ToList(); }
            static double RetryIn(Watchdog w) { long at = Interlocked.Read(ref w.wfdRetryAt); return at == long.MaxValue ? double.NaN : (new DateTime(at, DateTimeKind.Utc) - DateTime.UtcNow).TotalSeconds; }
            static void RetryNow(Watchdog w) { Interlocked.Exchange(ref w.wfdRetryAt, DateTime.UtcNow.AddSeconds(-1).Ticks); w.WifiDirectRetryTick(); Quiet(); }
            static void WifiDirectLate()
            {
                Group("Wi-Fi Direct: an adapter that comes back late (live test, Dec 2; final review #1, #2, #3, #7, #8, #10)");
                Seam.OnHarden = () => { };
                Seam.WfdAdapters = "WFD A|WFD B";
                Action hideB = () => { lock (Seam.WfdStillOff) Seam.WfdStillOff.Add("WFD B"); }, showB = () => { lock (Seam.WfdStillOff) Seam.WfdStillOff.Clear(); };
                int partly0 = Logged("Wi-Fi Direct partly restored"), restored0 = Logged("Wi-Fi Direct restored"), back0 = Logged("every virtual adapter is back on");
                var w = New(); w.OnGameStarted("A", false); Check("a game starts: both off", Wait(() => Held(w).Count == 2));
                hideB();   // with A off, Windows stops listing B
                w.OnGameEnded("A"); Quiet();
                Check("the game closes and one comes back late: only that one stays on the list", Held(w).SequenceEqual(new[] { "WFD B" }), string.Join("|", Held(w)));
                Is("  the log doesn't call it restored", Logged("Wi-Fi Direct restored") - restored0, 0);
                Is("  it says one is still off", Logged("Wi-Fi Direct partly restored") - partly0, 1);
                Check("  and tries again in about 30 s", Math.Abs(RetryIn(w) - 30) < 5, RetryIn(w));
                int tries = Seam.Count("'WFDUP:'"); w.WifiDirectRetryTick(); Quiet(); Is("  not before then", Seam.Count("'WFDUP:'"), tries);
                RetryNow(w);
                Check("still off at the retry: tried again, next in about 60 s", Seam.Count("'WFDUP:'") == tries + 1 && Math.Abs(RetryIn(w) - 60) < 5, RetryIn(w));
                Is("  without logging it again", Logged("Wi-Fi Direct partly restored") - partly0, 1);
                Check("  the checkup counts it as coming back, though Windows doesn't list it", WifiDirectRow("WFD A=Up", Held(w), false, false).StartsWith("1 of 2 virtual adapters off; the app is turning it back on"));
                Is("  the pill says so", w.WifiDirectPill, "Wi-Fi Direct turning back on");
                showB(); RetryNow(w);
                Check("it's back: nothing left, no more retries", Held(w).Count == 0 && double.IsNaN(RetryIn(w)));
                Is("  and the log says so", Logged("every virtual adapter is back on") - back0, 1);
                Is("  no pill", w.WifiDirectPill, null);

                w.OnGameStarted("B", false); Wait(() => Held(w).Count == 2); hideB(); w.OnGameEnded("B"); Quiet(); RetryNow(w);
                Check("late again after the next game: the retries have slowed to 60 s", Math.Abs(RetryIn(w) - 60) < 5, RetryIn(w));
                w.OnGameStarted("C", false); Quiet();
                Check("a game starts while one is still off: it stays on the list with the one the game turns off", Held(w).Count == 2, string.Join("|", Held(w)));
                Is("  the pill says paused", w.WifiDirectPill, "Wi-Fi Direct paused");
                w.Pause(TimeSpan.FromHours(1)); Quiet(); Is("  paused during the game: it says it's turning back on", w.WifiDirectPill, "Wi-Fi Direct turning back on");
                w.Resume(); Quiet(); Is("  resumed: paused again", w.WifiDirectPill, "Wi-Fi Direct paused");
                int on = Seam.Count("Enable-NetAdapter"); RetryNow(w); Is("  a retry during the game turns nothing on", Seam.Count("Enable-NetAdapter"), on);
                int partly1 = Logged("Wi-Fi Direct partly restored"); w.OnGameEnded("C"); Quiet();
                Check("the game closes with B still late: the retries start over at 30 s", Math.Abs(RetryIn(w) - 30) < 5, RetryIn(w));
                Is("  and it's logged again for this game", Logged("Wi-Fi Direct partly restored") - partly1, 1);

                Func<int> missed = () => { lock (w.wfdLock) { Tuple<int, DateTime> m; return w.wfdMissing.TryGetValue("WFD B", out m) ? m.Item1 : 0; } };
                Action<int, double> setMissed = (k, minutesAgo) => { lock (w.wfdLock) w.wfdMissing["WFD B"] = Tuple.Create(k, DateTime.UtcNow.AddMinutes(-minutesAgo)); };
                Is("missing after the game, while A is listed: counted once", missed(), 1);
                setMissed(WfdGoneTries - 1, 2); w.CardMissing = true; RetryNow(w);
                Check("the Wi-Fi card is gone (a crash): not counted, so it's kept (round 9 #1)", Held(w).Contains("WFD B") && missed() == WfdGoneTries - 1, missed());
                w.CardMissing = false; lock (Seam.WfdStillOff) Seam.WfdStillOff.Add("WFD A"); RetryNow(w);
                Check("no Wi-Fi Direct adapter listed at all: not counted either", Held(w).Contains("WFD B") && missed() == WfdGoneTries - 1, missed());
                lock (Seam.WfdStillOff) Seam.WfdStillOff.Remove("WFD A"); setMissed(WfdGoneTries - 1, 0.5); RetryNow(w);
                Check("tries less than a minute apart count once", Held(w).Contains("WFD B") && missed() == WfdGoneTries - 1, missed());
                setMissed(WfdGoneTries - 1, 2); int gone0 = Logged("so the app stops waiting");
                w.GameChangesSoon("a setting changed"); Quiet();
                Check("missing on 6 tries while the card and another adapter are there: dropped, and an event doesn't reset the count (round 9 #6)",
                      Held(w).Count == 0 && double.IsNaN(RetryIn(w)), string.Join("|", Held(w)));
                Is("  and logged as gone", Logged("so the app stops waiting") - gone0, 1);
                lock (w.StLock) w.St.WifiDirectDisabled = new List<string> { "WFD B" }; Interlocked.Exchange(ref w.wfdRetryAt, long.MaxValue);
                Is("the pill while a restore is queued or running: turning back on (round 9 #5)", Run(() => { Interlocked.Increment(ref w.wfdBusy); try { return w.WifiDirectPill; } finally { Interlocked.Decrement(ref w.wfdBusy); } }), "Wi-Fi Direct turning back on");
                Is("  and once retries have stopped: still off", w.WifiDirectPill, "Wi-Fi Direct still off");
                lock (w.StLock) w.St.WifiDirectDisabled = new List<string>(); showB();

                showB(); Seam.WfdNoAnswer = true; w.OnGameStarted("D", false); Wait(() => Held(w).Count == 2); w.OnGameEnded("D"); Quiet();
                Check("no answer from Windows: nothing counts as restored or gone, and a retry is due", Held(w).Count == 2 && !double.IsNaN(RetryIn(w)));
                w.Closing = true; w.RestoreWifiDirect("app exited");
                Check("on exit with adapters still off: kept for the next start, no retry", Held(w).Count == 2 && double.IsNaN(RetryIn(w)));
                Seam.WfdNoAnswer = false; var w2 = New(); lock (w2.StLock) w2.St.WifiDirectDisabled = Held(w); w2.StartupWifiDirect(); Quiet();
                Check("  and the next start turns them on", Held(w2).Count == 0);

                var w3 = New(); lock (w3.StLock) w3.St.WifiDirectDisabled = new List<string> { "WFD A", "WFD B" }; hideB();
                var later = new Thread(() => { Thread.Sleep(150); showB(); }); later.Start(); var sw = Stopwatch.StartNew();
                w3.RestoreWifiDirectForUninstall(5, 20); later.Join();
                Check("uninstalling while one is late: it waits for it", Held(w3).Count == 0 && sw.ElapsedMilliseconds < 4000, sw.ElapsedMilliseconds);
                var w4 = New(); lock (w4.StLock) w4.St.WifiDirectDisabled = new List<string> { "WFD B" }; hideB(); int un0 = Logged("Uninstall: Wi-Fi Direct is still off");
                w4.RestoreWifiDirectForUninstall(1, 20); showB();
                Check("  and says how to turn it on if it never comes back", Held(w4).Count == 1 && Logged("Uninstall: Wi-Fi Direct is still off") - un0 == 1);
                var w5 = New(); lock (w5.StLock) w5.St.WifiDirectDisabled = new List<string> { "WFD A", "WFD B" };
                lock (Seam.WfdStillOff) { Seam.WfdStillOff.Add("WFD A"); Seam.WfdStillOff.Add("WFD B"); } sw = Stopwatch.StartNew(); w5.RestoreWifiDirectForUninstall(5, 20); showB();
                Check("  with no Wi-Fi Direct adapter listed at all (the card is gone), it doesn't wait (round 9 #4)", sw.ElapsedMilliseconds < 1000 && Held(w5).Count == 2, sw.ElapsedMilliseconds);

                var w6 = New(); lock (Seam.WfdStillOff) Seam.WfdStuck.Add("WFD A"); lock (w6.StLock) w6.St.WifiDirectDisabled = new List<string> { "WFD A" };
                lock (w6.wfdLock) w6.wfdFirstMiss["WFD A"] = DateTime.UtcNow.AddDays(-2);
                w6.OnGameStarted("E", false); Wait(() => Held(w6).Count == 2); hideB(); w6.OnGameEnded("E"); Quiet();
                Check("one adapter stuck for days doesn't stop the retries for one that's late after a new game (round 10 #6)", Held(w6).Contains("WFD B") && !double.IsNaN(RetryIn(w6)), RetryIn(w6));
                Check("  the stuck one is listed, so it never counts as missing", Held(w6).Contains("WFD A") && !w6.wfdMissing.ContainsKey("WFD A"));
                showB(); RetryNow(w6);
                Check("  once the late one is back, the one stuck for days isn't retried any more, even after more games (round 11 #3)", Held(w6).SequenceEqual(new[] { "WFD A" }) && double.IsNaN(RetryIn(w6)), RetryIn(w6));
                w6.OnGameStarted("F", false); Quiet(); w6.OnGameEnded("F"); Quiet();
                Check("  a game it didn't turn off doesn't start its day over", double.IsNaN(RetryIn(w6)), RetryIn(w6));
                var w11 = New(); lock (w11.StLock) w11.St.WifiDirectDisabled = new List<string> { "WFD B" }; lock (w11.wfdLock) w11.wfdFirstMiss["WFD B"] = DateTime.UtcNow.AddDays(-2);
                showB();   // turned back on by hand while the app was still retrying it
                w11.OnGameStarted("G", false); Wait(() => Held(w11).Contains("WFD A")); hideB(); w11.OnGameEnded("G"); Quiet();
                Check("  one turned back on by hand and turned off by a new game gets a new day of retries", Held(w11).Contains("WFD B") && !double.IsNaN(RetryIn(w11)), RetryIn(w11));
                showB();
                lock (Seam.WfdStillOff) Seam.WfdStuck.Clear(); showB();
                Seam.WfdAdapters = "WFD B"; Seam.WfdOther = 1; hideB(); var w7 = New(); lock (w7.StLock) w7.St.WifiDirectDisabled = new List<string> { "WFD B" };
                w7.RestoreWifiDirect("a game closed");
                Check("Windows lists a Wi-Fi Direct adapter the app didn't turn off: B's absence counts (round 10 #7)", w7.wfdMissing.ContainsKey("WFD B"));
                Seam.WfdOther = 0; var w8 = New(); lock (w8.StLock) w8.St.WifiDirectDisabled = new List<string> { "WFD B" }; w8.RestoreWifiDirect("a game closed");
                Check("  with none listed at all, it doesn't", !w8.wfdMissing.ContainsKey("WFD B")); showB(); Seam.WfdAdapters = "WFD A|WFD B";

                var none = new string[0];
                Is("checkup row: all on", WifiDirectRow("A=Up|B=Up", none, false, true), "on (2 virtual adapters) · turned off automatically during games");
                Is("checkup row: one adapter, on", WifiDirectRow("A=Up", none, false, false), "on");
                Is("checkup row: in a game", WifiDirectRow("A=Down", new[] { "A", "B" }, true, false), "off for the game");
                Check("checkup row: one still coming back", WifiDirectRow("A=Up|B=Down", new[] { "B" }, false, false).StartsWith("1 of 2 virtual adapters off; the app is turning it back on"));
                Check("checkup row: off, but not by the app (this PC from Nov 25 to Dec 2)", WifiDirectRow("A=Down|B=Up", none, false, false).StartsWith("1 of 2 virtual adapters off, not by the app"));
                Is("checkup row: none", WifiDirectRow("", none, false, true), "not present");
            }

            static void PowerShellErrors()
            {
                Group("PowerShell errors in the log are plain text (live test, Dec 2)");
                const string head = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">";
                string nov26 = head + "<S S=\"Error\">Get-NetAdapter : No MSFT_NetAdapter objects found with property 'Name' equal to ''.  Verify the value of the property _x000D__x000A_</S>" +
                    "<S S=\"Error\">and retry._x000D__x000A_</S><S S=\"Error\">At line:8 char:7_x000D__x000A_</S><S S=\"Error\">+ $pnp=(Get-NetAdapter -Name '').PnPDeviceID_x000D__x000A_</S>" +
                    "<S S=\"Error\">+       ~~~~~~~~~~~~~~~~~~~~~~~_x000D__x000A_</S><S S=\"Error\">    + CategoryInfo          : ObjectNotFound: (:String) [Get-NetAdapter], CimJobException_x000D__x000A_</S>" +
                    "<S S=\"Error\">    + FullyQualifiedErrorId : CmdletizationQuery_NotFound_Name,Get-NetAdapter_x000D__x000A_</S><S S=\"Error\"> _x000D__x000A_</S></Objs>";
                Is("the Nov 26 error from your log", Ps.CleanErr(nov26), "Get-NetAdapter : No MSFT_NetAdapter objects found with property 'Name' equal to ''.  Verify the value of the property and retry.");
                string two = head + "<S S=\"Error\">first : one_x000D__x000A_</S><S S=\"Error\">At line:1 char:1_x000D__x000A_</S><S S=\"Error\">second : two_x000D__x000A_</S><S S=\"Error\">+ x_x000D__x000A_</S></Objs>";
                Is("two errors: one line each", Ps.CleanErr(two), "first : one\nsecond : two");
                Is("a warning is kept", Ps.CleanErr(head + "<S S=\"warning\">careful_x000D__x000A_</S></Objs>"), "careful");
                Is("a warning and the error after it stay apart (final review #9)", Ps.CleanErr(head + "<S S=\"warning\">careful_x000D__x000A_</S><S S=\"Error\">bad : thing_x000D__x000A_</S>" +
                    "<S S=\"Error\">At line:1 char:1_x000D__x000A_</S><S S=\"Error\">+ x_x000D__x000A_</S></Objs>"), "careful\nbad : thing");
                Is("a German position line isn't part of the message", Ps.CleanErr(head + "<S S=\"Error\">Get-Foo : Fehler_x000D__x000A_</S><S S=\"Error\">In Zeile:1 Zeichen:1_x000D__x000A_</S>" +
                    "<S S=\"Error\">+ Get-Foo_x000D__x000A_</S><S S=\"Error\">+ ~~~~~~~_x000D__x000A_</S></Objs>"), "Get-Foo : Fehler");
                Is("only progress: not an error", Ps.CleanErr(head + "<Obj S=\"progress\" RefId=\"0\"><TN RefId=\"0\"><T>System.Management.Automation.PSCustomObject</T></TN><MS><I64 N=\"SourceId\">1</I64></MS></Obj></Objs>"), "");
                Is("XML characters decoded once", Ps.CleanErr(head + "<S S=\"Error\">a &lt;b&gt; &amp;amp; &quot;c&quot; &apos;d&apos;_x000D__x000A_</S></Objs>"), "a <b> &amp; \"c\" 'd'");
                Is("plain text is left alone", Ps.CleanErr("Access is denied."), "Access is denied.");
                Is("nothing stays nothing", Ps.CleanErr(null), "");
            }

            static void BatterySaving()
            {
                Group("Laptop Wi-Fi power saving during games (round 5 #5, round 6 #2 and #7)");
                Seam.Battery = true; var w = New(); w.session = new GameSession { Game = "A" };
                w.BatteryFollow(false); Check("a game starts: lifted", w.batteryLifted == true && Seam.Last("/setdcvalueindex").EndsWith(" 0"), Seam.Last("/setdcvalueindex"));
                int n = Seam.Total; w.BatteryFollow(false); Is("nothing changed: nothing written", Seam.Total, n);
                w.Paused = true; Seam.ExeResult = a => a.StartsWith("/setactive") ? 1 : 0; w.BatteryFollow(false);
                Check("paused, and Windows refuses: not taken as done", w.batteryLifted == null);
                Seam.ExeResult = null; n = Seam.Total; w.BatteryFollow(false);
                Check("the next change writes it again", w.batteryLifted == false && Seam.Total > n && Seam.Last("/setdcvalueindex").EndsWith(" 2"), Seam.Last("/setdcvalueindex"));
                w.Paused = false; Seam.ExeResult = a => -1; w.BatteryFollow(false); Check("a failed lift isn't taken as done either", w.batteryLifted == null);
                Seam.ExeResult = null; w.BatteryFollow(false); Check("  and is tried again", w.batteryLifted == true);
                w.Closing = true; w.BatteryAtExit(); Check("closing the app in a game: put back", w.batteryLifted == false && Seam.Last("/setdcvalueindex").EndsWith(" 2"));
                n = Seam.Total; w.BatteryFollow(false); Is("  and not lifted again while closing", Seam.Total, n);
                w = New(); w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); w.Cfg.AutoActions = false; w.BatteryFollow(false);
                Check("automatic fixes turned off during a game: put back", w.batteryLifted == false);
                Seam.Battery = false; n = Seam.Total; w = New(); w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); Is("no battery: nothing written", Seam.Total, n);
            }

            const string PlanA = "11111111-1111-1111-1111-111111111111", PlanB = "22222222-2222-2222-2222-222222222222";
            /// The battery values written since the last look, like "A=0 B=2".
            static string Written(ref int from)
            {
                var l = Seam.All("exe powercfg.exe /setdcvalueindex"); var r = string.Join(" ", l.Skip(from).Select(c => (c.Contains(PlanA) ? "A" : c.Contains(PlanB) ? "B" : "current") + "=" + c.Substring(c.LastIndexOf(' ') + 1)));
                from = l.Count; return r;
            }
            static void BatteryPlans()
            {
                Group("The power plan changes during a game (round 7 #6)");
                int seen = 0; Seam.Battery = true; Seam.Plan = PlanA; var w = New(); w.session = new GameSession { Game = "A" };
                w.BatteryFollow(false); Is("lifted on the plan in use", Written(ref seen), "A=0");
                Seam.Plan = PlanB; w.session = null; w.BatteryFollow(false);
                Is("another plan by the time the game closes: put back where it was lifted, and nowhere else", Written(ref seen), "A=2");
                w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); Is("the next game uses the plan in use", Written(ref seen), "B=0");
                Seam.Plan = PlanA; w.BatteryFollow(false); Is("the plan changes mid-game: put back on the old one, then lifted on the new one", Written(ref seen), "B=2 A=0");
                w.BatteryFollow(false); Is("  once", Written(ref seen), "");
                Seam.Plan = PlanB; Seam.ExeResult = a => a.Contains(PlanA) ? 1 : 0; w.BatteryFollow(false);
                Check("the old plan can't be put back: the new one isn't lifted yet", Written(ref seen) == "A=2" && w.batteryLifted == null && w.liftedPlan == PlanA);
                Seam.ExeResult = null; w.BatteryFollow(false); Is("  and both are done at the next change", Written(ref seen), "A=2 B=0");
                Check("the app never switches plans", Seam.All("/setactive").All(c => c.EndsWith("/setactive SCHEME_CURRENT")));
                w.BatteryFollow(true); Is("after the app's other settings are applied, a running game stays lifted", Written(ref seen), "B=0");
            }

            static void BatteryRestore()
            {
                Group("Restore original during a game (round 7 #2)");
                foreach (bool fails in new[] { false, true })
                {
                    Seam.Reset(); int seen = 0; Seam.Battery = true; Seam.Plan = PlanA; var w = New(); w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); Written(ref seen);
                    if (fails) Seam.ExeResult = a => 1;
                    w.RestoreOriginal(); Is(fails ? "put back, but Windows refuses" : "put back first", Written(ref seen), "A=2");
                    Seam.ExeResult = null; w.session = null; w.BatteryFollow(false); w.Closing = true; w.BatteryAtExit();
                    Is("  then closing the game or the app writes nothing", Written(ref seen), "");
                }
            }

            static int Logged(string part) { var f = Path.Combine(Paths.Logs, "watch.log"); return File.Exists(f) ? File.ReadAllLines(f).Count(l => l.Contains(part)) : 0; }
            static void BatteryErrors()
            {
                Group("A power change that Windows keeps refusing (round 7 #7)");
                const string Error = "couldn't change Wi-Fi power saving"; int before = Logged(Error);
                Seam.Battery = true; var w = New(); Seam.ExeResult = a => 1;
                for (int i = 0; i < 6; i++) { w.session = i % 2 == 0 ? new GameSession { Game = "A" } : null; w.BatteryFollow(false); }
                Check("tried every time", Seam.Count("/setdcvalueindex") == 6, Seam.Count("/setdcvalueindex")); Is("  but logged once", Logged(Error) - before, 1);
                Seam.ExeResult = a => 5; w.BatteryFollow(false); Is("a different error is logged", Logged(Error) - before, 2);
                Seam.ExeResult = null; w.BatteryFollow(false); w.session = new GameSession { Game = "A" }; Seam.ExeResult = a => 5; w.BatteryFollow(false);
                Is("so is the same one after it has worked", Logged(Error) - before, 3);
            }

            static void LowLatency()
            {
                Group("Low-latency mode while the app only watches (round 7 #4)");
                const string FixesOff = "off while automatic fixes are off (Windows' default)", PausedText = "off while paused (Windows' default)";
                Seam.OnHarden = () => { }; var w = New(); w.Cfg.LowLatencyMode = true; w.lowLatencyHeld = true; w.LowLatencyState = "background scan off, streaming mode on";
                w.Cfg.AutoActions = false; w.LowLatencyTick(On());
                Check("automatic fixes off: handed back to Windows", Seam.Count("wifi set") == 2 && !w.lowLatencyHeld); Is("  and the status says why", w.LowLatencyState, FixesOff);
                int n = Seam.Total; w.LowLatencyTick(On()); Is("  once", Seam.Total, n);
                w.Paused = true; w.Resume(); Is("resuming with them still off: the same status", w.LowLatencyState, FixesOff);
                var c = Copy(w.Cfg); c.AutoActions = true; w.ApplySettings(c); Is("turned on: the next tick fills the status in", w.LowLatencyState, "");
                w.LowLatencyTick(On()); Check("  and turns it on again", w.lowLatencyHeld);
                w.Paused = true; w.LowLatencyTick(On()); Is("paused", w.LowLatencyState, PausedText);
                c = Copy(w.Cfg); c.AutoActions = false; w.ApplySettings(c); w.Resume(); Is("automatic fixes turned off during the pause, then resumed", w.LowLatencyState, FixesOff);
                c = Copy(w.Cfg); c.LowLatencyMode = false; c.AutoActions = true; w.ApplySettings(c); Check("turned off in Settings: the status never says the app is only watching", !w.LowLatencyState.StartsWith("off while"), w.LowLatencyState);
                Quiet();
            }

            static void TrafficRules()
            {
                Group("Changing game traffic priority (round 7 #5)");
                int hardened = 0; Seam.OnHarden = () => Interlocked.Increment(ref hardened);
                var w = New(); w.Cfg.AutoActions = false; Is("automatic fixes off: applied now", w.HardenForSettings(false), "");
                Check("  only the traffic rules", Wait(() => Seam.Count("game traffic priority:") == 1)); Quiet();
                Check("  no power settings", hardened == 0 && Seam.Count("/setacvalueindex") == 0 && Seam.Count("Set-CimInstance") == 0);
                w.Cfg.AutoActions = true; w.HardenForSettings(false); Check("automatic fixes on: everything, as before", Wait(() => hardened == 1));
            }

            static void WifiService()
            {
                Group("Windows' Wi-Fi service has stopped (round 7 #3)");
                Seam.ServiceRunning = false; var w = New(); w.Paused = true; w.VanishStep(1); Is("paused: not started", Seam.Total, 0);
                w.Paused = false; w.VanishStep(1); Is("otherwise it is (by a stand-in here)", Seam.Count("start service"), 1);
                var notes = new List<string>(); w = New(); w.Cfg.AutoActions = false; w.Notify += (title, text, icon) => notes.Add(title); w.VanishStep(3); Quiet();
                Check("automatic fixes off: says it stopped, not that it keeps stopping (final review #6)", notes.SequenceEqual(new[] { "Wi-Fi service stopped" }), string.Join(", ", notes));
                notes.Clear(); w = New(); w.Notify += (title, text, icon) => notes.Add(title); w.VanishStep(3); Quiet();
                Check("  with fixes on, after its two tries: it won't stay running", notes.SequenceEqual(new[] { "Wi-Fi service won't start" }), string.Join(", ", notes));
                int admin0 = Logged("because the app isn't running as administrator"); w = New(); w.IsAdmin = false; w.VanishStep(3); Quiet();
                Is("  not running as administrator: says that, not that fixes are off (round 9 #7)", Logged("because the app isn't running as administrator") - admin0, 1);
            }

            static void BatteryOtherPlans()
            {
                Group("Laptops: plans the app didn't change keep their value, and a run that ended mid-game is repaired (round 9 #2, #3)");
                int seen = 0; Seam.Battery = true; Seam.Plan = PlanB; Seam.PlanValue = "3"; var w = New();
                lock (w.StLock) { w.St.OriginalsUnknown = false; w.St.OriginalSystem.Remove("unknown"); w.St.OriginalSystem["scheme"] = PlanA; w.St.OriginalSystem["wifiDC"] = "0x00000001"; }
                Is("no game, on a plan the app never changed: it keeps its own value", w.BatteryWifiValue(), "3");
                Seam.Plan = PlanA; Is("  the plan the backup was taken on gets the backup", w.BatteryWifiValue(), "1");
                Seam.Plan = PlanB; w.session = new GameSession { Game = "A" }; int dc0 = Seam.Count("/setdcvalueindex SCHEME_CURRENT"); w.HardenCore();
                Is("Harden during a game leaves the battery value to the game code", Seam.Count("/setdcvalueindex SCHEME_CURRENT"), dc0);
                Check("  which saves the plan's own value before it writes 0", Written(ref seen) == "B=0" && w.liftedValue == "3", w.liftedValue);
                Check("  and keeps a record of it", w.St.BatteryLiftPlan == PlanB && w.St.BatteryLiftValue == "3");
                var w2 = New(); lock (w2.StLock) { w2.St.BatteryLiftPlan = PlanB; w2.St.BatteryLiftValue = "3"; } Seam.Plan = PlanA; Seam.PlanValue = "0";
                w2.BatteryFollow(false); Is("a run that ended during a game: the next one puts that plan's value back", Written(ref seen), "B=3");
                Check("  and clears the record", w2.St.BatteryLiftPlan == null && w2.St.BatteryLiftValue == null);
            }

            static void BatteryLeftovers()
            {
                Group("Laptops: a 0 the app left, a 0 the user chose, a deleted plan, a value the user set, uninstall (rounds 10 and 11)");
                int seen = 0; Seam.Battery = true; Seam.Plan = PlanB; var w = New();
                lock (w.StLock) { w.St.OriginalsUnknown = false; w.St.OriginalSystem.Remove("unknown"); w.St.OriginalSystem["scheme"] = PlanA; w.St.OriginalSystem["wifiDC"] = "0x00000001"; }
                Seam.PlanWritten[PlanB] = "0";
                Is("a 0 the user chose (maximum performance) on a plan the app didn't change is kept (round 11 #1)", w.BatteryWifiValue(), "0");
                w.Cfg.BatteryAware = false; w.HardenCore(); w.Cfg.BatteryAware = true;
                Check("battery-aware off: the app's 0 on the plan in use is noted", w.St.BatteryZeroPlans.Contains(PlanB) && Seam.PlanNow(PlanB) == "0");
                Is("  so when it's back on, that 0 isn't kept", w.BatteryWifiValue(), "2");
                w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); Written(ref seen);
                Check("  a game on that plan: the app's 0 isn't saved as its value", w.liftedPlan == PlanB && w.liftedValue == null, w.liftedValue);
                w.session = null; w.BatteryFollow(false); Is("  so the game's end puts Windows' default back", Written(ref seen), "B=2");
                w.HardenCore(); Written(ref seen); Check("  and once the app writes a real value there, the note goes", !w.St.BatteryZeroPlans.Contains(PlanB));
                var w9 = New(); lock (w9.StLock) { w9.St.BatteryLiftPlan = PlanB; w9.St.BatteryLiftValue = "0"; w9.St.BatteryZeroPlans.Add(PlanB); } Seam.PlanWritten[PlanB] = "0";
                Seam.Plan = PlanA; w9.BatteryFollow(false); Is("a saved 0 that was the app's own isn't put back (round 11 #2)", Written(ref seen), "B=2"); Seam.Plan = PlanB;

                Seam.PlanWritten[PlanB] = "3"; w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); Written(ref seen);
                Seam.PlanWritten[PlanB] = "1"; w.session = null; w.BatteryFollow(false);
                Is("the user changes the lifted plan's value during the game: theirs is kept", Written(ref seen), "B=1");

                w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); Written(ref seen); Seam.PlansGone.Add(PlanB); Seam.Plan = PlanA;
                int gone0 = Logged("the power plan a game changed no longer exists"); w.BatteryFollow(false);
                Check("the lifted plan was deleted mid-game: the record is dropped and the plan in use is lifted", Written(ref seen) == "A=0" && w.liftedPlan == PlanA, w.liftedPlan);
                Is("  logged once", Logged("the power plan a game changed no longer exists") - gone0, 1);
                var w10 = New(); lock (w10.StLock) { w10.St.BatteryLiftPlan = PlanB; w10.St.BatteryLiftValue = "3"; } Seam.PlansGone.Add(PlanB); Seam.Plan = PlanA; w10.BatteryFollow(false);
                Check("a saved change on a plan that's gone, with no game: dropped, nothing written (round 11 #5)", Written(ref seen) == "" && w10.St.BatteryLiftPlan == null);

                var w3 = New(); lock (w3.StLock) { w3.St.BatteryLiftPlan = PlanB; w3.St.BatteryLiftValue = "3"; } Seam.PlansGone.Clear();
                w3.PrepareUninstall(); w3.BatteryAtExit(); Is("uninstall puts back a battery change saved by a run that ended during a game", Written(ref seen), "B=3");
            }
            static T Run<T>(Func<T> f) { return f(); }

            static void BatteryOwnPlan()
            {
                Group("Each power plan gets its own battery value back (final review #5)");
                int seen = 0; Seam.Battery = true; Seam.Plan = PlanA; var w = New();
                lock (w.StLock) { w.St.OriginalsUnknown = false; w.St.OriginalSystem.Remove("unknown"); w.St.OriginalSystem["scheme"] = PlanA; w.St.OriginalSystem["wifiDC"] = "0x00000001"; }
                w.session = new GameSession { Game = "A" }; w.BatteryFollow(false); Is("lifted on A", Written(ref seen), "A=0");
                Seam.Plan = PlanB; Seam.PlanValue = "3"; w.BatteryFollow(false);
                Is("the plan changes mid-game: A gets its own value back (from the backup), then B is lifted", Written(ref seen), "A=1 B=0");
                Seam.PlanValue = "0"; w.session = null; w.BatteryFollow(false); Is("the game closes: B gets the value it had before, not A's", Written(ref seen), "B=3");
            }

            static void DisabledCard()
            {
                Group("A card that's disabled or missing while paused (round 4 #4, round 5 #2)");
                Func<Watchdog> missing = () => { var x = New(); x.Paused = true; x.missingSince = DateTime.Now.AddMinutes(-2); return x; };
                var now = DateTime.Now; var w = missing(); w.missingSince = now.AddSeconds(-10); Seam.PnpCode = 22; w.PausedCardCheck(now, false); Quiet();
                Check("missing for 10 s: nothing yet", w.vanishStep == 0 && Seam.Total == 0);
                w = missing(); w.PausedCardCheck(now, false); Quiet();
                Check("disabled by the user: left alone", w.vanishStep == 9 && Seam.Total == 0);
                w = missing(); Adapter.cutOffTicks = DateTime.UtcNow.Ticks; w.PausedCardCheck(now, false);
                Check("left off by the app's own cut-off restart: turned back on, no step used up", Wait(() => Seam.Count("/enable-device") == 1) && w.vanishStep == 0);
                Quiet(); w.PausedCardCheck(now.AddSeconds(31), false); Quiet(); Is("  once only", Seam.Count("/enable-device"), 1);
                Seam.Reset(); w = missing(); Adapter.cutOffTicks = DateTime.UtcNow.AddMinutes(-6).Ticks; Seam.PnpCode = 22; w.PausedCardCheck(now, false); Quiet();
                Check("a cut-off restart over 5 minutes ago doesn't count", w.vanishStep == 9 && Seam.Total == 0);
                var notices = new List<string>();
                Seam.Reset(); w = missing(); Seam.PnpCode = 10; w.Notify += (title, text, icon) => notices.Add(title); w.PausedCardCheck(now, false); Quiet();
                Check("not responding, but not disabled: only a notice", w.vanishStep == 0 && Seam.Total == 0 && notices.Count == 1 && notices[0] == "Wi-Fi card stopped responding", string.Join(", ", notices));
                Seam.Reset(); w = missing(); Seam.PnpCode = 22; Adapter.cutOffTicks = DateTime.UtcNow.Ticks; w.vanishStep = 1; w.VanishStep(1);
                Check("a step that was queued just before the pause turns it back on too", Seam.Count("/enable-device") == 1 && w.vanishStep != 9, w.vanishStep);
                Seam.Reset(); w = missing(); Seam.PnpCode = 10; w.VanishStep(1); Is("but never restarts the card while paused", Seam.Total, 0);
            }

            static void SettingsMessages()
            {
                Group("What Settings says after a Wi-Fi Direct change (round 6 #9)");
                var w = New(); w.Cfg.SuspendWifiDirectWhileGaming = false; var n = Copy(w.Cfg); n.SuspendWifiDirectWhileGaming = true;
                var t = w.ApplySettings(n); Check("turned on", t == "Pausing Wi-Fi Direct while gaming on.", t);
                n = Copy(w.Cfg); n.SuspendWifiDirectWhileGaming = false; t = w.ApplySettings(n); Check("turned off", t == "Pausing Wi-Fi Direct while gaming off.", t);
                w.Paused = true; w.InGame = true; n = Copy(w.Cfg); n.SuspendWifiDirectWhileGaming = true; t = w.ApplySettings(n);
                Check("turned on in a game while paused", t == "Pausing Wi-Fi Direct while gaming on (applies when actions resume).", t);
                t = w.ApplySettings(Copy(w.Cfg)); Check("nothing changed", t == "Saved. Nothing needed re-applying.", t);
                Quiet();
            }
        }
    }
}
