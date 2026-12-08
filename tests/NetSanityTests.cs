using System;
using System.Collections.Generic;
using System.Linq;

namespace BeijerFXBridge.Tests;

static class NetSanityTests
{
    static int failed, passed;

    static void Check(string name, bool ok)
    {
        if (ok) { passed++; return; }
        failed++;
        Console.Error.WriteLine("FAIL " + name);
    }

    static void Eq(string name, string got, string want)
    {
        if (got == want) { passed++; return; }
        failed++;
        Console.Error.WriteLine($"FAIL {name}\n  got  [{got}]\n  want [{want}]");
    }

    static void Lines(string name, IReadOnlyList<string> got, params string[] want)
    {
        string g = got == null ? "<null>" : string.Join("\n", got);
        string w = string.Join("\n", want);
        Eq(name, g, w);
    }

    static NetSanity.Iface Nic(string name, string ip, int prefix, int index, bool lan = true) => new()
    {
        Name = name, Address = ip, Addr = NetSanity.ParseV4(ip), Mask = NetSanity.PrefixMask(prefix), Index = index, Lan = lan,
    };

    static NetSanity.Hop Route(int type, string nextHop, int ifIndex) => new()
    {
        Found = true, Type = type, NextHop = nextHop == null ? 0 : NetSanity.ParseV4(nextHop), IfIndex = ifIndex,
    };

    static NetSanity.Neighbor Host(string ip, string mac) => new() { Ip = ip, Mac = mac };

