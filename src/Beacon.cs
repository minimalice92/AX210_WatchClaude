// AX210_WatchClaude: what an access point advertises in its beacons, and what a negotiated link rate means.
// Element formats are from IEEE 802.11 (BSS Load, HT/VHT/HE/EHT Operation, RSN, Extended Capabilities, WMM).
using System;
using System.Collections.Generic;
using System.Linq;

namespace AX210WatchClaude
{
    /// One access point's advertised capabilities, parsed from the information elements Windows keeps from its beacons
    /// and probe responses.
    public class BeaconInfo
    {
        public int Gen;                 // Wi-Fi generation: 4, 5, 6 or 7 (0 = older or not advertised)
        public bool SixGhz;             // a 6 GHz radio
        public int Width = 20;          // widest channel width it advertises, in MHz
        public int LoadPct = -1, Stations = -1;   // BSS Load: share of airtime in use, devices on this radio (-1 = not advertised)
        public readonly List<string> Akm = new List<string>();   // key management: PSK, SAE, SAE-EXT, 802.1X, OWE…
        public bool Rsn, Wpa1, Privacy;  // RSN element; an old WPA element; encryption required (capability bit)
        public string Pmf = "";         // protected management frames: "required", "optional", "off" ("" = no RSN)
        public bool K, V, R, Mlo, Csa;  // 802.11k neighbour reports, 802.11v BSS transition, 802.11r fast roaming, Wi-Fi 7 multi-link, a channel switch announced
        public int Color = -1; public bool ColorDisabled;   // Wi-Fi 6 BSS color (-1 = not advertised)
        public bool Wmm; public int VoAifsn = -1, VoCwMin = -1, VoCwMax = -1, VoTxopUs = -1; public bool VoAcm;   // the voice queue game traffic is tagged for
        public bool Colocated6; public int Colocated6Channel;   // it lists a 6 GHz radio of its own (Reduced Neighbor Report)

        public string GenName { get { return Gen >= 7 ? "Wi-Fi 7" : Gen == 6 ? (SixGhz ? "Wi-Fi 6E" : "Wi-Fi 6") : Gen == 5 ? "Wi-Fi 5" : Gen == 4 ? "Wi-Fi 4" : "older Wi-Fi"; } }
        public bool Enterprise { get { return Akm.Any(a => a.Contains("802.1X") || a.StartsWith("Suite-B")); } }
        public bool HasSae { get { return Akm.Any(a => a.Contains("SAE")); } }
        public bool HasPsk { get { return Akm.Any(a => a.Contains("PSK")); } }
        public string Security
        {
            get
            {
                if (Akm.Contains("OWE")) return "Enhanced Open (OWE)";
                if (!Rsn && !Wpa1) return Privacy ? "WEP (obsolete)" : "open (no password)";
                if (!Rsn) return "WPA (obsolete)";
                if (Enterprise) return "enterprise (802.1X)";
                if (HasSae && HasPsk) return "WPA2/WPA3 mixed";
                if (HasSae) return "WPA3";
                if (HasPsk) return "WPA2";
                return "WPA2";
            }
        }
    }

