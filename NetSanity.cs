using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace BeijerFXBridge;

// Route and ARP sanity checks for the panel IP. A host on another subnet (for example 10.0.0.10
// while this PC is 10.0.2.202/24) is sent to the default gateway and can even answer ping from
// somewhere off the LAN, while the bridge's net->COM count stays at 0. These checks only log.
static class NetSanity
{
    public const int RouteDirect = 3, RouteIndirect = 4; // MIB_IPFORWARDROW.dwForwardType
    const int ArpDelayMs = 500;
    // IEEE MA-L. 00-50-6C is Beijer Electronics Products AB (E-series). 00-12-77 is the older
    // Beijer Electronics Corp. assignment, already treated as a panel by the probe.
    static readonly string[] BeijerOui = { "00-50-6C", "00-12-77" };

    public enum Reach { Unknown, OnLink, Routed }

    public sealed class Iface
    {
        public string Name, Address;
        public uint Addr, Mask;
        public int Index;
        public bool Lan; // physical Ethernet/Wi-Fi; ARP is meaningful here, not on VPN or virtual adapters
    }

    public sealed class Hop
    {
        public bool Found;
        public int Type;
        public uint NextHop; // host-order, same numbering as ParseV4 (10.0.2.1 -> 0x0A000201)
        public int IfIndex;
    }

    public sealed class Neighbor
    {
        public string Ip, Mac;
    }

    public static uint PrefixMask(int prefixLength)
    {
        if (prefixLength <= 0 || prefixLength > 32) return 0;
        if (prefixLength == 32) return 0xFFFFFFFF;
        return 0xFFFFFFFFu << (32 - prefixLength);
    }

    // prefixLength 0 and a 0 / all-ones reported mask mean "Windows did not tell us".
    // /32 is a real point-to-point address and is not a shared LAN. Returns 0 when the
    // address should not be used as a local subnet.
    public static uint ResolveMask(int prefixLength, uint reportedMask)
    {
        if (prefixLength == 32) return 0;
        if (prefixLength > 0 && prefixLength < 32) return PrefixMask(prefixLength);
        if (reportedMask != 0 && reportedMask != 0xFFFFFFFF) return reportedMask;
        return PrefixMask(24);
    }

    public static uint ParseV4(string ip)
    {
        var b = IPAddress.Parse(ip).GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    public static string FormatV4(uint v) => string.Join(".", (v >> 24) & 255, (v >> 16) & 255, (v >> 8) & 255, v & 255);

    public static bool OnLocalSubnet(uint host, uint local, uint mask)
    {
        if (mask == 0 || mask == 0xFFFFFFFF) return false;
        return (host & mask) == (local & mask);
    }

    // "00:50:6C:00:BB:86", "00-50-6c-00-bb-86" and "00506C00BB86" -> "00-50-6C-00-BB-86".
    // All-zero and anything that is not a 6-byte MAC -> null.
    public static string CanonicalMac(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12) return null;
        var parts = new string[6];
        for (int i = 0; i < 6; i++) parts[i] = hex.Substring(i * 2, 2).ToUpperInvariant();
        if (parts.All(p => p == "00")) return null;
        return string.Join("-", parts);
    }

    public static bool IsBeijerOui(string mac)
    {
        var c = CanonicalMac(mac);
        string oui = c != null ? c.Substring(0, 8) : OuiOnly(mac);
        return oui != null && BeijerOui.Any(b => string.Equals(b, oui, StringComparison.OrdinalIgnoreCase));
    }