    static int Main()
    {
        var lan = new List<NetSanity.Iface> { Nic("Ethernet", "10.0.2.202", 24, 7) };
        var beijer = new List<NetSanity.Neighbor> { Host("10.0.2.10", "00-50-6C-00-BB-86") };
        var mixed = new List<NetSanity.Neighbor>
        {
            Host("10.0.2.1", "C0-A8-00-00-00-01"),
            Host("10.0.2.20", "00:12:77:aa:bb:cc"),
            Host("10.0.2.10", "00:50:6c:00:bb:86"),
            Host("10.0.2.10", "00-50-6C-11-22-33"), // same IP, first MAC wins
        };

        Check("incident host is not on 10.0.2.202/24", !NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.0.10"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(24)));
        Check("real panel is on 10.0.2.202/24", NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.10"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(24)));
        Check("own address is on its subnet", NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.202"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(24)));
        Check("network address is on its subnet", NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.0"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(24)));
        Check("broadcast is on its subnet", NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.255"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(24)));
        Check("next /24 is not", !NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.3.1"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(24)));
        Check("/16 contains 10.0.2.10", NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.10"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(16)));
        Check("/16 rejects 10.1.2.10", !NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.1.2.10"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(16)));
        Check("/8 contains 10.9.9.9", NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.9.9.9"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(8)));
        Check("/8 rejects 11.0.0.1", !NetSanity.OnLocalSubnet(NetSanity.ParseV4("11.0.0.1"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(8)));
        Check("/31 pair", NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.203"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(31)));
        Check("/31 next pair is not", !NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.204"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(31)));
        Check("empty mask matches nothing", !NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.10"), NetSanity.ParseV4("10.0.2.202"), 0));
        Check("/32 mask matches nothing", !NetSanity.OnLocalSubnet(NetSanity.ParseV4("10.0.2.202"), NetSanity.ParseV4("10.0.2.202"), NetSanity.PrefixMask(32)));

        Check("mask /24", NetSanity.PrefixMask(24) == 0xFFFFFF00);
        Check("mask /16", NetSanity.PrefixMask(16) == 0xFFFF0000);
        Check("mask /8", NetSanity.PrefixMask(8) == 0xFF000000);
        Check("mask 0", NetSanity.PrefixMask(0) == 0);
        Check("mask 33", NetSanity.PrefixMask(33) == 0);
        Check("parse 10.0.2.202", NetSanity.ParseV4("10.0.2.202") == 0x0A0002CA);
        Eq("format roundtrip", NetSanity.FormatV4(NetSanity.ParseV4("10.0.2.1")), "10.0.2.1");

        Check("prefix length wins over a reported mask", NetSanity.ResolveMask(16, NetSanity.PrefixMask(24)) == NetSanity.PrefixMask(16));
        Check("reported /20 used when length unknown", NetSanity.ResolveMask(0, NetSanity.PrefixMask(20)) == NetSanity.PrefixMask(20));
        Check("unknown mask falls back to /24", NetSanity.ResolveMask(0, 0) == NetSanity.PrefixMask(24));
        Check("all-ones mask falls back to /24", NetSanity.ResolveMask(0, 0xFFFFFFFF) == NetSanity.PrefixMask(24));
        Check("/32 is not a shared subnet", NetSanity.ResolveMask(32, 0) == 0);

        Check("Beijer colon MAC", NetSanity.IsBeijerOui("00:50:6C:00:BB:86"));
        Check("Beijer dash MAC", NetSanity.IsBeijerOui("00-50-6c-00-bb-86"));
        Check("Beijer bare MAC", NetSanity.IsBeijerOui("00506C00BB86"));
        Check("older Beijer OUI", NetSanity.IsBeijerOui("00:12:77:01:02:03"));
        Check("OUI alone counts", NetSanity.IsBeijerOui("00:50:6C"));
        Check("other OUI", !NetSanity.IsBeijerOui("00:50:6D:00:00:01"));
        Check("short junk", !NetSanity.IsBeijerOui("00:50"));
        Check("empty", !NetSanity.IsBeijerOui(""));
        Check("null", !NetSanity.IsBeijerOui(null));
        Check("all zero is not a MAC", NetSanity.CanonicalMac("00:00:00:00:00:00") == null && !NetSanity.IsBeijerOui("00:00:00:00:00:00"));
        Eq("canonical", NetSanity.CanonicalMac("00:50:6c:00:bb:86"), "00-50-6C-00-BB-86");
        Check("odd length rejected", NetSanity.CanonicalMac("00:50:6C:00:BB:8") == null);

        var viaGw = Route(NetSanity.RouteIndirect, "10.0.2.1", 7);
        Check("incident classifies as routed", NetSanity.Classify(NetSanity.ParseV4("10.0.0.10"), lan, viaGw) == NetSanity.Reach.Routed);
        Lines("incident warning names host, gateway and local interface",
            NetSanity.RouteMessages("10.0.0.10", lan, viaGw, beijer),
            "WARNING: 10.0.0.10 is not on any local subnet; traffic goes via gateway 10.0.2.1 (interface Ethernet, 10.0.2.202) - check the panel IP.",
            "Beijer panel(s) in the ARP table: 10.0.2.10 (00-50-6C-00-BB-86)");

        Lines("gateway without an interface name",
            NetSanity.RouteMessages("10.0.0.10", lan, Route(NetSanity.RouteIndirect, "192.168.88.1", 99), Array.Empty<NetSanity.Neighbor>()),
            "WARNING: 10.0.0.10 is not on any local subnet; traffic goes via gateway 192.168.88.1 - check the panel IP.",
            "No Beijer panel (OUI 00:50:6C) in the ARP table.");

        Check("no route and no interfaces is unknown", NetSanity.Classify(NetSanity.ParseV4("10.0.0.10"), Array.Empty<NetSanity.Iface>(), null) == NetSanity.Reach.Unknown);
        Lines("unknown route logs nothing", NetSanity.RouteMessages("10.0.0.10", Array.Empty<NetSanity.Iface>(), null, beijer));

        Lines("prefix miss without a gateway address",
            NetSanity.RouteMessages("10.0.0.10", lan, null, mixed),
            "WARNING: 10.0.0.10 is not on any local subnet; traffic goes via a gateway - check the panel IP.",
            "Beijer panel(s) in the ARP table: 10.0.2.10 (00-50-6C-00-BB-86), 10.0.2.20 (00-12-77-AA-BB-CC)");

        var direct = Route(NetSanity.RouteDirect, "10.0.2.10", 7);
        Check("on-link route is not routed", NetSanity.Classify(NetSanity.ParseV4("10.0.2.10"), lan, direct) == NetSanity.Reach.OnLink);
        Lines("on-link names the interface",
            NetSanity.RouteMessages("10.0.2.10", lan, direct, beijer),
            "10.0.2.10 is on the local subnet of Ethernet (10.0.2.202).");

        var wide = new List<NetSanity.Iface> { Nic("Ethernet", "10.0.0.5", 8, 1), Nic("Ethernet", "10.0.2.202", 24, 1) };
        Lines("longest prefix wins",
            NetSanity.RouteMessages("10.0.2.10", wide, Route(NetSanity.RouteDirect, null, 1), null),
            "10.0.2.10 is on the local subnet of Ethernet (10.0.2.202).");

        // 10.0.0.10 sits inside 10.0.0.0/8, but Windows sends it via a gateway. The gateway wins.
        var split = new List<NetSanity.Iface> { Nic("Ethernet", "10.0.0.5", 8, 1), Nic("WAN", "192.168.1.50", 24, 4) };
        Lines("indirect route wins over a wide local prefix",
            NetSanity.RouteMessages("10.0.0.10", split, Route(NetSanity.RouteIndirect, "192.168.1.1", 4), beijer),
            "WARNING: 10.0.0.10 is not on any local subnet; traffic goes via gateway 192.168.1.1 (interface WAN, 192.168.1.50) - check the panel IP.",
            "Beijer panel(s) in the ARP table: 10.0.2.10 (00-50-6C-00-BB-86)");

        Check("direct route is on-link even if the prefix list missed it",
            NetSanity.Classify(NetSanity.ParseV4("10.0.2.10"), Array.Empty<NetSanity.Iface>(), direct) == NetSanity.Reach.OnLink);
        Lines("direct route with no prefix still says on-link",
            NetSanity.RouteMessages("10.0.2.10", Array.Empty<NetSanity.Iface>(), direct, null),
            "10.0.2.10 is on a local subnet.");

        Lines("ARP miss suggests the Beijer entries only",
            NetSanity.ArpMessages("10.0.2.50", null, mixed),
            "WARNING: nothing answered ARP for 10.0.2.50 on the LAN - no host at that IP.",
            "Beijer panel(s) in the ARP table: 10.0.2.10 (00-50-6C-00-BB-86), 10.0.2.20 (00-12-77-AA-BB-CC)");
        Lines("all-zero MAC is a miss",
            NetSanity.ArpMessages("10.0.2.50", "00-00-00-00-00-00", Array.Empty<NetSanity.Neighbor>()),
            "WARNING: nothing answered ARP for 10.0.2.50 on the LAN - no host at that IP.",
            "No Beijer panel (OUI 00:50:6C) in the ARP table.");
        Lines("Beijer MAC",
            NetSanity.ArpMessages("10.0.2.10", "00:50:6c:00:bb:86", mixed),
            "Beijer panel found at 10.0.2.10 (00-50-6C-00-BB-86)");
        Lines("older Beijer OUI is still the panel",
            NetSanity.ArpMessages("10.0.2.20", "001277aabbcc", null),
            "Beijer panel found at 10.0.2.20 (00-12-77-AA-BB-CC)");
        Lines("some other machine answered",
            NetSanity.ArpMessages("10.0.2.50", "11-22-33-44-55-66", beijer),
            "WARNING: 10.0.2.50 answered ARP as 11-22-33-44-55-66, which is not a Beijer panel (OUI 00:50:6C).");

        uint panel = NetSanity.ParseV4("10.0.2.10");
        Check("ARP on a physical NIC", NetSanity.WantsArp(panel, lan, direct));
        Check("no ARP when the route uses a gateway", !NetSanity.WantsArp(NetSanity.ParseV4("10.0.0.10"), lan, viaGw));
        Check("no ARP on a VPN adapter", !NetSanity.WantsArp(NetSanity.ParseV4("100.64.0.2"),
            new List<NetSanity.Iface> { Nic("Tailscale", "100.64.0.1", 10, 12, lan: false) }, Route(NetSanity.RouteDirect, null, 12)));
        Check("direct route with no interface still wants ARP", NetSanity.WantsArp(panel, Array.Empty<NetSanity.Iface>(), direct));

        Console.WriteLine(failed == 0 ? $"ok {passed}" : $"{failed} failed, {passed} passed");
        return failed == 0 ? 0 : 1;
    }
}