    static class Beacon
    {
        /// Parses the information elements of one BSS entry. `capability` is the entry's capability field (bit 4 = privacy).
        public static BeaconInfo Parse(byte[] ie, string band, int capability = 0)
        {
            var b = new BeaconInfo { SixGhz = band == "6", Privacy = (capability & 0x10) != 0 };
            if (ie == null) return b;
            bool ht = false, vht = false, he = false, eht = false; int o = 0;
            while (o + 2 <= ie.Length)
            {
                int id = ie[o], len = ie[o + 1], p = o + 2;
                if (p + len > ie.Length) break;
                switch (id)
                {
                    case 11:   // BSS Load: station count (2), channel utilization (1, of 255), admission capacity (2)
                        if (len >= 3) { b.Stations = ie[p] | (ie[p + 1] << 8); b.LoadPct = (int)Math.Round(ie[p + 2] * 100 / 255.0); }
                        break;
                    case 37: b.Csa = true; break;   // Channel Switch Announcement
                    case 48: ParseRsn(ie, p, len, b); break;
                    case 54: b.R = true; break;     // Mobility Domain: 802.11r
                    case 61:   // HT Operation: primary channel, then secondary channel offset in bits 0-1
                        ht = true; if (len >= 2 && (ie[p + 1] & 3) != 0) b.Width = Math.Max(b.Width, 40);
                        break;
                    case 70: b.K = true; break;     // RM Enabled Capabilities: 802.11k
                    case 127:  // Extended Capabilities: bit 19 = BSS Transition (802.11v)
                        if (len >= 3 && (ie[p + 2] & 0x08) != 0) b.V = true;
                        break;
                    case 192:  // VHT Operation: width (1 = 80/160), centre segments 0 and 1
                        vht = true;
                        if (len >= 3)
                        {
                            int w = ie[p], s0 = ie[p + 1], s1 = ie[p + 2];
                            if (w == 1) b.Width = Math.Max(b.Width, s1 != 0 && Math.Abs(s1 - s0) == 8 ? 160 : s1 != 0 && Math.Abs(s1 - s0) > 16 ? 160 : 80);
                            else if (w == 2 || w == 3) b.Width = Math.Max(b.Width, 160);
                        }
                        break;
                    case 201: ParseRnr(ie, p, len, b); break;
                    case 221: ParseVendor(ie, p, len, b); break;
                    case 255:
                        if (len < 1) break;
                        int ext = ie[p];
                        if (ext == 36) { he = true; ParseHeOp(ie, p, len, b); }
                        else if (ext == 106) { eht = true; ParseEhtOp(ie, p, len, b); }
                        else if (ext == 107) b.Mlo = true;   // Basic Multi-Link element
                        break;
                }
                o = p + len;
            }
            b.Gen = eht ? 7 : he ? 6 : vht ? 5 : ht ? 4 : 0;
            return b;
        }

