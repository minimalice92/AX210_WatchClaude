// AX210_WatchClaude: why Wi-Fi disconnected or couldn't connect (from Windows' reason codes, so it reads the same on any
// Windows language), what happens around sleep and wake, and which program holds the network ports when they run out.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AX210WatchClaude
{
    public class WakeRec { public DateTime Time { get; set; } public double Seconds { get; set; } public int Problems { get; set; } }

    static class Reasons
    {
        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern uint WlanReasonCodeToString(uint code, uint size, StringBuilder buf, IntPtr reserved);
        /// Windows' own text for a WLAN reason code (in the Windows display language), or "".
        public static string Text(uint code)
        {
            try { var sb = new StringBuilder(512); return WlanReasonCodeToString(code, (uint)sb.Capacity, sb, IntPtr.Zero) == 0 ? sb.ToString().Trim() : ""; }
            catch { return ""; }
        }

        /// What a failed connection (WLAN-AutoConfig 8002) was about, from the reason code's range:
        /// "notvisible" (the network wasn't in range or broadcasting), "security" (password, keys, 802.1X),
        /// "radio" (associating or authenticating with the access point), "cancelled", "windows" (anything else).
        public static string FailCategory(uint code)
        {
            if (code == 0x2800B || code == 0x28002) return "notvisible";     // network not available / not visible
            if (code == 0x2800D) return "security";                          // the network key didn't match (0x48014 "mismatch suspected" is often a handshake timeout: radio)
            if (code == 0x38001) return "cancelled";                         // the operation was cancelled (a newer request replaced it)
            if (code >= 0x30000 && code < 0x60000) return "radio";          // association, authentication and key handshakes with the access point, timeouts included (weak signal or a hung card, not a password)
            return "windows";
        }
        public static string FailText(string cat)
        {
            switch (cat)
            {
                case "notvisible": return "the network wasn't in range (the router off, restarting, or out of reach)";
                case "security": return "the router rejected the password or security settings";
                case "radio": return "the access point didn't complete the connection";
                case "cancelled": return "a newer connection request replaced it";
                default: return "Windows couldn't start the connection";
            }
        }
        /// The disconnect code in WLAN-AutoConfig 8003 (observed values): 0 the driver, 2 a deliberate disconnect,
        /// 3 a new connection requested, 11 the adapter was reset, disabled or changed state.
        public static string DisconnectText(int code)
        {
            switch (code)
            {
                case 0: return "by the driver";
                case 2: return "on purpose (a disconnect request)";
                case 3: return "to switch to another connection";
                case 11: return "because the adapter was reset or turned off";
                default: return "(code " + code + ")";
            }
        }
    }

    /// TCP connections' local ports by owning process (the ephemeral ones run out under Tcpip 4231).
    static class TcpTable
    {
        [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);
        public static Dictionary<int, int> EphemeralByPid(int firstPort, out int total)
        {
            var d = new Dictionary<int, int>(); total = 0;
            foreach (var af in new[] { 2, 23 })
            {
                int size = 0; GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, 5 /* OWNER_PID_ALL */, 0); if (size <= 0) continue;
                size += 8192; IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (GetExtendedTcpTable(buf, ref size, false, af, 5, 0) != 0) continue;
                    int n = Marshal.ReadInt32(buf), row = af == 2 ? 24 : 56, portOff = af == 2 ? 8 : 20, pidOff = af == 2 ? 20 : 52, stateOff = af == 2 ? 0 : 48;
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr p = buf + 4 + i * row; int raw = Marshal.ReadInt32(p, portOff); int port = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
                        if (port < firstPort || Marshal.ReadInt32(p, stateOff) == 2) continue;   // LISTEN: not using up the dynamic range
                        int pid = Marshal.ReadInt32(p, pidOff); if (af == 2) total++; int c; d[pid] = d.TryGetValue(pid, out c) ? c + 1 : 1;   // the total is IPv4's, like the range it's compared with
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return d;
        }
    }

    partial class Watchdog
    {
        // ---------- disconnects and failed connections
        string lastFailCat = "", lastFailSsid = ""; DateTime lastFailAt = DateTime.MinValue;
        /// Classifies a Windows disconnect (8003) or failed connection (8002) before it's recorded: who or what caused it.
        void ClassifyConnEvent(Incident inc)
        {
            var t = inc.Time; bool app = AppTouchedWifi(t);
            if (inc.Kind == "disconnect")
            {
                int code; int.TryParse(inc.Detail, out code);
                string cause;
                if (app) cause = "the app's own reconnect or adapter step";
                else if (code == 0)
                {
                    bool crash; lock (StLock) crash = St.Incidents.Any(i => i.Kind == "crash" && Math.Abs((i.Time.ToLocalTime() - t).TotalSeconds) <= 15);
                    cause = crash ? "a Wi-Fi firmware crash (the chip reset)" : CardMissing && !WlanServiceDown ? "the Wi-Fi card stopped responding, or was disabled or removed" : RadioIsOff ? "Wi-Fi being switched off" : "the driver or the router (the access point stopped answering or sent the PC away: a restart, band steering or interference)";
                }
                else if (code == 2) cause = "you or another program (a deliberate disconnect)";
                else if (code == 3) cause = "you or another program switching networks";
                else if (code == 11) cause = "the adapter being reset, disabled or changing state";
                else cause = "Windows (code " + code + ")";
                inc.Title = "Wi-Fi disconnected: " + cause; inc.Plain = "Disconnected " + Reasons.DisconnectText(code) + ".";
            }
            else
            {
                uint code; uint.TryParse(inc.Detail, out code);
                var cat = Reasons.FailCategory(code); var text = Reasons.Text(code);
                inc.Title = "Wi-Fi couldn't connect: " + (app ? "the app's own connection attempt didn't complete" : Reasons.FailText(cat));
                inc.Plain = text != "" ? text : "reason code " + code;
                bool homeNet = string.IsNullOrEmpty(inc.Ssid) || IsHome(inc.Ssid);
                if (!homeNet) inc.Title = "Wi-Fi couldn't connect to another saved network: " + Reasons.FailText(cat);
                else { lastFailCat = cat; lastFailAt = DateTime.Now; lastFailSsid = inc.Ssid ?? ""; }   // the app's own reconnects hit a wrong password too: they count toward the hold
            }
        }
        /// The app connected, disconnected or restarted the adapter around time `t`.
        bool AppTouchedWifi(DateTime t)
        {
            var c = Wlan.LastActionAt;
            return (c != DateTime.MinValue && Math.Abs((t - c).TotalSeconds) <= 20) || System.Threading.Volatile.Read(ref Wlan.Connecting) > 0 || Adapter.WorkedRecently(TimeSpan.FromSeconds(30));
        }
        /// Recovery step 3 restarts the adapter. Not when the router just rejected the password: a restart can't fix that.
        bool RecentSecurityFailure
        {
            get
            {
                if (lastFailCat != "security" || (DateTime.Now - lastFailAt).TotalMinutes >= 3) return false;
                var target = !string.IsNullOrEmpty(dropSsid) ? dropSsid : (CurrentHome ?? Cfg.HomeSsid);   // the network being recovered
                return lastFailSsid == "" || string.IsNullOrEmpty(target) || lastFailSsid == target;
            }
        }
        public List<string[]> DisconnectSummary(int days)
        {
            List<IncidentRec> l; var since = DateTime.UtcNow.AddDays(-days);
            lock (StLock) l = St.ConnEvents.Where(i => i.Time >= since).ToList();
            // the app's own reconnects and switches are counted once at the end, so they don't crowd out real causes
            int mine = l.Count(i => (i.Title ?? "").Contains("the app"));
            var r = l.Where(i => !(i.Title ?? "").Contains("the app")).GroupBy(i => i.Title ?? "").OrderByDescending(g => g.Count()).Select(g => new[] { g.Count().ToString(), g.Key }).ToList();
            if (mine > 0) r.Add(new[] { mine.ToString(), "the app's own reconnects and switches" });
            return r;
        }

        // ---------- sleep and wake
        DateTime? wakeAt; bool wakeSlowNoted; DateTime wakeSettleUntil = DateTime.MinValue, resumedAt = DateTime.MinValue;
        void OnPowerMode(Microsoft.Win32.PowerModes mode)
        {
            if (mode == Microsoft.Win32.PowerModes.Suspend) { Log.Write("WAKE", "Going to sleep"); return; }
            if (mode != Microsoft.Win32.PowerModes.Resume) return;
            downSince = null; ladderHold = ""; offlineNoted = false; routerBackAt = ladderScanAt = DateTime.MinValue; resumeGrace = DateTime.Now.AddSeconds(60); sixBackTries = 0; sixBackNext = DateTime.MinValue; offSixSince = null; wakeAt = DateTime.Now; wakeSlowNoted = false; resumedAt = DateTime.Now;
            bool trouble;
            lock (StLock)
            {
                trouble = WakeTroubleLocked();
                St.Wakes.Add(new WakeRec { Time = DateTime.UtcNow, Seconds = -1 });   // filled in once back online
                if (St.Wakes.Count > 40) St.Wakes.RemoveRange(0, St.Wakes.Count - 30);
            }
            if (trouble) wakeSettleUntil = DateTime.Now.AddMinutes(3);   // problems often follow a wake here: optional changes wait
            Log.Write("WAKE", "Woke from sleep");
        }
        /// After a wake: how long until the router answers again, recorded per wake.
        void WakeTick(ConnInfo c, bool linkUp, bool expected, DateTime now)
        {
            if (wakeAt == null) return;
            if (RadioIsOff) { wakeAt = null; lock (StLock) St.Wakes.RemoveAll(w => w.Seconds < 0); return; }   // Wi-Fi switched off: nothing to time
            double secs = (now - wakeAt.Value).TotalSeconds;
            bool viaWifi = c.Connected && linkUp && (now - Pinger.LastGwOk).TotalSeconds < 6, viaOther = expected && (now - Pinger.LastNetOk).TotalSeconds < 6;
            if (viaWifi || viaOther)
            {
                wakeAt = null;
                Log.Write("WAKE", string.Format("Back online {0:0.#} s after waking — {1}", secs, viaWifi ? Describe(c) : WiredName != null ? "over Ethernet" : "through another adapter"));
                lock (StLock) { var w = St.Wakes.LastOrDefault(); if (w != null && w.Seconds < 0) w.Seconds = Math.Round(secs, 1); }
                nudge.Set();   // the placement check confirms band, access point and settings right away
            }
            else if (secs > 120 && !wakeSlowNoted) { wakeSlowNoted = true; Log.Write("WAKE", "Still offline 2 minutes after waking"); }
            else if (secs > 600) { wakeAt = null; lock (StLock) { var w = St.Wakes.LastOrDefault(); if (w != null && w.Seconds < 0) { w.Seconds = 600; w.Problems++; } } }   // never got back online: that wake had trouble
        }
        /// A crash or outage within 10 minutes of the last wake counts against that wake.
        void WakeProblem(bool outage = true)
        {
            if (outage && (wakeAt != null || DateTime.Now < resumeGrace)) return;   // the routine reconnect after a wake isn't trouble; a crash is
            lock (StLock)
            {
                var w = St.Wakes.LastOrDefault(); if (w == null || (DateTime.UtcNow - w.Time).TotalMinutes > 10) return;
                w.Problems++;
                if (w.Problems == 1 && WakeTroubleLocked()) Log.Write("WAKE", "Wi-Fi trouble often follows waking from sleep on this PC; after a wake, optional changes now wait a few minutes");
            }
        }
        bool WakeTroubleLocked() { var l = St.Wakes.Skip(Math.Max(0, St.Wakes.Count - 10)).ToList(); return l.Count >= 5 && l.Count(w => w.Problems > 0) >= 3; }
        public string WakeSummary()
        {
            List<WakeRec> l; lock (StLock) l = St.Wakes.Skip(Math.Max(0, St.Wakes.Count - 10)).ToList();
            var done = l.Where(w => w.Seconds >= 0 && w.Seconds < 600).ToList(); int lost = l.Count(w => w.Seconds >= 600), bad = l.Count(w => w.Problems > 0);
            if (done.Count == 0 && lost == 0) return "no wake from sleep recorded yet";
            return (done.Count > 0 ? string.Format("back online {0:0.#} s after waking on average (last {1})", done.Average(w => w.Seconds), done.Count) : "no recent wake got back online quickly")
                + (lost > 0 ? string.Format("; {0} didn't get back online within 10 minutes", lost) : "") + (bad > 0 ? string.Format("; {0} had Wi-Fi trouble within 10 minutes", bad) : "");
        }

        // ---------- network ports
        public int TcpInUse, TcpClosing; public string TcpTop = ""; int portStart = 49152, portCount = 16384; bool portRangeRead;
        void ReadPortRange()
        {
            if (portRangeRead) return; portRangeRead = true;
            try
            {
                string so; Exe.Run("netsh.exe", "int ipv4 show dynamicport tcp", 10000, out so);   // two numbers: start port, number of ports
                var m = Regex.Matches(so ?? "", @"\b(\d{3,5})\b");
                if (m.Count >= 2) { int s = int.Parse(m[0].Value), n = int.Parse(m[1].Value); if (s >= 1024 && n >= 255 && s + n <= 65536) { portStart = s; portCount = n; } }
            }
            catch { }
        }
        void CheckTcp()
        {
            try
            {
                ReadPortRange(); int total, closing; var d = TcpTable.EphemeralByPid(portStart, out total);
                d.TryGetValue(0, out closing); d.Remove(0);   // process 0: connections that just closed, freed by Windows within minutes
                TcpInUse = total; TcpClosing = closing; TcpTop = UdpTable.Top(d, 3);
            }
            catch (Exception ex) { Log.Write("ERROR", "TCP check: " + ex.Message, false); }
        }
        public bool TcpLow { get { return TcpInUse >= portCount * 0.8; } }
        /// Windows ran out of UDP (4266) or TCP (4231) ports: name the program holding them right now.
        void OnPortsExhausted(string proto)
        {
            CheckUdp(false, true); CheckTcp();
            var top = proto == "TCP" ? TcpTop : UdpTop;
            lock (StLock) { St.LastPortExhaustion = DateTime.UtcNow; St.LastPortExhaustionText = proto + ": " + (top == "" ? "owner unknown" : top); }
            Log.Write("UDP", proto + " ports ran out" + (top != "" ? "; biggest users right now: " + top : ""));
            string closing = proto == "TCP" && TcpClosing > 0 ? " " + TcpClosing + " are connections that just closed; Windows frees those within a few minutes." : "";
            Note("ports", "Network ports ran out (" + proto + ")", "New connections fail until ports free up." + (top != "" ? " Biggest user: " + top + ". Restarting that program frees them." : "") + closing, ToolTipIcon.Warning, 30);
        }
    }
}