    static string OuiOnly(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length < 6) return null;
        return hex.Substring(0, 2).ToUpperInvariant() + "-" + hex.Substring(2, 2).ToUpperInvariant() + "-" + hex.Substring(4, 2).ToUpperInvariant();
    }

    // A direct route wins. An indirect route with a real next hop wins over a wide local prefix,
    // because that is the path Windows will actually use. With no route, fall back to the prefixes.
    public static Reach Classify(uint host, IReadOnlyList<Iface> ifaces, Hop hop)
    {
        if (hop != null && hop.Found && hop.Type == RouteDirect) return Reach.OnLink;
        if (hop != null && hop.Found && hop.Type == RouteIndirect && hop.NextHop != 0 && hop.NextHop != host)
            return Reach.Routed;
        if (ifaces != null && ifaces.Any(i => OnLocalSubnet(host, i.Addr, i.Mask))) return Reach.OnLink;
        if (ifaces != null && ifaces.Count > 0) return Reach.Routed;
        return Reach.Unknown;
    }

    // ARP only makes sense for an on-link host on a physical NIC. A direct route whose adapter
    // we could not see is still checked; Tailscale/VPN/virtual adapters are not.
    public static bool WantsArp(uint host, IReadOnlyList<Iface> ifaces, Hop hop)
    {
        if (Classify(host, ifaces, hop) != Reach.OnLink) return false;
        var iface = IfaceFor(host, ifaces, hop, false);
        return iface == null || iface.Lan;
    }

    public static IReadOnlyList<string> RouteMessages(string host, IReadOnlyList<Iface> ifaces, Hop hop, IReadOnlyList<Neighbor> arp)
    {
        uint h = ParseV4(host);
        var reach = Classify(h, ifaces, hop);
        if (reach == Reach.Unknown) return Array.Empty<string>();
        var iface = IfaceFor(h, ifaces, hop, reach == Reach.Routed);
        if (reach == Reach.OnLink)
        {
            string where = iface == null ? "a local subnet" : $"the local subnet of {iface.Name} ({iface.Address})";
            return new[] { $"{host} is on {where}." };
        }
        string gw = hop != null && hop.Found && hop.NextHop != 0 && hop.NextHop != h ? FormatV4(hop.NextHop) : null;
        string warn = gw == null
            ? $"WARNING: {host} is not on any local subnet; traffic goes via a gateway - check the panel IP."
            : iface == null
                ? $"WARNING: {host} is not on any local subnet; traffic goes via gateway {gw} - check the panel IP."
                : $"WARNING: {host} is not on any local subnet; traffic goes via gateway {gw} (interface {iface.Name}, {iface.Address}) - check the panel IP.";
        return new[] { warn, SuggestionLine(arp) };
    }

    public static IReadOnlyList<string> ArpMessages(string host, string mac, IReadOnlyList<Neighbor> arp)
    {
        var canon = CanonicalMac(mac);
        if (canon == null)
            return new[] { $"WARNING: nothing answered ARP for {host} on the LAN - no host at that IP.", SuggestionLine(arp) };
        if (IsBeijerOui(canon)) return new[] { $"Beijer panel found at {host} ({canon})" };
        return new[] { $"WARNING: {host} answered ARP as {canon}, which is not a Beijer panel (OUI 00:50:6C)." };
    }

    static string SuggestionLine(IReadOnlyList<Neighbor> arp)
    {
        var hits = new List<Neighbor>();
        var seen = new HashSet<string>();
        if (arp != null)
            foreach (var n in arp)
            {
                if (n == null || string.IsNullOrWhiteSpace(n.Ip) || !IPAddress.TryParse(n.Ip, out _)) continue;
                var mac = CanonicalMac(n.Mac);
                if (mac == null || !IsBeijerOui(mac) || !seen.Add(n.Ip)) continue;
                hits.Add(new Neighbor { Ip = n.Ip, Mac = mac });
            }
        hits.Sort((a, b) => ParseV4(a.Ip).CompareTo(ParseV4(b.Ip)));
        if (hits.Count == 0) return "No Beijer panel (OUI 00:50:6C) in the ARP table.";
        return "Beijer panel(s) in the ARP table: " + string.Join(", ", hits.Select(n => $"{n.Ip} ({n.Mac})"));
    }

    static Iface IfaceFor(uint host, IReadOnlyList<Iface> ifaces, Hop hop, bool routed)
    {
        if (ifaces == null || ifaces.Count == 0) return null;
        if (!routed)
        {
            Iface best = null; int bestLen = -1;
            foreach (var i in ifaces)
            {
                if (!OnLocalSubnet(host, i.Addr, i.Mask)) continue;
                int len = MaskLength(i.Mask);
                if (len >= bestLen) { best = i; bestLen = len; }
            }
            if (best != null) return best;
        }
        if (hop == null || !hop.Found) return null;
        Iface byIndex = null;
        foreach (var i in ifaces)
        {
            if (i.Index != hop.IfIndex) continue;
            byIndex = i;
            if (hop.NextHop != 0 && i.Mask != 0 && (hop.NextHop & i.Mask) == (i.Addr & i.Mask)) return i;
        }
        if (byIndex != null) return byIndex;
        if (routed && hop.NextHop != 0)
            foreach (var i in ifaces)
                if (i.Mask != 0 && hop.NextHop != i.Addr && (hop.NextHop & i.Mask) == (i.Addr & i.Mask)) return i;
        return null;
    }

    static int MaskLength(uint mask) { int n = 0; while ((mask & 0x80000000) != 0) { n++; mask <<= 1; } return n; }

    // True when the panel IP is on a local subnet, so the first send should be followed by an ARP lookup.
    public static bool ReportRoute(IPAddress host, Action<string> log)
    {
        if (host == null || host.AddressFamily != AddressFamily.InterNetwork) return false;
        var ifaces = new List<Iface>();
        try { ifaces = ReadInterfaces(); } catch { }
        Hop hop = null;
        try { hop = ReadBestRoute(host); } catch { }
        uint h = ToU(host);
        var reach = Classify(h, ifaces, hop);
        IReadOnlyList<Neighbor> arp = Array.Empty<Neighbor>();
        if (reach == Reach.Routed) try { arp = ReadArpNeighbors(); } catch { }
        foreach (var line in RouteMessages(host.ToString(), ifaces, hop, arp)) log(line);
        return WantsArp(h, ifaces, hop);
    }

    // Call on a background thread after the first packet to an on-link host. SendARP blocks.
    public static void ReportArp(IPAddress host, Action<string> log)
    {
        if (host == null || host.AddressFamily != AddressFamily.InterNetwork) return;
        Thread.Sleep(ArpDelayMs);
        string mac = null;
        try { mac = SendArpMac(host); } catch { } // active query; answers from cache quickly when the send already resolved it
        var table = new List<Neighbor>();
        try { table = ReadArpNeighbors(); } catch { }
        if (mac == null) mac = MacFor(table, host);
        foreach (var line in ArpMessages(host.ToString(), mac, table)) log(line);
    }

    static string MacFor(List<Neighbor> table, IPAddress host)
    {
        foreach (var n in table)
            if (n != null && IPAddress.TryParse(n.Ip, out var a) && a.Equals(host)) return n.Mac;
        return null;
    }

    static uint ToU(IPAddress a) => ParseV4(a.ToString());
    static uint Swap(uint v) => (v >> 24) | ((v >> 8) & 0xFF00) | ((v << 8) & 0xFF0000) | (v << 24);
    static bool Windows => Environment.OSVersion.Platform == PlatformID.Win32NT;

    static List<Iface> ReadInterfaces()
    {
        var list = new List<Iface>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            int index = -1;
            try { var p = ni.GetIPProperties().GetIPv4Properties(); if (p != null) index = p.Index; } catch { }
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                int pl = 0; try { pl = ua.PrefixLength; } catch { }
                uint reported = 0; try { if (ua.IPv4Mask != null) reported = ToU(ua.IPv4Mask); } catch { }
                uint mask = ResolveMask(pl, reported);
                if (mask == 0) continue;
                list.Add(new Iface { Name = ni.Name, Address = ua.Address.ToString(), Addr = ToU(ua.Address), Mask = mask, Index = index, Lan = IsLan(ni) });
            }
        }
        return list;
    }

    static bool IsLan(NetworkInterface ni)
    {
        string s = (ni.Name + " " + ni.Description).ToLowerInvariant();
        if (Regex.IsMatch(s, "tailscale|zerotier|vpn|wireguard|openvpn|tap-|wintun|hamachi|fortinet|anyconnect")) return false;
        if (Regex.IsMatch(s, "hyper-v|vethernet|virtualbox|vmware|wsl|docker|loopback|bluetooth")) return false;
        return ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
            or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT;
    }

    static Hop ReadBestRoute(IPAddress host)
    {
        if (!Windows) return null;
        if (GetBestRoute(Swap(ToU(host)), 0, out var row) != 0) return null;
        return new Hop { Found = true, Type = (int)row.Type, NextHop = Swap(row.NextHop), IfIndex = row.IfIndex };
    }

    static string SendArpMac(IPAddress host)
    {
        if (!Windows) return null;
        var mac = new byte[6]; int len = mac.Length;
        if (SendARP(Swap(ToU(host)), 0, mac, ref len) != 0 || len != 6) return null;
        return CanonicalMac(string.Join("-", mac.Take(6).Select(b => b.ToString("X2"))));
    }

    static List<Neighbor> ReadArpNeighbors()
    {
        var list = new List<Neighbor>();
        if (!Windows) return list;
        foreach (var r in IpTable<MIB_IPNETROW>(GetIpNetTable))
        {
            if (r.PhysAddrLen < 6 || r.Type == 2) continue; // 2 = invalid
            string mac = CanonicalMac(string.Join("-", (r.Phys ?? Array.Empty<byte>()).Take(6).Select(b => b.ToString("X2"))));
            if (mac == null) continue;
            list.Add(new Neighbor { Ip = FormatV4(Swap(r.Addr)), Mac = mac });
        }
        return list;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MIB_IPFORWARDROW
    {
        public uint Dest, Mask, Policy, NextHop;
        public int IfIndex;
        public uint Type, Proto, Age, NextHopAS, Metric1, Metric2, Metric3, Metric4, Metric5;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MIB_IPNETROW
    {
        public int Index;
        public int PhysAddrLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public byte[] Phys;
        public uint Addr;
        public int Type;
    }

    delegate int TableFn(IntPtr table, ref int size, bool order);
    [DllImport("iphlpapi.dll")] static extern int GetBestRoute(uint destAddr, uint sourceAddr, out MIB_IPFORWARDROW bestRoute);
    [DllImport("iphlpapi.dll")] static extern int GetIpNetTable(IntPtr table, ref int size, bool order);
    [DllImport("iphlpapi.dll")] static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref int macLen);

    static List<T> IpTable<T>(TableFn fn) where T : struct
    {
        var res = new List<T>();
        int size = 0;
        fn(IntPtr.Zero, ref size, false);
        if (size <= 0) return res;
        size += 4096;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (fn(buf, ref size, false) != 0) return res;
            int n = Marshal.ReadInt32(buf), sz = Marshal.SizeOf<T>();
            for (int i = 0; i < n; i++) res.Add(Marshal.PtrToStructure<T>(buf + 4 + i * sz));
        }
        finally { Marshal.FreeHGlobal(buf); }
        return res;
    }
}