        static readonly Dictionary<int, string> AkmNames = new Dictionary<int, string> {
            {1, "802.1X"}, {2, "PSK"}, {3, "FT-802.1X"}, {4, "FT-PSK"}, {5, "802.1X-SHA256"}, {6, "PSK-SHA256"}, {8, "SAE"}, {9, "FT-SAE"},
            {11, "Suite-B"}, {12, "Suite-B-192"}, {13, "FT-802.1X-SHA384"}, {18, "OWE"}, {24, "SAE-EXT"}, {25, "FT-SAE-EXT"} };
        static void ParseRsn(byte[] ie, int p, int len, BeaconInfo b)
        {
            b.Rsn = true; b.Pmf = "off";
            int end = p + len, q = p + 2 + 4;   // version, group cipher
            if (q + 2 > end) return;
            int pc = ie[q] | (ie[q + 1] << 8); q += 2 + 4 * pc;
            if (q + 2 > end) return;
            int ac = ie[q] | (ie[q + 1] << 8); q += 2;
            for (int i = 0; i < ac && q + 4 <= end; i++, q += 4)
                if (ie[q] == 0x00 && ie[q + 1] == 0x0F && ie[q + 2] == 0xAC) { string n; b.Akm.Add(AkmNames.TryGetValue(ie[q + 3], out n) ? n : "type " + ie[q + 3]); }
            if (q + 2 <= end) { int cap = ie[q]; b.Pmf = (cap & 0x40) != 0 ? "required" : (cap & 0x80) != 0 ? "optional" : "off"; }
        }
        /// Reduced Neighbor Report: entries of TBTT header (2: info type, count-1 in bits 4-7, info length in bits 8-15),
        /// operating class, channel, then the TBTT info fields. Classes 131-137 are 6 GHz. The BSS Parameters byte says whether
        /// the radio is co-located (bit 6); where it sits depends on the TBTT info length (802.11ax): 2 at 1, 6 at 5, 8-10 at 7,
        /// 12+ at 11. Lengths without it (1, 5, 7, 11) can't say, so they count.
        static void ParseRnr(byte[] ie, int p, int len, BeaconInfo b)
        {
            int end = p + len, q = p;
            while (q + 4 <= end)
            {
                int hdr = ie[q] | (ie[q + 1] << 8), cnt = ((hdr >> 4) & 0x0F) + 1, tlen = (hdr >> 8) & 0xFF, oc = ie[q + 2], ch = ie[q + 3];
                int bp = tlen == 2 ? 1 : tlen == 6 ? 5 : tlen >= 8 && tlen <= 10 ? 7 : tlen >= 12 ? 11 : -1;
                if (oc >= 131 && oc <= 137)
                    for (int i = 0; i < cnt; i++)
                    {
                        int t = q + 4 + i * tlen; if (t + tlen > end) break;
                        if (bp < 0 || (ie[t + bp] & 0x40) != 0) { b.Colocated6 = true; b.Colocated6Channel = ch; }
                    }
                if (tlen == 0) break;
                q += 4 + cnt * tlen;
            }
        }
        static void ParseVendor(byte[] ie, int p, int len, BeaconInfo b)
        {
            if (len < 4 || ie[p] != 0x00 || ie[p + 1] != 0x50 || ie[p + 2] != 0xF2) return;   // Microsoft OUI: WPA and WMM
            if (ie[p + 3] == 1) { b.Wpa1 = true; return; }
            if (ie[p + 3] != 2 || len < 24 || ie[p + 4] != 1) { if (ie[p + 3] == 2) b.Wmm = true; return; }   // WMM information element only
            b.Wmm = true;
            for (int a = 0; a < 4; a++)   // AC parameter records start after OUI, type, subtype, version, QoS info, reserved
            {
                int x = p + 8 + 4 * a; if (x + 4 > p + len) break;
                if (((ie[x] >> 5) & 3) != 3) continue;   // ACI 3 = voice
                b.VoAifsn = ie[x] & 0x0F; b.VoAcm = (ie[x] & 0x10) != 0;
                b.VoCwMin = (1 << (ie[x + 1] & 0x0F)) - 1; b.VoCwMax = (1 << (ie[x + 1] >> 4)) - 1;
                b.VoTxopUs = (ie[x + 2] | (ie[x + 3] << 8)) * 32;
            }
        }
        static void ParseHeOp(byte[] ie, int p, int len, BeaconInfo b)
        {
            // after the extension ID: HE Operation Parameters (3), BSS Color Information (1), Basic HE-MCS and NSS (2),
            // then VHT Operation Information (3) if bit 14, Co-hosted BSS (1) if bit 15, 6 GHz Operation Information (5) if bit 17
            if (len < 5) return;
            int prm = ie[p + 1] | (ie[p + 2] << 8) | (ie[p + 3] << 16);
            b.Color = ie[p + 4] & 0x3F; b.ColorDisabled = (ie[p + 4] & 0x80) != 0;
            int q = p + 1 + 3 + 1 + 2;
            if ((prm & 0x4000) != 0) { if (q + 3 <= p + len) { int w = ie[q]; if (w == 1) b.Width = Math.Max(b.Width, 80); } q += 3; }
            if ((prm & 0x8000) != 0) q += 1;
            if ((prm & 0x20000) != 0 && q + 2 <= p + len) b.Width = Math.Max(b.Width, new[] { 20, 40, 80, 160 }[ie[q + 1] & 3]);
        }
        static void ParseEhtOp(byte[] ie, int p, int len, BeaconInfo b)
        {
            // after the extension ID: EHT Operation Parameters (1), Basic EHT-MCS and NSS (4), then EHT Operation Information if bit 0
            if (len < 7 || (ie[p + 1] & 1) == 0) return;
            int w = ie[p + 6] & 7; if (w <= 4) b.Width = Math.Max(b.Width, new[] { 20, 40, 80, 160, 320 }[w]);
        }
    }

    /// What a negotiated link rate means: the Wi-Fi generation, channel width, spatial streams and modulation (MCS)
    /// that produce it, and how far it is from the top rate for that width.
    static class LinkRate
    {
        // one spatial stream, Mbps by MCS. Wi-Fi 6/7 with the 0.8 µs guard interval; Wi-Fi 5 and 4 with short and long guard intervals.
        static readonly double[] He20 = { 8.6, 17.2, 25.8, 34.4, 51.6, 68.8, 77.4, 86.0, 103.2, 114.7, 129.0, 143.4, 154.9, 172.1 };
        static readonly double[] He40 = { 17.2, 34.4, 51.6, 68.8, 103.2, 137.6, 154.9, 172.1, 206.5, 229.4, 258.1, 286.8, 309.7, 344.1 };
        static readonly double[] He80 = { 36.0, 72.1, 108.1, 144.1, 216.2, 288.2, 324.3, 360.3, 432.4, 480.4, 540.4, 600.5, 648.5, 720.6 };
        static readonly double[] Vht20S = { 7.2, 14.4, 21.7, 28.9, 43.3, 57.8, 65.0, 72.2, 86.7 }, Vht20L = { 6.5, 13, 19.5, 26, 39, 52, 58.5, 65, 78 };
        static readonly double[] Vht40S = { 15, 30, 45, 60, 90, 120, 135, 150, 180, 200 }, Vht40L = { 13.5, 27, 40.5, 54, 81, 108, 121.5, 135, 162, 180 };
        static readonly double[] Vht80S = { 32.5, 65, 97.5, 130, 195, 260, 292.5, 325, 390, 433.3 }, Vht80L = { 29.3, 58.5, 87.8, 117, 175.5, 234, 263.3, 292.5, 351, 390 };
        static readonly double[] Ht20S = { 7.2, 14.4, 21.7, 28.9, 43.3, 57.8, 65, 72.2 }, Ht20L = { 6.5, 13, 19.5, 26, 39, 52, 58.5, 65 };
        static readonly double[] Ht40S = { 15, 30, 45, 60, 90, 120, 135, 150 }, Ht40L = { 13.5, 27, 40.5, 54, 81, 108, 121.5, 135 };

