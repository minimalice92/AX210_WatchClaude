// AX210_WatchClaude: the home router and the link to it. The router's own traffic counters and connection state over
// UPnP (read-only, on the local network), other devices' traffic, what the router advertises, its channel moves, and
// Windows' retry counters for this PC's link.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml;

namespace AX210WatchClaude
{
    /// The router's internet-side counters and connection state through UPnP IGD, polled on its own thread every 5 s
    /// (status every 30 s). Every request goes to the router on the local network; nothing leaves it.
    class RouterWatch
    {
        public volatile bool Available, EverAvailable; public string Model = "", WanStatus = "";
        public long UptimeSec = -1;                 // how long the router's internet connection has been up (UPnP NewUptime)
        public double WanRxMbps = -1, WanTxMbps = -1;   // the whole household's internet traffic (-1 = unknown)
        public DateTime LastOk = DateTime.MinValue, LastCount = DateTime.MinValue;
        public Func<bool> Enabled; public Func<string> GatewayIp; public Func<DateTime, bool?> GatewayDownAround;   // null: no pings around then (the PC was asleep or off)
        public Func<Tuple<long, long>> PcBytes;   // this PC's own received/sent bytes, read at the same moments as the router's counters
        public volatile bool Tried; public volatile string AvailableGateway = "";   // a lookup has run; the gateway the router was readable on
        long lastPcRx = -1, lastPcTx = -1; readonly double[] othRx = { -1, -1 }, othTx = { -1, -1 };
        /// Other devices' internet traffic over the last two readings (both must show it, so a burst of this PC's own traffic
        /// at a window's edge can't pass as another device): -1 when unknown.
        public double OthersRx { get { return othRx[0] < 0 || othRx[1] < 0 ? -1 : Math.Min(othRx[0], othRx[1]); } }
        public double OthersTx { get { return othTx[0] < 0 || othTx[1] < 0 ? -1 : Math.Min(othTx[0], othTx[1]); } }
        static void Push(double[] a, double v) { a[0] = a[1]; a[1] = v; }
        public event Action<string, string, DateTime> Changed;   // kind ("reboot", "reconnect", "wandown", "wanup"), text, when

        string commonUrl, commonType; List<Tuple<string, string>> connSvcs = new List<Tuple<string, string>>();   // every WANIPConnection / WANPPPConnection
        DateTime nextDiscover = DateTime.MinValue, lastStatus = DateTime.MinValue;
        ulong lastRx, lastTx; DateTime lastCountT = DateTime.MinValue; long lastUptime = -1; DateTime lastUptimeT; int fails, discoverFails;
        string routerId;   // which router the remembered uptime and status belong to (its UPnP device UDN)
        bool seenConnected, downRaised, upSinceFound; int notConnected;   // the internet status, confirmed over two polls before it counts as down
        DateTime holdDownUntil = DateTime.MinValue;   // a router that just came back (a restart) gets a few minutes to bring its internet up

        public void Start() { new Thread(Run) { IsBackground = true, Name = "router", Priority = ThreadPriority.BelowNormal }.Start(); }
        void Run()
        {
            while (true)
            {
                try { if (Enabled == null || Enabled()) Poll(); else if (Available) Reset(); } catch { }
                Thread.Sleep(5000);
            }
        }
        /// Forgets where the router's services are, not what it last reported: when it answers again after a restart, its
        /// uptime is compared with the one from before the outage.
        void Reset() { Available = false; commonUrl = null; connSvcs = new List<Tuple<string, string>>(); WanRxMbps = WanTxMbps = -1; lastCountT = DateTime.MinValue; lastPcRx = lastPcTx = -1; othRx[0] = othRx[1] = othTx[0] = othTx[1] = -1; }

        void Poll()
        {
            var now = DateTime.UtcNow;
            if (commonUrl == null && connSvcs.Count == 0)
            {
                if (now < nextDiscover) return;
                if (GatewayIp != null && string.IsNullOrEmpty(GatewayIp())) { nextDiscover = now.AddSeconds(15); return; }   // not on a network yet
                bool found = Discover(); Tried = true;
                if (!found)   // quick retries first, then every 10 min; a router that answered in the last 30 minutes is probably restarting
                { Available = false; discoverFails++; nextDiscover = now.AddSeconds(discoverFails <= 5 || (EverAvailable && (DateTime.Now - LastOk).TotalMinutes < 30) ? 30 : 600); return; }
                discoverFails = 0; holdDownUntil = now.AddMinutes(5); upSinceFound = false;
            }
            bool any = false, tried = false;
            if (commonUrl != null)
            {
                tried = true;
                var rx = Soap(commonUrl, commonType, "GetTotalBytesReceived"); var tx = rx == null ? null : Soap(commonUrl, commonType, "GetTotalBytesSent");
                var pc = PcBytes == null ? null : PcBytes();   // right after the router's: the same window for both
                ulong r, t;
                if (rx != null && tx != null && ParseCounter(Val(rx, "NewTotalBytesReceived"), out r) && ParseCounter(Val(tx, "NewTotalBytesSent"), out t))
                {
                    any = true;
                    if (lastCountT != DateTime.MinValue)
                    {
                        double dt = (now - lastCountT).TotalSeconds, dr = Delta(lastRx, r), dtx = Delta(lastTx, t);
                        if (dt >= 1 && dt < 120 && dr >= 0 && dtx >= 0)
                        {
                            double a = dr * 8 / dt / 1e6, b = dtx * 8 / dt / 1e6;
                            if (a < 20000 && b < 20000)   // beyond any home link: a bad reading
                            {
                                WanRxMbps = a; WanTxMbps = b; LastCount = DateTime.Now;
                                if (pc != null && lastPcRx >= 0 && pc.Item1 >= lastPcRx && pc.Item2 >= lastPcTx)
                                { Push(othRx, Math.Max(0, a - (pc.Item1 - lastPcRx) * 8 / dt / 1e6)); Push(othTx, Math.Max(0, b - (pc.Item2 - lastPcTx) * 8 / dt / 1e6)); }
                                else { Push(othRx, -1); Push(othTx, -1); }
                            }
                        }
                    }
                    lastRx = r; lastTx = t; lastCountT = now;
                    if (pc != null) { lastPcRx = pc.Item1; lastPcTx = pc.Item2; } else lastPcRx = lastPcTx = -1;
                }
            }
            if (connSvcs.Count > 0 && (now - lastStatus).TotalSeconds >= 30)
            {
                lastStatus = now; tried = true;
                // a router can list several internet connection services (DSL: IP and PPP) with only one in use: the connected one counts
                Dictionary<string, string> pick = null; bool all = true;
                foreach (var svc in connSvcs.ToList())
                {
                    var s = Soap(svc.Item1, svc.Item2, "GetStatusInfo"); if (s == null) { all = false; continue; }
                    if (pick == null) pick = s;
                    if (Val(s, "NewConnectionStatus") == "Connected") { pick = s; break; }
                }
                if (pick != null)
                {
                    any = true; bool up = Val(pick, "NewConnectionStatus") == "Connected";
                    if (up || all) Status(Val(pick, "NewConnectionStatus") ?? "", Val(pick, "NewUptime"), now);   // one service timing out mustn't hide the connected one
                }
            }
            if (any) { fails = 0; Available = EverAvailable = true; LastOk = DateTime.Now; AvailableGateway = (GatewayIp == null ? null : GatewayIp()) ?? ""; }
            // gone only when requests were tried and nothing answered for over a minute (a router without traffic counters
            // answers only the status call, every 30 s)
            else if (tried && ++fails >= 3 && (DateTime.Now - LastOk).TotalSeconds > 60) { Reset(); nextDiscover = now.AddSeconds(30); }
        }

        void Status(string st, string upText, DateTime nowUtc)
        {
            if (st == "Connected")
            {
                if (downRaised) Raise("wanup", "The router's internet connection is back", DateTime.Now);
                downRaised = false; notConnected = 0; seenConnected = true; upSinceFound = true; WanStatus = st;
            }
            else
            {
                notConnected++;
                if (notConnected >= 2 || !seenConnected) WanStatus = st;   // shown once confirmed by a second poll
                if (notConnected >= 2 && seenConnected && !downRaised && (upSinceFound || nowUtc > holdDownUntil)) { downRaised = true; Raise("wandown", "The router reports its internet connection is down (" + (st == "" ? "no status" : st) + ")", DateTime.Now); }
            }
            long up; if (!long.TryParse(upText, out up) || up <= 0) return;
            if (lastUptime > 0 && (nowUtc - lastUptimeT).TotalHours < 3)   // after a long gap (router watch off) just start over
            {
                long expected = lastUptime + (long)(nowUtc - lastUptimeT).TotalSeconds;
                if (up + 120 < expected)   // the counter started over: the router restarted, or redialled its internet connection
                {
                    var when = DateTime.Now.AddSeconds(-up);
                    bool? down = GatewayDownAround == null ? null : GatewayDownAround(when);
                    if (down == true) Raise("reboot", "The router restarted around " + when.ToString("HH:mm"), when);
                    else if (down == false) Raise("reconnect", "The router re-established its internet connection around " + when.ToString("HH:mm") + " (an ISP-side reconnect)", when);
                    else Raise("restart", "The router or its internet connection restarted around " + when.ToString("HH:mm") + ", while this PC was away", when);
                }
            }
            lastUptime = up; lastUptimeT = nowUtc; UptimeSec = up;
        }
        void Raise(string kind, string text, DateTime when) { var c = Changed; if (c != null) try { c(kind, text, when); } catch { } }