        public class Fit { public int Gen, Width, Nss, Mcs, TopMcs; public double Rate; }

        static IEnumerable<Tuple<int, int, double[], int>> Tables()   // generation, width, 1-stream rates, top MCS
        {
            foreach (var w in new[] { 20, 40, 80, 160, 320 })
            {
                double f = w <= 80 ? 1 : w / 80.0; var basis = w == 20 ? He20 : w == 40 ? He40 : He80;
                var t = basis.Select(x => Math.Round(x * f, 1)).ToArray();
                yield return Tuple.Create(7, w, t, 13);
                if (w <= 160) yield return Tuple.Create(6, w, t.Take(12).ToArray(), 11);
            }
            foreach (var t in new[] { Tuple.Create(20, Vht20S), Tuple.Create(20, Vht20L), Tuple.Create(40, Vht40S), Tuple.Create(40, Vht40L), Tuple.Create(80, Vht80S), Tuple.Create(80, Vht80L) })
            {
                yield return Tuple.Create(5, t.Item1, t.Item2, t.Item2.Length - 1);
                if (t.Item1 == 80) yield return Tuple.Create(5, 160, t.Item2.Select(x => x * 2).ToArray(), t.Item2.Length - 1);
            }
            foreach (var t in new[] { Tuple.Create(20, Ht20S), Tuple.Create(20, Ht20L), Tuple.Create(40, Ht40S), Tuple.Create(40, Ht40L) })
                yield return Tuple.Create(4, t.Item1, t.Item2, 7);
        }