        /// Bytes added between two counter readings. UPnP counters are often 32-bit and wrap; a reading far below the last
        /// one (not near the 32-bit top) means the counter was reset, which gives no rate: -1.
        /// A byte counter. Some router firmware prints the 32-bit unsigned counter as a signed number, so past 2 GB it reads
        /// negative (-717229217 is 3577738079): read it as the unsigned value it is.
        public static bool ParseCounter(string s, out ulong v)
        {
            if (ulong.TryParse(s, out v)) return true;
            long l; if (long.TryParse(s, out l) && l < 0 && l >= int.MinValue) { v = (ulong)(l + 0x100000000L); return true; }
            v = 0; return false;
        }
        public static double Delta(ulong was, ulong now)
        {
            if (now >= was) return now - was;
            if (was >= 0xC0000000UL && was <= 0xFFFFFFFFUL && now < 0x40000000UL) return (double)(now + 0x100000000UL - was);
            return -1;
        }

        bool Discover()
        {
            var locs = new List<string>(); string gw = GatewayIp == null ? null : GatewayIp();
            try
            {
                using (var u = new UdpClient())
                {
                    u.Client.ReceiveTimeout = 2500;
                    foreach (var st in new[] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2" })
                    {
                        var m = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: " + st + "\r\n\r\n");
                        u.Send(m, m.Length, "239.255.255.250", 1900);
                    }
                    var until = DateTime.UtcNow.AddSeconds(2.5);
                    while (DateTime.UtcNow < until)
                    {
                        try
                        {
                            var ep = new IPEndPoint(IPAddress.Any, 0); var r = Encoding.ASCII.GetString(u.Receive(ref ep));
                            var loc = Regex.Match(r, @"(?im)^LOCATION:\s*(\S+)").Groups[1].Value.Trim();
                            if (loc != "" && !locs.Contains(loc)) locs.Add(loc);
                        }
                        catch (SocketException) { break; }
                    }
                }
            }
            catch { return false; }
            // the gateway itself first: a mesh pod or another device can answer too
            foreach (var loc in locs.OrderBy(l => { Uri x; return gw != null && Uri.TryCreate(l, UriKind.Absolute, out x) && x.Host == gw ? 0 : 1; }))
                if (Describe(loc)) return true;
            return false;
        }
        bool Describe(string location)
        {
            try
            {
                var doc = new XmlDocument { XmlResolver = null };
                var req = (HttpWebRequest)WebRequest.Create(location); req.Proxy = null; req.Timeout = 4000; req.ReadWriteTimeout = 4000;
                using (var resp = req.GetResponse()) using (var s = resp.GetResponseStream()) using (var xr = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null })) doc.Load(xr);
                var baseNode = doc.SelectSingleNode("//*[local-name()='URLBase']"); var baseUri = new Uri(baseNode != null && baseNode.InnerText.Trim() != "" ? baseNode.InnerText.Trim() : location);
                string cu = null, ct = null; var conns = new List<Tuple<string, string>>();
                foreach (XmlNode svc in doc.SelectNodes("//*[local-name()='service']"))
                {
                    var type = (svc.SelectSingleNode("*[local-name()='serviceType']") ?? doc.CreateElement("x")).InnerText.Trim();
                    var ctrl = (svc.SelectSingleNode("*[local-name()='controlURL']") ?? doc.CreateElement("x")).InnerText.Trim();
                    if (ctrl == "") continue;
                    var url = new Uri(baseUri, ctrl).ToString();
                    if (cu == null && type.Contains(":WANCommonInterfaceConfig:")) { cu = url; ct = type; }
                    else if (type.Contains(":WANIPConnection:") || type.Contains(":WANPPPConnection:")) conns.Add(Tuple.Create(url, type));
                }
                if (cu == null && conns.Count == 0) return false;
                var dev = doc.SelectSingleNode("//*[local-name()='device']");
                Func<string, string> F = n => { var x = dev == null ? null : dev.SelectSingleNode("*[local-name()='" + n + "']"); return x == null ? "" : x.InnerText.Trim(); };
                Model = (F("manufacturer") + " " + F("modelName")).Trim(); if (Model == "") Model = F("friendlyName");
                // another router (a laptop on a different network): what was remembered about the last one doesn't apply
                var id = F("UDN"); if (id == "") id = baseUri.Host + "|" + Model;
                if (routerId != null && id != routerId) { lastUptime = -1; UptimeSec = -1; seenConnected = downRaised = false; notConnected = 0; WanStatus = ""; }
                routerId = id;
                commonUrl = cu; commonType = ct; connSvcs = conns;
                return true;
            }
            catch { return false; }
        }
        static Dictionary<string, string> Soap(string url, string type, string action)
        {
            try
            {
                var body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:" + action + " xmlns:u=\"" + type + "\"/></s:Body></s:Envelope>";
                var req = (HttpWebRequest)WebRequest.Create(url); req.Proxy = null; req.Method = "POST"; req.Timeout = 3000; req.ReadWriteTimeout = 3000;
                req.ContentType = "text/xml; charset=\"utf-8\""; req.Headers.Add("SOAPACTION", "\"" + type + "#" + action + "\"");
                var bytes = Encoding.UTF8.GetBytes(body); req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                var doc = new XmlDocument { XmlResolver = null };
                using (var resp = req.GetResponse()) using (var st = resp.GetResponseStream()) using (var xr = XmlReader.Create(st, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null })) doc.Load(xr);
                var r = doc.SelectSingleNode("//*[local-name()='Body']/*"); if (r == null) return null;
                var d = new Dictionary<string, string>(); foreach (XmlNode n in r.ChildNodes) if (n.NodeType == XmlNodeType.Element) d[n.LocalName] = n.InnerText.Trim();
                return d;
            }
            catch { return null; }
        }
        static string Val(Dictionary<string, string> d, string k) { string v; return d != null && d.TryGetValue(k, out v) ? v : null; }
    }

    partial class Watchdog
    {
        public readonly RouterWatch Router = new RouterWatch();
        bool RouterFresh { get { return Router.Available && (DateTime.Now - Router.LastCount).TotalSeconds < 20; } }
        /// Other devices' internet traffic: the router's total minus this PC's own (-1 = unknown).
        /// Unknown while Ethernet carries the traffic: the router's total then includes this PC's cable traffic, which isn't measured here.
        public double OthersRxMbps { get { return RouterFresh && WiredName == null ? Router.OthersRx : -1; } }
        public double OthersTxMbps { get { return RouterFresh && WiredName == null ? Router.OthersTx : -1; } }
        /// The router answered UPnP on this network before and has stopped (as opposed to a router that never did).
        public bool RouterLost
        {
            get
            {
                if (!Router.EverAvailable || Router.Available) return false;
                var gw = Pinger.Gateway ?? "";
                if (gw == "") return downSince != null && (routerSsid == "" || string.IsNullOrEmpty(dropSsid) || dropSsid == routerSsid);   // a Wi-Fi outage on its network
                if (Router.AvailableGateway != gw) return false;
                var c = Conn; if (c == null || !c.Connected) return downSince != null;
                return routerSsid == "" || c.Ssid == routerSsid;   // 192.168.1.1 elsewhere isn't it
            }
        }
        volatile string routerSsid = "";   // the Wi-Fi network the router was readable on
        DateTime? othersHeavySince; DateTime othersNotified = DateTime.MinValue, lastHousehold = DateTime.MinValue;

        void RouterStart()
        {
            Router.Enabled = () => Cfg.RouterWatch && !ReadOnly;
            Router.GatewayIp = () => Pinger.Gateway;
            Router.GatewayDownAround = GatewayDownAround;
            Router.PcBytes = () =>
            {
                try
                {
                    var ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => string.Equals(n.Id, Adapter.Guid.ToString("B"), StringComparison.OrdinalIgnoreCase));
                    if (ni == null) return null; var s = ni.GetIPStatistics(); return Tuple.Create(s.BytesReceived, s.BytesSent);
                }
                catch { return null; }
            };
            Router.Changed += OnRouterChanged;
            Router.Start();
        }
        /// The router stopped answering pings around `t` after answering before it (a restart), as opposed to an ISP-side
        /// reconnect where the router stays reachable. Unsent pings count: the Wi-Fi link drops while the router restarts.
        bool? GatewayDownAround(DateTime t)
        {
            var s = Pinger.Recent(4000);
            var near = s.Where(x => Math.Abs((x.T - t).TotalMinutes) <= 4).ToList();
            if (near.Count < 10) return null;   // no pings then: the PC was asleep or off, so it can't tell
            bool before = s.Any(x => x.Gw >= 0 && x.T < t.AddMinutes(-4) && x.T > t.AddMinutes(-15));
            return near.Count(x => x.Gw < 0) >= 10 && before;
        }
        void OnRouterChanged(string kind, string text, DateTime when)
        {
            Log.Write("ROUTER", text);
            var clearedBands = new List<string>();
            switch (kind)
            {
                case "reboot":
                case "reconnect":
                case "restart":
                    lock (StLock)
                    {
                        St.Incidents.Add(new IncidentRec { Time = when.ToUniversalTime(), Kind = "router", Title = kind == "reboot" ? "Router restarted" : kind == "reconnect" ? "Internet reconnected by the router" : "Router or internet restarted (this PC was away)", Key = lastKey, Detail = "" });
                        if (St.Incidents.Count > 600) St.Incidents.RemoveRange(0, St.Incidents.Count - 500);
                        // a Wi-Fi outage around then was the router's doing
                        var o = St.Outages.LastOrDefault(x => Math.Abs((x.Start.ToLocalTime() - when).TotalMinutes) <= 6 && (string.IsNullOrEmpty(x.Cause) || x.Cause.StartsWith("the router changed channel")));
                        if (o != null) o.Cause = kind == "reboot" ? "the router restarted" : kind == "reconnect" ? "the router redialled its internet connection" : "the router or its internet connection restarted";
                        if (kind != "reconnect")   // only a band-switch block (ProbePreferredHours long) set from 10 minutes before the restart on
                            foreach (var band in St.ModeFailedUntil.Keys.ToList())
                            {
                                DateTime setAt; var until = St.ModeFailedUntil[band];   // still the block that switch set (a trial's longer one isn't)
                                if (until > DateTime.UtcNow && St.ModeFailedSetAt.TryGetValue(band, out setAt) && Math.Abs((until - setAt).TotalHours - Cfg.ProbePreferredHours) < 0.02 && setAt >= when.ToUniversalTime().AddMinutes(-10) && setAt <= when.ToUniversalTime().AddMinutes(10))
                                { St.ModeFailedUntil.Remove(band); St.ModeFailedSetAt.Remove(band); clearedBands.Add(band); }
                            }
                    }
                    if (clearedBands.Count > 0)
                    {
                        Save(); placementRetryAt = DateTime.MinValue;   // a fix that found nothing better can look again now
                        Log.Write("ACTION", string.Join(" and ", clearedBands.Select(b => b + " GHz")) + " failed while the router was restarting, not on its own: usable again");
                    }
                    if (kind == "reboot") Note("router", "Your router restarted", "It restarted around " + when.ToString("HH:mm") + ". Wi-Fi drops around then came from the router, not this PC.", ToolTipIcon.Info, 60);
                    break;
                case "wandown": Note("wandown", "Router's internet is down", "Your router reports that its internet connection is down. That's on the ISP side, not your Wi-Fi.", ToolTipIcon.Warning, 30); break;
            }
        }

        /// Other devices' traffic during a game: added to the session and announced when it's heavy for 15 s.
        void HouseholdTick(DateTime now)
        {
            double dt = lastHousehold == DateTime.MinValue ? 0 : (now - lastHousehold).TotalSeconds; lastHousehold = now;
            TrafficSample(now);   // this PC's traffic over the last 10 minutes (the 6 GHz re-test waits for quiet)
            if (Router.Available) { var cc = Conn; if (cc != null && cc.Connected && WiredName == null) routerSsid = cc.Ssid ?? ""; }
            double orx = OthersRxMbps, otx = OthersTxMbps; var ses = session;
            if (ses != null && orx >= 0 && dt > 0 && dt < 60) lock (ses) { ses.OthersMB += (orx + otx) * dt / 8; ses.OthersPeak = Math.Max(ses.OthersPeak, Math.Max(orx, otx)); }
            bool heavy = orx > Cfg.GuardRxMbps || otx > Cfg.GuardTxMbps;
            if (!InGame || ses == null || !heavy) { othersHeavySince = null; return; }
            if (othersHeavySince == null) othersHeavySince = now;
            if ((now - othersHeavySince.Value).TotalSeconds < 15 || (now - othersNotified).TotalMinutes < 10) return;
            othersNotified = now;
            var what = orx > Cfg.GuardRxMbps ? string.Format("downloading at ~{0:0} Mbps", orx) : string.Format("uploading at ~{0:0} Mbps", otx);
            Log.Write("GAME", "Another device on your network is " + what + " during " + CurrentGame);
            Note("others", "Another device is " + what, "Something else on your network (not this PC) is using the internet heavily. That can cause lag in " + CurrentGame + ".", ToolTipIcon.Warning, 10);
        }
        /// "up 4 d 21 h · internet connected · other devices ↓ 12 / ↑ 1 Mbps"; "" when the router isn't readable.
        public string RouterStatusText()
        {
            if (!Cfg.RouterWatch) return "not watched (turned off in Settings)";
            if (ReadOnly) return "not read in monitor-only mode";
            if (!Router.Tried) return "checking…";
            if (!Router.Available) return RouterLost ? "not readable right now (the router stopped answering UPnP)" : "not readable (the router doesn't answer UPnP; it may be turned off in the router)";
            var parts = new List<string>();
            parts.Add(Router.WanStatus == "Connected" ? "internet connected" : "internet " + (Router.WanStatus == "" ? "status unknown" : Router.WanStatus.ToLowerInvariant()));
            if (Router.UptimeSec > 0) parts.Add("up " + Span(Router.UptimeSec));
            if (OthersRxMbps >= 0) parts.Add(string.Format("other devices ↓ {0:0.#} / ↑ {1:0.#} Mbps", OthersRxMbps, OthersTxMbps));
            return string.Join(" · ", parts);
        }
        static string Span(long s) { var t = TimeSpan.FromSeconds(s); return t.TotalDays >= 1 ? string.Format("{0} d {1} h", (int)t.TotalDays, t.Hours) : t.TotalHours >= 1 ? string.Format("{0} h {1} min", (int)t.TotalHours, t.Minutes) : string.Format("{0} min", Math.Max(1, (int)t.TotalMinutes)); }

        // ---------- what the router advertises
        /// The connected access point's beacon data (null when not connected or not in Windows' list).
        public BeaconInfo CurrentBeacon { get { var c = Conn; return c.Connected && c.Ap != null ? c.Ap.Beacon : null; } }
        /// The voice queue requires admission control: game traffic tagged for it would be pushed down, so tag the video queue.
        public bool VoiceAdmission { get { var b = CurrentBeacon; return b != null && b.Wmm && b.VoAcm; } }
        /// "Wi-Fi 7 · 80 MHz · 62% busy (3 devices) · WPA2/WPA3 mixed"
        public string RouterRadioSummary()
        {
            var b = CurrentBeacon; if (b == null) return "—";
            var p = new List<string> { b.GenName, b.Width + " MHz" };
            if (b.LoadPct >= 0) p.Add(b.LoadPct + "% busy" + (b.Stations >= 0 ? " (" + b.Stations + (b.Stations == 1 ? " device)" : " devices)") : ""));
            p.Add(b.Security);
            return string.Join(" · ", p);
        }
        /// Other networks around a channel (from Windows' last scan): same band, close enough to share airtime.
        int NeighboursAround(string band, int channel, int width, string ownSsid)
        {
            var mine = Conn.Bssid ?? "";
            return Wlan.GetBssList().Count(x => x.Band == band && x.Ssid != ownSsid && !SameRadio(x.Bssid, mine) && SameBlock(band, x.Channel, channel, width));
        }
        /// Two channels share airtime: on 2.4 GHz within 4 channel numbers; on 5 and 6 GHz inside the same block of `width` MHz
        /// (20 MHz = 4 channel numbers; 5 GHz blocks count from channel 36, 6 GHz from channel 1).
        public static bool SameBlock(string band, int a, int b, int width)
        {
            if (band == "2.4") return Math.Abs(a - b) <= 4;
            if (band == "5" && width >= 160)
            {
                Func<int, int> blk = ch => ch >= 36 && ch <= 64 ? 0 : ch >= 100 && ch <= 128 ? 1 : ch >= 149 && ch <= 177 ? 2 : 100 + (ch - 36) / 16;
                return blk(a) == blk(b);
            }
            int span = Math.Max(4, width / 5), origin = band == "6" ? 1 : 36;
            if (a < origin || b < origin) return a == b;
            return (a - origin) / span == (b - origin) / span;
        }
        /// The same router radio's other networks (a guest or hotspot network): BSSIDs equal but for the locally-administered
        /// bit and the last byte. They're the router's own load, not neighbours.
        public static bool SameRadio(string x, string y)
        {
            if (string.IsNullOrEmpty(x) || string.IsNullOrEmpty(y) || x.Length != 17 || y.Length != 17) return false;
            int a, b; if (!int.TryParse(x.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out a) || !int.TryParse(y.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out b)) return false;
            return (a & ~0x02) == (b & ~0x02) && string.Equals(x.Substring(3, 11), y.Substring(3, 11), StringComparison.OrdinalIgnoreCase);
        }
        /// The router report card: what its beacons advertise, graded, with what to change (marked when ISP gateways lock it).
        public List<string[]> RouterCard()
        {
            var r = new List<string[]>(); var c = Conn; var b = CurrentBeacon;
            Action<string, string, string> R = (g, k, v) => r.Add(new[] { g, k, v });
            if (b == null)
            {
                R("INFO", "Router radio", c.Connected ? "Windows hasn't kept this access point's details yet; run the checkup again in a minute" : "not connected");
                if (c.Connected) { int n0 = NeighboursAround(c.Band, c.Channel, 20, c.Ssid); R(n0 >= 10 ? "WARN" : n0 >= 5 ? "INFO" : "OK", "Neighbours", n0 + " other networks around channel " + c.Channel + " in the last scan"); }
                return r;
            }
            R(c.Band == "5" && b.Width < 80 ? "WARN" : "OK", "Router radio", b.GenName + " on " + c.Band + " GHz channel " + c.Channel + ", " + b.Width + " MHz wide" +
                (c.Band == "5" && b.Width < 80 ? ". 80 MHz roughly doubles the link speed; set it in the router if it lets you" : ""));
            if (b.LoadPct >= 0)
                R(b.LoadPct >= 70 ? "WARN" : b.LoadPct >= 50 ? "INFO" : "OK", "Channel load", b.LoadPct + "% of airtime in use, " + (b.Stations >= 0 ? b.Stations + " devices on this radio" : "device count not given") +
                    (b.LoadPct >= 50 ? ". A quieter channel would help, if the router lets you choose one (ISP gateways often don't)" : ""));
            else R("INFO", "Channel load", "this router doesn't advertise it");
            int n = NeighboursAround(c.Band, c.Channel, b.Width, c.Ssid);
            R(n >= 10 ? "WARN" : n >= 5 ? "INFO" : "OK", "Neighbours", n + " other networks around channel " + c.Channel + " in the last scan" + (n >= 10 ? ": a crowded channel" : ""));
            var sec = b.Security;
            R(sec.StartsWith("open") || sec.Contains("obsolete") ? "WARN" : sec == "WPA2" ? "INFO" : "OK", "Security", sec +
                (sec == "WPA2" ? ". WPA3 is stronger, and 6 GHz requires it" : sec.StartsWith("open") ? ". Anyone nearby can join and read unencrypted traffic" : "") +
                (b.Pmf != "" ? "; protected management frames " + b.Pmf : ""));
            R("INFO", "Roaming help", "802.11k " + (b.K ? "on" : "off") + ", 802.11v " + (b.V ? "on" : "off") + ", 802.11r " + (b.R ? "on" : "off") +
                (b.V ? ". With 802.11v the router can steer devices between bands; the app's band lock keeps this PC put" : ""));
            if (b.Gen >= 6) R(b.ColorDisabled ? "INFO" : "OK", "Wi-Fi 6 BSS color", b.ColorDisabled ? "turned off. It helps in crowded areas; most routers manage it themselves" : "color " + b.Color);
            if (!b.Wmm) R("WARN", "Game priority", "the router doesn't advertise WMM, so it ignores traffic priority");
            else if (b.VoAcm) R("WARN", "Game priority", "the router requires admission control for the voice queue, so the app tags new game traffic for the video queue instead");
            else R("OK", "Game priority", string.Format("voice queue uses standard settings (AIFSN {0}, contention window {1}–{2}), so tagged game traffic goes first", b.VoAifsn, b.VoCwMin, b.VoCwMax));
            int cg = LinkRate.CardGen(Wlan.Description);
            if (b.Gen >= 7) R("INFO", "Wi-Fi 7", "multi-link " + (b.Mlo ? "on" : "off") + (cg == 7 ? "" : cg > 0 ? "; this card is Wi-Fi " + cg + ", so it can't use Wi-Fi 7 features" : "; Wi-Fi 7 features need a Wi-Fi 7 card"));
            return r;
        }

        /// The router moved its radio to another channel without radar being the reason (same access point, new channel).
        void RecordChannelMove(string band, int from, int to, bool dropped)
        {
            lock (StLock) { St.Incidents.Add(new IncidentRec { Time = DateTime.UtcNow, Kind = "chmove", Title = "Router changed channel", Key = band + "|" + from, Detail = from + " → " + to }); if (St.Incidents.Count > 600) St.Incidents.RemoveRange(0, St.Incidents.Count - 500); }
            var b = CurrentBeacon; int width = b != null ? b.Width : 20, n = NeighboursAround(band, to, width, Conn.Ssid); bool bad = !ChannelOk(band, to);
            Log.Write("CONN", "The router moved its " + band + " GHz radio from channel " + from + " to " + to + (dropped ? ", which dropped the connection" : "") +
                (bad ? "; that channel is on the avoid list" + (MayAct ? ", so the app moves off it" : PausedOnly ? ", but actions are paused, so the app won't move off it until they resume" : ", but automatic fixes are off, so the app won't move off it") : n >= 10 ? "; " + n + " other networks are around that channel" : ""));
            if (bad) nudge.Set();   // the placement check acts on its next pass
            else if (n >= 10 || (b != null && b.LoadPct >= 70))
                Note("chbusy", "Router moved to a busy channel", "Your router moved its " + band + " GHz radio to channel " + to + (n >= 10 ? ", where " + n + " other networks are" : "") +
                    (b != null && b.LoadPct >= 70 ? " (" + b.LoadPct + "% busy)" : "") + ". If the router lets you pick its channel, a quieter one would help.", ToolTipIcon.Info, 24 * 60);
        }

        // ---------- link health: Windows' retry counters, and what the link rate means
        public bool LinkStatsSupported; public volatile string LinkExplain = "", LinkExplainShort = "";
        readonly List<Tuple<DateTime, double, long>> linkHist = new List<Tuple<DateTime, double, long>>();   // time, retry %, frames sent
        WlanClient.LinkCounters lastLc; DateTime lastLcAt = DateTime.MinValue, linkMoveTried = DateTime.MinValue; int cardGen = -1; string cardGenFor;
        readonly List<Tuple<DateTime, bool>> slowSamples = new List<Tuple<DateTime, bool>>();   // with traffic flowing: was the rate far below its top?
        const int MoveMinFrames = 50;   // a 5-second sample counts toward a move only with real traffic
        /// The same maker's access points (the router or its mesh, not an extender): the same OUI, or, where either BSSID is
        /// locally administered (mesh systems derive them by changing the first octet), the same next two octets.
        public static bool SameMaker(string a, string b)
        {
            if (string.Equals(Oui(a), Oui(b), StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                var p = a.Split(':'); var q = b.Split(':');
                bool la = (Convert.ToByte(p[0], 16) & 2) != 0 || (Convert.ToByte(q[0], 16) & 2) != 0;
                return la && string.Equals(p[1], q[1], StringComparison.OrdinalIgnoreCase) && string.Equals(p[2], q[2], StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
        string linkLeftBssid = ""; DateTime linkLeftAt = DateTime.MinValue;   // the access point a poor-link move left (not moved back to for 3 h)
        void LinkTick(ConnInfo c, DateTime now)
        {
            if (!c.Connected) { lastLc = null; LinkExplain = LinkExplainShort = ""; return; }
            var lc = Wlan.GetLinkCounters();
            if (lc != null)
            {
                if (lc.Tx > 0) LinkStatsSupported = true;
                bool carry = false;
                if (lastLc != null && lc.Phy == lastLc.Phy && lc.Tx >= lastLc.Tx && lc.Retry >= lastLc.Retry)   // the same PHY's counters, not across a band change
                {
                    long dTx = lc.Tx - lastLc.Tx, dRetry = lc.Retry - lastLc.Retry;
                    if (dTx >= 20) lock (linkHist) { linkHist.Add(Tuple.Create(now, Math.Min(100.0, 100.0 * dRetry / dTx), dTx)); linkHist.RemoveAll(x => (now - x.Item1).TotalMinutes > 10); }
                    else carry = (now - lastLcAt).TotalSeconds < 60;   // too few frames yet: they count toward the next sample
                    var ses = session; if (!carry && ses != null && dTx > 0) lock (ses) { ses.Frames += dTx; ses.Retries += Math.Min(dRetry, dTx); }
                }
                if (!carry) { lastLc = lc; lastLcAt = now; }
            }
            var desc = Wlan.Description; if (desc != cardGenFor) { cardGenFor = desc; cardGen = LinkRate.CardGen(desc); }   // follows a card change (USB fallback)
            var ap = c.Ap == null ? null : c.Ap.Beacon;
            int streams = LinkRate.CardStreams(desc);   // 0: unknown (a USB adapter, an unlisted model)
            string sf; LinkExplain = LinkRate.Explain(c.RxMbps, ap, streams, cardGen, out sf); LinkExplainShort = sf;
            // a rate stuck far below the top for the router's width with a strong signal, while traffic flows
            // only where the top rate is known to apply: an Intel card whose stream count is known, on 5 or 6 GHz (its driver keeps 2.4 GHz at 20 MHz)
            int maxW = LinkRate.CardMaxWidth(desc), useW = ap == null ? 0 : Math.Min(ap.Width, maxW > 0 ? maxW : ap.Width);   // an 80 MHz card on a 160 MHz router: 80
            double top = ap == null || c.Band == "2.4" || !Adapter.IsIntel || streams == 0 || maxW == 0 ? 0 : LinkRate.TopRate(ap.Gen, useW, streams, cardGen);
            if (top > 0 && RxMbps + TxMbps >= 5)   // idle links report low rates: only with real traffic
            {
                // a low modulation, or a channel a quarter as wide or less; one step narrower is the router sharing a busy 160 MHz channel
                var fit = LinkRate.Match(c.RxMbps, ap.Gen, useW, streams, cardGen);
                if (fit != null)   // a rate that matches no table entry says nothing either way
                {
                    bool poor = fit.Mcs <= 5 || fit.Width * 4 <= useW;
                    slowSamples.Add(Tuple.Create(now, c.Rssi >= -60 && c.RxMbps < top * 0.4 && poor));
                }
                slowSamples.RemoveAll(x => (now - x.Item1).TotalMinutes > 3);
            }
            LinkQualityCheck(c, now);
        }
        public List<Tuple<DateTime, double>> LinkRecent(int secs) { var since = DateTime.Now.AddSeconds(-secs); lock (linkHist) return linkHist.Where(x => x.Item1 >= since).Select(x => Tuple.Create(x.Item1, x.Item2)).ToList(); }
        /// Share of frames that needed a retry over the last `secs` seconds, weighted by frames (-1 = no data).
        public double RetryPct(int secs)
        {
            var since = DateTime.Now.AddSeconds(-secs); List<Tuple<DateTime, double, long>> l; lock (linkHist) l = linkHist.Where(x => x.Item1 >= since).ToList();
            long f = l.Sum(x => x.Item3); return f == 0 ? -1 : l.Sum(x => x.Item2 * x.Item3) / f;
        }
        /// A minute of heavy retries with another of the router's (or the mesh's) access points in range on the same band:
        /// move there. Never during a game, and at most every 30 minutes.
        void LinkQualityCheck(ConnInfo c, DateTime now)
        {
            if (!Cfg.AutoActions || !CanAct || Paused || InGame || ActionBusy || WiredName != null || !IsHome(c.Ssid) || (now - linkMoveTried).TotalMinutes < 30) return;
            List<Tuple<DateTime, double, long>> recent; lock (linkHist) recent = linkHist.Where(x => (now - x.Item1).TotalSeconds <= 75 && x.Item3 >= MoveMinFrames).ToList();
            bool retries = recent.Count >= 8 && recent.All(x => x.Item2 >= 35);
            var slow = slowSamples.Where(x => (now - x.Item1).TotalSeconds <= 120).ToList();
            bool stuckSlow = slow.Count >= 12 && slow.All(x => x.Item2) && (slow.Last().Item1 - slow.First().Item1).TotalSeconds >= 110;
            if (!retries && !stuckSlow) return;
            linkMoveTried = now; slowSamples.Clear();
            double avg = retries ? recent.Average(x => x.Item2) : 0;
            string why = retries ? string.Format("{0:0}% of frames needed a retry for over a minute", avg) : string.Format("the link stayed at {0} Mbps, far below this channel's top rate, for 2 minutes despite a strong signal", c.RxMbps);
            var profile = ProfileFor(c.Ssid);
            RunAction("Moving off a poor link", () =>
            {
                // background scanning is off in low-latency mode, so the list may be minutes old: one scan first (never in a game)
                if (InGame) return;
                Wlan.Scan(); Thread.Sleep(4000);
                if (InGame || StopForPause("moving off a poor link")) return;
                var list = Wlan.GetBssList(); var self = list.FirstOrDefault(x => x.Bssid == c.Bssid);
                int cur = self != null && self.AgeSeconds < 30 ? self.Rssi : c.Rssi;   // the same scan's reading for both, where there is one
                var cand = list.Where(x => x.Ssid == c.Ssid && x.Bssid != c.Bssid && x.Band == c.Band && SameMaker(x.Bssid, c.Bssid) && !IsAvoidBssid(x.Bssid) && ChannelOk(x.Band, x.Channel) && !IsQuarantined(x.Band + "|" + x.Channel) && x.AgeSeconds < 30
                                     && (x.Rssi >= cur + 6 || (x.Channel != c.Channel && x.Rssi >= cur))   // a mesh node on the same busy channel isn't better
                                     && !(x.Bssid == linkLeftBssid && (DateTime.Now - linkLeftAt).TotalHours < 3))
                               .OrderByDescending(x => x.Rssi).FirstOrDefault();
                if (cand == null) { Log.Write("CONN", "Link quality: " + why + " on " + Describe(c) + ", and no better access point is in range, so staying put. A busy or noisy channel is the usual cause."); return; }
                linkLeftBssid = c.Bssid; linkLeftAt = DateTime.Now;
                var rc = Wlan.Connect(profile, new[] { cand.Bssid }); Log.Write("ACTION", "Link quality: " + why + "; moving to " + Describe(cand) + " (rc=" + rc + ")");
            });
        }

        // ---------- 6 GHz re-test (roadmap item 12): a quieter band, tried while nobody's using the PC
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO p);
        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        /// Minutes since the last keyboard or mouse input in this session (0 when unknown, which counts as "in use").
        static double IdleMinutes() { var l = new LASTINPUTINFO { cbSize = 8 }; return GetLastInputInfo(ref l) ? unchecked((uint)Environment.TickCount - l.dwTime) / 60000.0 : 0; }
        DateTime lastSixCheck = DateTime.MinValue; volatile string sixRevertTo;   // a band to go back to once a game that started mid-test closes
        volatile string sixRevertPending; int sixOver, sixRevertTries, sixLeaveTries; DateTime sixOverFrom;   // the trial failed when it couldn't act (a game, actions paused): the reason, acted on later
        volatile bool sixLeavePending, sixLeaveUrgent;   // 6 GHz is blocked but the PC is still on it: move off when actions allow (a crash: even in a game)
        bool MayAct { get { return Cfg.AutoActions && CanAct && !Paused; } }
        int SixDays { get { return Math.Max(7, Math.Min(90, Cfg.SixRetestDays)); } }
        /// Whether a re-test can apply here: band locking, a 6 GHz-capable card, and 6 GHz not already the first choice.
        public bool SixRetestApplies(out string why)
        {
            why = "";
            if (!Adapter.CanLockBands || !Adapter.Supports6 || !BandAvailable("6")) { why = "this adapter or driver can't switch to 6 GHz"; return false; }
            bool trial; lock (StLock) trial = St.SixProbationUntil > DateTime.UtcNow;
            if (Cfg.BandOrder.FirstOrDefault() == "6" && !trial) { why = "6 GHz is already the first choice"; return false; }
            return true;
        }
        /// Once a minute: the trial watch, then a due re-test when the PC is idle (no game, no input for 15 minutes, little traffic).
        void SixTick(ConnInfo c, DateTime now)
        {
            if ((now - lastSixCheck).TotalSeconds < 60) return; lastSixCheck = now;
            if (sixLeavePending && MayAct && !ActionBusy && downSince == null && (!InGame || sixLeaveUrgent))
            {
                if (Profiles.BandOf(St.CurrentMode) != "6") sixLeavePending = false;
                else
                {
                    var to = PreferredBand(); sixLeavePending = false;
                    if (!RunAction("Leaving 6 GHz", () =>
                        {
                            bool off6 = ApplyMode(to, "6 GHz is blocked after its trial", true) && Profiles.BandOf(St.CurrentMode) != "6";
                            if (off6) sixLeaveTries = 0;
                            else if (++sixLeaveTries < 5) sixLeavePending = true;   // again in a minute (another band if this one is now blocked)
                            else { sixLeaveTries = 0; Log.Write("CONN", "Couldn't leave 6 GHz after its trial; the preferred-band check tries again later"); }
                        })) sixLeavePending = true;
                }
                return;
            }
            var back = sixRevertTo;
            if (back != null && !InGame && !ActionBusy && MayAct && downSince == null)   // not during an outage: a failed switch would block the band it's going back to
            {
                sixRevertTo = null;
                if (Profiles.BandOf(St.CurrentMode) == "6" && !RunAction("Leaving 6 GHz", () =>
                    {
                        if (ApplyMode(back, "6 GHz re-test finished: going back", false)) sixRevertTries = 0;
                        else if (++sixRevertTries < 5) sixRevertTo = back;   // again in a minute
                        else { sixRevertTries = 0; Log.Write("CONN", "Couldn't switch back from 6 GHz after the re-test; the preferred-band check tries again later"); }
                    })) sixRevertTo = back;   // unless the preferred-band check already did; busy: next minute
                return;
            }
            SixProbation(c, now);
            string why;
            if (!Cfg.SixRetest || !SixRetestApplies(out why)) return;
            DateTime next, trial; lock (StLock) { next = St.NextSixRetest; trial = St.SixProbationUntil; }
            bool due = next != DateTime.MinValue && DateTime.UtcNow >= next && trial <= DateTime.UtcNow;
            var usual = UsableBands.FirstOrDefault(b => b != "6");   // what 6 GHz competes with (not a fallback band it's on for now)
            string lasting = ReadOnly ? "because the app is in monitor-only mode" : !IsAdmin ? "because the app isn't running as administrator" : !Cfg.AutoActions ? "because automatic fixes are off in Settings" : WiredName != null ? "because Ethernet carries the traffic, so Wi-Fi can't be measured" : Metered ? "because the connection is metered" : null;
            string passing = Paused ? "while actions are paused" : InGame ? "until " + CurrentGame + " closes" : !c.Connected || !IsHome(c.Ssid) ? "until the PC is on the home network's Wi-Fi" : downSince != null ? "until the connection is back"
                           : usual != null && c.Band != "6" && c.Band != usual ? "until the PC is back on " + usual + " GHz (it's on " + c.Band + " GHz for now)" : null;
            if (lasting != null) { if (due) SixWait(lasting); return; }
            if (passing != null) { if (due) SixWaiting(passing); return; }
            if (!CanAct || ActionBusy) return;
            if (trial > DateTime.UtcNow) return;   // a trial is running
            if (next == DateTime.MinValue) { lock (StLock) St.NextSixRetest = DateTime.UtcNow.AddDays(1); Save(); return; }   // never on the first day
            if (DateTime.UtcNow < next) { sixWaitWhy = null; return; }
            double sleepMin = IdleSleepMinutes(), needIdle = sleepMin <= 0 ? 15 : Math.Min(15, sleepMin - 3);   // start before Windows' idle sleep does
            if (needIdle < 2) { SixWait(string.Format("because Windows puts the PC to sleep after {0:0} minutes idle, too soon to start a 6-minute test (Try 6 GHz in the tray menu runs it now)", sleepMin)); return; }
            if (IdleMinutes() < needIdle) { SixWaiting(string.Format("until you've been away from the PC for {0:0} minutes", needIdle)); return; }
            if (!QuietTraffic()) { SixWaiting("until this PC's network traffic has been quiet for 10 minutes"); return; }
            if (wakeAt != null || DateTime.Now < resumeGrace || DateTime.Now < wakeSettleUntil || (DateTime.Now - resumedAt).TotalMinutes < 15) { SixWaiting("until 15 minutes after the PC woke"); return; }
            var probe = sixProbe;
            if (probe == null || (DateTime.Now - probe.Item1).TotalSeconds > 90)
            {
                if (!sixProbing) { sixProbing = true; ThreadPool.QueueUserWorkItem(_ => { try { sixProbe = Tuple.Create(DateTime.Now, InUseReason(), RouterHas6()); } catch { } finally { sixProbing = false; } }); }
                return;   // next minute, with the answer
            }
            if (probe.Item2 != null) { SixWait("because " + probe.Item2); return; }   // a video, a call or a presentation: someone's using it
            sixWaitWhy = null;
            if (!probe.Item3) { Done6(false, "skipped: the router doesn't advertise a 6 GHz radio", "scheduled"); return; }
            RunAction("Testing 6 GHz", () => SixRetest("scheduled"));
        }
        /// The router advertises a 6 GHz radio (its 5 GHz beacon lists it as co-located), or the app has used it before.
        bool RouterHas6()
        {
            var b = CurrentBeacon; if (b != null && b.Colocated6) return true;   // its 5 GHz beacon lists its own 6 GHz radio (Reduced Neighbor Report)
            var home = CurrentHome ?? "";
            if (Wlan.GetBssList().Any(x => x.Ssid == home && x.Band == "6")) return true;
            lock (StLock) if (St.Router6Bssids.ContainsKey(home) || (home == Cfg.HomeSsid && !string.IsNullOrEmpty(St.Router6Bssid))) return true;
            List<int> ch; return ColocatedChannels().TryGetValue("6", out ch) && ch.Count > 0;
        }
        /// From the tray menu (the caller holds the action lock).
        public string SixRetestNow()
        {
            string why; if (!SixRetestApplies(out why)) return "6 GHz re-test not run: " + why + ".";
            DateTime trial; lock (StLock) trial = St.SixProbationUntil;
            if (trial > DateTime.UtcNow) return "6 GHz is on trial until " + trial.ToLocalTime().ToString("MMM d HH:mm") + "; try again after that.";
            if (InGame) return "Close " + CurrentGame + " first: the test switches bands twice.";
            var c = Conn;
            if (WiredName != null) return "6 GHz re-test not run: Ethernet carries the traffic right now, so Wi-Fi can't be measured.";
            if (!c.Connected || !IsHome(c.Ssid)) return "6 GHz re-test not run: connect to your home network's Wi-Fi first.";
            if (!RouterHas6()) return "6 GHz re-test not run: the router doesn't advertise a 6 GHz radio.";
            return SixRetest("manual");
        }
        // ---- what "idle" means for a test that drops Wi-Fi twice
        readonly List<Tuple<DateTime, double>> trafficHist = new List<Tuple<DateTime, double>>();   // this PC's Mbps per tick, 10 minutes
        void TrafficSample(DateTime now) { lock (trafficHist) { trafficHist.Add(Tuple.Create(now, RxMbps + TxMbps)); trafficHist.RemoveAll(x => (now - x.Item1).TotalMinutes > 10); } }
        /// 9+ of the last 10 minutes recorded, never above 5 Mbps and under 1 Mbps on average (a video or download isn't idle).
        bool QuietTraffic()
        {
            List<Tuple<DateTime, double>> l; lock (trafficHist) l = trafficHist.ToList();
            return l.Count > 0 && (DateTime.Now - l[0].Item1).TotalMinutes >= 9 && l.All(x => x.Item2 < 5) && l.Average(x => x.Item2) < 1;
        }
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        const uint EsContinuous = 0x80000000, EsSystemRequired = 0x1;
        volatile List<string> sixSteps; volatile bool sixSeenAny, sixSeenRouter; int sixSeenRssi, sixSeenChannel;   // the running re-test's report
        /// A step of the running 6 GHz re-test, for its report (nothing outside a re-test).
        void Step6(string s) { var t = sixSteps; if (t != null) lock (t) t.Add(s); }
        /// The share of frames resent, as the graph's top strip shows it (-1: no counters from this card).
        static string RetryText(double pct) { return pct < 0 ? "" : string.Format("; {0:0}% of Wi-Fi frames resent", pct); }
        static string Summ(List<LatStats> r) { return string.Format("router {0:0} ms typical, {1:0} ms in the worst 5%; internet {2:0} / {3:0} ms; {4} stall{5}; {6:0.#}% of pings lost", r[0].P50, r[0].P95, r[1].P50, r[1].P95, r[0].Stalls, r[0].Stalls == 1 ? "" : "s", Math.Max(r[0].LossPct, r[1].LossPct)); }
        /// Why 6 GHz couldn't be used, from what the scans heard.
        string SixHint()
        {
            if (!sixSeenAny) return "Likely cause: the card didn't hear any 6 GHz network, not even a neighbour's. 6 GHz carries less far than 5 GHz, especially through walls or from inside a PC case, or the router's 6 GHz radio is off.";
            if (!sixSeenRouter) return "Likely cause: other 6 GHz networks showed up but your router's didn't. Its 6 GHz radio may be off, hidden, or too weak where the PC is.";
            return string.Format("The card heard your router's 6 GHz network (ch {0}, {1} dBm) but couldn't use it{2}.", sixSeenChannel, sixSeenRssi, sixSeenRssi < -75 ? "; the signal is weak there" : "");
        }
        volatile Tuple<DateTime, string, bool> sixProbe; volatile bool sixProbing;   // in use (why), router has 6 GHz: read off the tick thread
        volatile string sixWaitWhy; DateTime sixWaitAt = DateTime.MinValue; string sixWaitLogged = ""; DateTime sixWaitLoggedAt = DateTime.MinValue;   // why a due re-test hasn't run
        /// A normal wait (for the user to step away, for quiet): shown in the status, not logged.
        void SixWaiting(string why) { sixWaitWhy = why; sixWaitAt = DateTime.Now; }
        /// A wait that could last: shown, and logged once a day per reason.
        void SixWait(string why)
        {
            SixWaiting(why);
            if (why == sixWaitLogged && (DateTime.Now - sixWaitLoggedAt).TotalHours < 24) return;   // once a day per reason
            sixWaitLogged = why; sixWaitLoggedAt = DateTime.Now;
            Log.Write("CONN", "6 GHz re-test is due but waiting " + why);
        }
        /// Why the PC looks in use although nobody touched it: a program keeping the screen on (a video, a presentation) or the
        /// PC awake, or a microphone or camera in use (a call). Null when nothing is. Drivers' standing requests ("Legacy Kernel
        /// Caller", an audio stream a driver keeps open while Discord or a music app sits in the tray) don't count: they never end.
        /// From `powercfg /requests` (the app runs as administrator); its section names and "[PROCESS]" tags aren't translated.
        static string InUseReason()
        {
            string o;
            if (Exe.Run("powercfg.exe", "/requests", 10000, out o) == 0)
            {
                string section = "";
                foreach (var raw in (o ?? "").Split('\n'))
                {
                    var l = raw.Trim(); if (l == "") continue;
                    if (Regex.IsMatch(l, @"^[A-Z]+:$")) { section = l; continue; }
                    if (!l.StartsWith("[")) continue;
                    if (section == "DISPLAY:" || section == "AWAYMODE:" || (section == "SYSTEM:" && l.StartsWith("[PROCESS]")))
                    {
                        var who = l.StartsWith("[PROCESS]") ? Path.GetFileName(l.Substring(9).Trim()) : l;
                        return (section == "DISPLAY:" ? "a program is keeping the screen on: " : "a program is keeping the PC awake: ") + who;
                    }
                }
            }
            if (CapabilityInUse("microphone")) return "a microphone is in use (a call?)";
            if (CapabilityInUse("webcam")) return "a camera is in use";
            return null;
        }
        /// Windows' privacy records: an app that started using the microphone or camera and hasn't stopped (LastUsedTimeStop 0).
        static bool CapabilityInUse(string cap)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + cap))
                {
                    if (k == null) return false;
                    Func<Microsoft.Win32.RegistryKey, bool> busy = null;
                    busy = key =>
                    {
                        foreach (var n in key.GetSubKeyNames())
                            using (var s = key.OpenSubKey(n))
                            {
                                if (s == null) continue;
                                var start = s.GetValue("LastUsedTimeStart"); var stop = s.GetValue("LastUsedTimeStop");
                                if (start is long && (long)start > 0 && stop is long && (long)stop == 0)
                                {
                                    // an app that crashed mid-call never closes its record: a desktop program counts while it runs (a day
                                    // at most, so an overnight voice channel still counts); a Store app can't be checked, so 4 hours
                                    DateTime since; try { since = DateTime.FromFileTimeUtc((long)start); } catch { continue; }
                                    double hours = (DateTime.UtcNow - since).TotalHours;
                                    if (key.Name.EndsWith("NonPackaged"))
                                    {
                                        var exe = Path.GetFileNameWithoutExtension(n.Replace('#', '\\'));
                                        var ps = System.Diagnostics.Process.GetProcessesByName(exe); bool running = ps.Length > 0; foreach (var p in ps) p.Dispose();
                                        if (!running || hours > 24) continue;
                                    }
                                    else if (hours > 4) continue;
                                    return true;
                                }
                                if (n == "NonPackaged" && busy(s)) return true;
                            }
                        return false;
                    };
                    return busy(k);
                }
            }
            catch { return false; }
        }
        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
        /// Minutes until Windows sleeps or hibernates an idle PC on the power source in use (0: never, or unknown).
        public static double IdleSleepMinutes()
        {
            try
            {
                IntPtr p; if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0 || p == IntPtr.Zero) return 0;
                Guid scheme; try { scheme = (Guid)Marshal.PtrToStructure(p, typeof(Guid)); } finally { LocalFree(p); }
                var sub = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20");   // sleep
                bool dc = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Offline;
                double best = 0;
                foreach (var g in new[] { "29f6c1db-86da-48c5-9fdb-f2b67b1f44da", "9d7815a6-7ee4-497e-8888-515a05f02364" })   // sleep after, hibernate after
                {
                    var s = new Guid(g); uint v;
                    uint rc = dc ? PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref s, out v) : PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref s, out v);
                    if (rc == 0 && v > 0 && v < uint.MaxValue) best = best == 0 ? v / 60.0 : Math.Min(best, v / 60.0);
                }
                return best;
            }
            catch { return 0; }
        }
        /// The band test's score (lower is better) with stalls counted per 2 minutes, so runs of different length compare.
        static double SixScore(List<LatStats> r, double minutes) { return r[0].P95 + 0.5 * r[1].P95 + 50 * (r[0].LossPct + r[1].LossPct) + 15 * r[0].Stalls * 2 / minutes; }
        /// The test keeps the PC awake while it runs; a sleep it couldn't prevent (lid, power button) ends it.
        string SixRetest(string trigger)
        {
            DateTime before; lock (StLock) if (!St.ModeFailedUntil.TryGetValue("6", out before)) before = DateTime.MinValue;
            SetThreadExecutionState(EsContinuous | EsSystemRequired);
            sixSteps = new List<string>(); sixSeenAny = sixSeenRouter = false;
            try { return SixRetestCore(trigger, DateTime.Now); }
            finally
            {
                sixSteps = null;
                SetThreadExecutionState(EsContinuous);
                lock (StLock)   // 6 GHz wasn't kept: an earlier block (a failed trial) still stands
                    if (before > DateTime.UtcNow && St.SixProbationUntil <= DateTime.UtcNow) { DateTime cur; if (!St.ModeFailedUntil.TryGetValue("6", out cur) || cur < before) St.ModeFailedUntil["6"] = before; }
            }
        }
        /// Measure the current band for 2 minutes, switch to 6 GHz (verified, rolled back on failure), measure 3 minutes, and
        /// keep 6 GHz only if it's clearly better: a 20% better score, no more stalls per minute, no extra loss, no driver crash.
        string SixRetestCore(string trigger, DateTime started)
        {
            var startMode = string.IsNullOrEmpty(St.CurrentMode) ? PreferredBand() : St.CurrentMode; var startBand = Profiles.BandOf(startMode);
            if (startBand == "6") return Done6(false, "already on 6 GHz", trigger);
            Log.Write("ACTION", "6 GHz re-test (" + trigger + "): measuring " + startBand + " GHz first");
            SetProgress("measuring " + startBand + " GHz (step 1 of 4)", 370);
            var a = Tests.MeasureMany(new[] { Adapter.Gateway(), Cfg.InternetTarget }, 120, 250, Cfg.StallMs);
            double retryA = RetryPct(115); Step6(startBand + " GHz for 2 minutes: " + Summ(a) + RetryText(retryA));
            if (a[1].LossPct >= 50 || a[1].LossPct >= a[0].LossPct + 10)
            {
                bool isp = a[0].LossPct >= 99 || a[0].LossPct < 10 || a[1].LossPct >= a[0].LossPct + 10;   // the router answers (or never answers ping): the ISP
                return Done6(false, "stopped before switching: " + (isp ? "the internet connection was dropping" : "the Wi-Fi link was losing packets, to the router too,") + " during the " + startBand + " GHz measurement, so the bands couldn't be compared", trigger, true);
            }
            if (InGame || (trigger == "scheduled" && IdleMinutes() < 2)) return Done6(false, "stopped before switching: someone started using the PC", trigger, true);
            if (resumedAt > started) return Done6(false, "stopped before switching: the PC went to sleep during the test", trigger, true);
            if (trigger == "scheduled" && StopForPause("the 6 GHz re-test")) return Done6(false, "stopped before switching: automatic actions were turned off or paused", trigger, true);
            lock (StLock) St.ModeFailedUntil.Remove("6");   // a fresh look, even after an earlier failure
            SetProgress("switching to 6 GHz (step 2 of 4)", 250);
            var switchAt = DateTime.Now;
            if (!ApplyMode("6", "6 GHz re-test", false)) return Done6(false, "6 GHz didn't connect, or the router didn't answer on it; stayed on " + startBand + " GHz", trigger, false, SixHint());
            var on = Wlan.GetConnection();
            if (on.Band != "6") { if (!ApplyMode(startMode, "6 GHz re-test: the card didn't stay on 6 GHz", false)) sixRevertTo = startMode; return Done6(false, "the card fell back to " + on.Band + " GHz instead of staying on 6 GHz; " + (sixRevertTo != null ? "settings go back to " + startBand + " GHz shortly" : "stayed on " + startBand + " GHz"), trigger); }
            SetProgress("measuring 6 GHz (step 3 of 4)", 220);
            Thread.Sleep(10000);
            bool left6 = false, measuring = true;   // a hop to 5 GHz and back mid-measurement isn't a 6 GHz result
            var watch6 = new Thread(() => { while (measuring) { var w = Wlan.GetConnection(); if (!w.Connected || (w.Band != "6" && w.Band != "?")) left6 = true; Thread.Sleep(3000); } }) { IsBackground = true };
            watch6.Start();
            var b = Tests.MeasureMany(new[] { Adapter.Gateway(), Cfg.InternetTarget }, 180, 250, Cfg.StallMs);
            measuring = false; watch6.Join(5000);
            SetProgress("comparing, and switching back if 6 GHz isn't better (step 4 of 4)", 30);
            double retryB = RetryPct(175);   // the 6 GHz minutes only (counters from before the switch don't carry over)
            Step6("6 GHz for 3 minutes: " + Summ(b) + RetryText(retryB) + (left6 ? " (the card left 6 GHz during it)" : ""));
            if (retryA >= 0 && retryB >= 0) Step6(string.Format("Wi-Fi frames resent: {0:0}% on 6 GHz vs {1:0}% on {2} GHz{3}", retryB, retryA, startBand,
                retryB >= 15 && retryB >= retryA * 2 + 5 ? " (6 GHz's link needed many more resends: they arrive in the end, but cost airtime and cause hitches)" : ""));
            bool crashed = CrashAfter(switchAt), stayed = !left6 && Wlan.GetConnection().Band == "6";   // on 6 GHz all along
            if (resumedAt > started && !crashed)   // a sleep spoiled the measurement: go back and try another day
            {
                bool back = !InGame && ApplyMode(startMode, "6 GHz re-test stopped: the PC slept during it", false); if (!back) sixRevertTo = startMode;
                return Done6(false, "stopped: the PC went to sleep during the test; " + (back ? "back on " : "going back to ") + startBand + " GHz", trigger, true);
            }
            if (trigger == "scheduled" && StopForPause("the 6 GHz re-test"))   // an automatic test mustn't leave a change behind: undoing its switch is part of it
            {
                if (crashed) lock (StLock) St.ModeFailedUntil["6"] = DateTime.UtcNow.AddDays(SixDays);
                bool back = !InGame && ApplyMode(startMode, "6 GHz re-test stopped: automatic actions were turned off or paused", false); if (!back) sixRevertTo = startMode;
                return Done6(false, "stopped: automatic actions were turned off or paused during the test" + (crashed ? " (the driver had crashed on 6 GHz)" : "") + "; " + (back ? "back on " : "going back to ") + startBand + " GHz", trigger, !crashed);
            }
            double s0 = SixScore(a, 2), s6 = SixScore(b, 3), r0 = a[0].Stalls / 2.0, r6 = b[0].Stalls / 3.0;
            var detail = string.Format("{0} GHz: router p95 {1:0} ms, {2} stalls in 2 min, loss {3:0.#}% (score {4:0}) · 6 GHz: router p95 {5:0} ms, {6} stalls in 3 min, loss {7:0.#}% (score {8:0}){9}",
                startBand, a[0].P95, a[0].Stalls, a[0].LossPct, s0, b[0].P95, b[0].Stalls, b[0].LossPct, s6, crashed ? "; the driver crashed on 6 GHz" : "");
            if (!stayed) detail += "; the card left 6 GHz during the measurement";
            bool better = stayed && !crashed && r6 <= r0 && b[0].LossPct <= a[0].LossPct + 0.3 && b[1].LossPct <= a[1].LossPct + 0.5 && s6 <= s0 * 0.8;
            Log.Write("ACTION", "6 GHz re-test numbers: " + detail);
            var why6 = new List<string>();
            if (!stayed) why6.Add("the card left 6 GHz during the measurement");
            if (crashed) why6.Add("the driver crashed on 6 GHz");
            if (r6 > r0) why6.Add(string.Format("more stalls per minute on 6 GHz ({0:0.#} vs {1:0.#})", r6, r0));
            if (b[0].LossPct > a[0].LossPct + 0.3) why6.Add(string.Format("more lost pings to the router ({0:0.#}% vs {1:0.#}%)", b[0].LossPct, a[0].LossPct));
            if (b[1].LossPct > a[1].LossPct + 0.5) why6.Add(string.Format("more lost pings to the internet ({0:0.#}% vs {1:0.#}%)", b[1].LossPct, a[1].LossPct));
            if (s6 > s0 * 0.8) why6.Add(string.Format("not clearly better overall: score {0:0} vs {1:0} for {2} GHz (lower is better; 6 GHz needs at least 20% lower)", s6, s0, startBand));
            Step6(better ? string.Format("verdict: 6 GHz is clearly better (score {0:0} vs {1:0} for {2} GHz, with no more stalls or loss)", s6, s0, startBand) : "verdict: staying on " + startBand + " GHz because " + string.Join("; ", why6));
            if (!better)
            {
                if (crashed) lock (StLock) St.ModeFailedUntil["6"] = DateTime.UtcNow.AddDays(SixDays);
                if (InGame) { sixRevertTo = startMode; return Done6(false, "6 GHz wasn't clearly better; switching back to " + startBand + " GHz once " + CurrentGame + " closes", trigger); }
                if (!ApplyMode(startMode, "6 GHz re-test finished: staying on " + startBand + " GHz", false))
                { sixRevertTo = startMode; return Done6(false, "6 GHz wasn't clearly better, but switching back to " + startBand + " GHz didn't work yet; trying again in a minute", trigger); }
                return Done6(false, "stayed on " + startBand + " GHz: 6 GHz wasn't clearly better", trigger);
            }
            // the trial watch counts the monitor's one ping a second; the test pinged four times a second for 2 minutes
            lock (StLock)
            {
                if (St.SixProbationUntil <= DateTime.UtcNow) St.SixPrevOrder = Cfg.BandOrder.ToList();   // never over the order a running trial goes back to
                St.SixProbationUntil = DateTime.UtcNow.AddHours(24); St.SixBaselineStalls = a[0].Stalls / 8.0; St.SixTrialMinutes = 0; St.SixTrialOffMinutes = 0; St.SixTrialExtensions = 0;
            }
            var order = new List<string> { "6" }; order.AddRange(Cfg.BandOrder.Where(x => x != "6")); Cfg.BandOrder = order; Cfg.Save();
            Note("six", "Moved to 6 GHz", "It measured clearly better than " + startBand + " GHz. The app moves back by itself if 6 GHz starts stalling.", ToolTipIcon.Info, 0);
            return Done6(true, "moved to 6 GHz: it measured clearly better; on trial for a day", trigger);
        }
        string Done6(bool kept, string result, string trigger, bool soon = false, string hint = null)
        {
            var next = DateTime.UtcNow.AddDays(soon ? 1 : SixDays);
            lock (StLock) { St.LastSixRetest = DateTime.UtcNow; St.LastSixResult = result; St.NextSixRetest = next; }
            Save(); Log.Write("ACTION", "6 GHz re-test (" + trigger + "): " + result);
            var t = sixSteps; List<string> steps = null; if (t != null) lock (t) steps = t.ToList();
            if (steps != null) for (int i = 0; i < steps.Count; i++) Log.Write("ACTION", string.Format("6 GHz re-test, step {0}/{1}: {2}", i + 1, steps.Count, steps[i]));
            if (hint != null) Log.Write("ACTION", "6 GHz re-test: " + hint);
            var sb = new StringBuilder("6 GHz re-test: " + result);
            if (steps != null && steps.Count > 0) { sb.Append("\n\nWhat happened:"); foreach (var x in steps) sb.Append("\n• " + x); }
            if (hint != null) sb.Append("\n\n" + hint);
            string w6;
            if (!kept && SixRetestApplies(out w6))   // after a move to 6 GHz it's the first choice: no re-tests while it is
                sb.Append("\n\nNext automatic re-test: after " + next.ToLocalTime().ToString("MMM d") + (Cfg.SixRetest ? ", while you're away from the PC." : " (automatic re-tests are off in Settings)."));
            return sb.ToString();
        }
        /// The first day on 6 GHz after a re-test (checked once a minute). It ends in a move back, with 6 GHz blocked until the
        /// next re-test, on: a driver crash on 6 GHz (wherever the card is now); stalls well above the old band's rate on two
        /// checks in a row, counted only since the last disruption the app or Windows caused (its own switches, a wake, an
        /// outage); or a trial day spent mostly off 6 GHz. A failure during a game waits for the game to end, except a crash.
        void SixProbation(ConnInfo c, DateTime now)
        {
            DateTime until; double baseline; lock (StLock) { until = St.SixProbationUntil; baseline = St.SixBaselineStalls; }
            if (until == DateTime.MinValue) return;
            bool crash; lock (StLock) crash = St.Incidents.Any(i => i.Kind == "crash" && (i.Key ?? "").StartsWith("6|") && i.Time > DateTime.UtcNow.AddMinutes(-10));
            if (crash && (!c.Connected || IsHome(c.Ssid))) { SixRevert("the driver crashed on 6 GHz"); return; }
            var pending = sixRevertPending;
            if (pending != null) { if (!InGame && MayAct) { sixRevertPending = null; SixRevert(pending); } return; }
            if (DateTime.UtcNow > until)
            {
                // judged on the time the PC was awake and connected (a sleep or shutdown during the day isn't time off 6 GHz)
                double on6, off6; int ext; lock (StLock) { on6 = St.SixTrialMinutes; off6 = St.SixTrialOffMinutes; ext = St.SixTrialExtensions; }
                if (on6 + off6 < 60 && ext < 2) { lock (StLock) { St.SixProbationUntil = DateTime.UtcNow.AddHours(24); St.SixTrialExtensions = ext + 1; } Save(); Log.Write("ACTION", "6 GHz trial extended a day: the PC was connected for only " + (int)(on6 + off6) + " minutes of it"); return; }
                if (off6 > on6) { SixFail(string.Format("the card spent most of its connected time off 6 GHz ({0:0} of {1:0} minutes)", off6, on6 + off6)); return; }
                lock (StLock) St.SixProbationUntil = DateTime.MinValue; Save(); Log.Write("ACTION", "6 GHz passed its trial; it stays the first choice"); return;
            }
            if (!c.Connected || !IsHome(c.Ssid)) { sixOver = 0; return; }   // the trial is about the home router's 6 GHz
            if (c.Band != "6") { sixOver = 0; lock (StLock) St.SixTrialOffMinutes += 1; return; }
            lock (StLock) St.SixTrialMinutes += 1;
            var from = new[] { now.AddMinutes(-5), connectedSince.AddSeconds(30), resumeGrace, switchingUntil, linkUpSince == DateTime.MaxValue ? now : linkUpSince.AddSeconds(30) }.Max();
            if (downSince != null || ActionBusy || (now - from).TotalMinutes < 2 || Adapter.WorkedRecently(TimeSpan.FromSeconds(60))) { sixOver = 0; return; }   // "two in a row" means two clean windows in a row
            double limit = Math.Max(1.0, baseline * 2 + 0.5);
            if (sixOver == 0)
            {
                int s1 = Pinger.StallsSince(from); double m1 = (now - from).TotalMinutes;
                if (s1 / m1 > limit) { sixOver = 1; sixOverFrom = now; }   // over once: the confirming window starts now, so it can't count the same burst
                return;
            }
            var from2 = from > sixOverFrom ? from : sixOverFrom;
            if ((now - from2).TotalMinutes < 2) return;
            int s2 = Pinger.StallsSince(from2); double m2 = (now - from2).TotalMinutes;
            sixOver = 0;
            if (s2 / m2 <= limit) return;
            SixFail(string.Format("{0} stalls in {1:0.#} minutes on 6 GHz, right after another stretch over the limit", s2, m2));
        }
        /// A trial failure that isn't a crash: now, or once the game closes and actions are allowed.
        void SixFail(string why)
        {
            if (InGame || !MayAct) Log.Write("ACTION", "6 GHz trial failed (" + why + "); the switch back waits " + (InGame ? "until " + CurrentGame + " closes" : "for automatic actions to resume"));
            SixRevert(why);   // the block and the band order now, so a shutdown can't lose them; SixRevert defers the switch itself
        }
        void SixRevert(string why)
        {
            List<string> prev;
            lock (StLock) { prev = St.SixPrevOrder; St.SixProbationUntil = DateTime.MinValue; St.ModeFailedUntil["6"] = DateTime.UtcNow.AddDays(SixDays); St.NextSixRetest = DateTime.UtcNow.AddDays(SixDays); St.LastSixResult = "moved back: " + why; }
            if (Cfg.BandOrder.FirstOrDefault() == "6")   // still the re-test's order; one changed in Settings since stays (6 GHz is blocked either way)
                Cfg.BandOrder = prev != null && prev.Count > 0 && prev.FirstOrDefault() != "6" ? prev : Cfg.BandOrder.Where(x => x != "6").Concat(new[] { "6" }).ToList();
            Cfg.Save(); Save();
            var back = PreferredBand();
            Log.Write("ACTION", "6 GHz trial ended: " + why + "; going back to " + back + " GHz");
            if (Profiles.BandOf(St.CurrentMode) != "6") return;   // already off 6 GHz
            bool urgent = why.Contains("crashed");
            // never mid-outage: the recovery steps come first, and a switch that can't connect would block the band it goes to
            if (MayAct && downSince == null && (!InGame || urgent) && RunAction("Leaving 6 GHz", () =>
                {
                    if (!ApplyMode(back, "6 GHz trial ended: " + why, true) || Profiles.BandOf(St.CurrentMode) == "6") { sixLeavePending = true; sixLeaveUrgent = urgent; }   // SixTick tries again
                })) return;
            sixLeavePending = true; sixLeaveUrgent = urgent;   // SixTick retries once actions allow (paused, busy, a game, an outage)
        }
        public string SixStatusText()
        {
            DateTime last, next, trial; string res; lock (StLock) { last = St.LastSixRetest; next = St.NextSixRetest; trial = St.SixProbationUntil; res = St.LastSixResult; }
            string why; if (!SixRetestApplies(out why) && trial <= DateTime.UtcNow) return "not used: " + why;
            if (!Cfg.SixRetest) return "off (Settings)";
            var s = last == DateTime.MinValue ? "not run yet" : "last " + last.ToLocalTime().ToString("MMM d") + ": " + res;
            if (trial > DateTime.UtcNow) s += " · on trial until " + trial.ToLocalTime().ToString("MMM d HH:mm");
            else if (next != DateTime.MinValue && next <= DateTime.UtcNow)
                s += " · due" + (sixWaitWhy != null && (DateTime.Now - sixWaitAt).TotalMinutes < 3 ? ", waiting " + sixWaitWhy : "; runs while you're away from the PC");
            else if (next != DateTime.MinValue) s += " · next after " + next.ToLocalTime().ToString("MMM d") + ", while you're away from the PC";
            return s;
        }
    }
}