        /// The combination that produces `mbps` (Windows reports whole Mbps). The link runs at the lower of the access
        /// point's and the card's generation (0 = unknown), within the width the access point advertises; `maxNss` is the
        /// card's stream count. Null when nothing matches (an unusual guard interval or a legacy rate).
        public static Fit Match(int mbps, int apGen, int apWidth, int maxNss, int cardGen)
        {
            if (mbps <= 0) return null;
            int gen = Math.Min(apGen > 0 ? apGen : 7, cardGen > 0 ? cardGen : 7);
            Fit best = null; double bestScore = double.MaxValue;
            foreach (var t in Tables())
            {
                if (t.Item1 > gen) continue;
                if (apGen > 0 && cardGen > 0 && t.Item1 != gen) continue;   // both ends known: the link runs at that generation, not an older one
                if (apWidth > 0 && t.Item2 > apWidth) continue;
                for (int nss = 1; nss <= (maxNss > 0 ? Math.Min(4, maxNss) : 2); nss++)   // unknown: 1 or 2 streams, as consumer cards have
                    for (int m = 0; m < t.Item3.Length; m++)
                    {
                        double r = t.Item3[m] * nss, diff = Math.Abs(Math.Floor(r) - mbps);
                        if (diff > Math.Max(1.0, r * 0.012)) continue;
                        // prefer the generation both ends support, the advertised width, this card's stream count, the closest rate
                        double score = diff + 15 * (gen - t.Item1) + (apWidth > 0 && t.Item2 != apWidth ? 10 : 0) + (maxNss > 0 && nss != maxNss ? 20 : 0);
                        if (score < bestScore) { bestScore = score; best = new Fit { Gen = t.Item1, Width = t.Item2, Nss = nss, Mcs = m, TopMcs = t.Item4, Rate = r }; }
                    }
            }
            return best;
        }
        /// The top rate for a generation and width with `nss` streams (both ends' generation known), or 0.
        public static double TopRate(int apGen, int apWidth, int nss, int cardGen)
        {
            if (apGen <= 0 || apWidth <= 0) return 0;
            int gen = Math.Min(apGen, cardGen > 0 ? cardGen : 7);
            var t = Tables().Where(x => x.Item1 == gen && x.Item2 == apWidth).ToList(); if (t.Count == 0) return 0;
            return t.Max(x => x.Item3[x.Item3.Length - 1]) * Math.Max(1, nss);
        }
        static bool Is(string d, string pattern) { return System.Text.RegularExpressions.Regex.IsMatch(d, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase); }
        /// Intel cards, including the Killer-branded ones (AX1650/AX1675/AX1690 are AX200/AX210/AX411, BE1750 a BE200).
        static bool IntelFamily(string d) { return Is(d, @"\bIntel|\bKiller"); }
        /// Spatial streams of known Intel models from the adapter's name; 0 when unknown.
        public static int CardStreams(string description)
        {
            var d = description ?? ""; if (!IntelFamily(d)) return 0;
            if (Is(d, @"\b(AX101|AX203|9461|9462|3160|3165|3168)\b")) return 1;
            if (Is(d, @"\b(AX200|AX201|AX210|AX211|AX411|BE200|BE201|BE202|9260|9560|8260|8265|8275|7260|7265)\b|\b(AX1650|AX1675|AX1690|BE1750)[a-z]?\b")) return 2;
            return 0;
        }
        /// The widest channel a known Intel model uses (MHz); 0 when unknown.
        public static int CardMaxWidth(string description)
        {
            var d = description ?? ""; if (!IntelFamily(d)) return 0;
            if (Is(d, @"\b(BE200|BE201)\b|\bBE1750[a-z]?\b")) return 320;
            if (Is(d, @"\b(AX200|AX201|AX210|AX211|AX411|BE202|9260|9560)\b|\b(AX1650|AX1675|AX1690)[a-z]?\b")) return 160;
            if (Is(d, @"\b(AX101|AX203|9461|9462|3160|3165|3168|8260|8265|8275|7260|7265)\b")) return 80;
            return 0;
        }
        /// The card's Wi-Fi generation from its name (Intel BE2xx = 7, AX2xx/AX4xx = 6, AC = 5); 0 when it can't be told.
        public static int CardGen(string description)
        {
            var d = description ?? "";
            if (System.Text.RegularExpressions.Regex.IsMatch(d, @"\bBE\d{3}\b|Wi-?Fi 7", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return 7;
            if (System.Text.RegularExpressions.Regex.IsMatch(d, @"\bAX\d{3}\b|Wi-?Fi 6", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return 6;
            if (System.Text.RegularExpressions.Regex.IsMatch(d, @"\bAC\b|Wireless-AC|802\.11ac", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return 5;
            return 0;
        }

        static string GenName(int g) { return g >= 7 ? "Wi-Fi 7" : g == 6 ? "Wi-Fi 6" : g == 5 ? "Wi-Fi 5" : "Wi-Fi 4"; }
        /// "Wi-Fi 6 · 2 streams · 80 MHz · top modulation (MCS 11)" and a short form for a tile; "" when it can't be told.
        public static string Explain(int mbps, BeaconInfo ap, int maxNss, int cardGen, out string shortForm)
        {
            shortForm = "";
            var f = Match(mbps, ap == null ? 0 : ap.Gen, ap == null ? 0 : ap.Width, maxNss, cardGen);
            if (f == null) return "";
            string mod = f.Mcs >= f.TopMcs ? "top modulation (MCS " + f.Mcs + ")" : "MCS " + f.Mcs + " of " + f.TopMcs + " (signal or interference keeps it below top speed)";
            shortForm = GenName(f.Gen) + " · " + f.Nss + "×" + f.Nss + " · " + f.Width + " MHz · " + (f.Mcs >= f.TopMcs ? "top speed" : "MCS " + f.Mcs + "/" + f.TopMcs);
            return GenName(f.Gen) + " · " + f.Nss + (f.Nss == 1 ? " stream" : " streams") + " · " + f.Width + " MHz · " + mod;
        }
    }
}
