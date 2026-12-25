using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthNav;

namespace RynthNav.RouteTests;

// Vendors the Atlas doesn't have (CustomVendors.cs, 2026-12-21): learned when a shop opens, per server, found by the
// Atlas's own searches, and merged between clients with the newest change winning.
internal static partial class Program
{
    private static void RunCustomVendors()
    {
        Run(nameof(VendorLearned), VendorLearned);
        Run(nameof(VendorJoinsTheAtlas), VendorJoinsTheAtlas);
        Run(nameof(VendorForgetAndMerge), VendorForgetAndMerge);
    }

    private static readonly Atlas VendorWorld = Atlas.Parse(
        "{\"locations\":[{\"id\":1,\"name\":\"Holtburg\",\"type\":\"Town\",\"cell\":\"A9B40019\",\"place\":\"outdoor\",\"ns\":42.1,\"ew\":33.6}," +
        "{\"id\":2,\"name\":\"Shopkeeper Renald\",\"type\":\"Vendor\",\"wcid\":700,\"cell\":\"A9B40105\",\"place\":\"building\",\"ns\":42.0,\"ew\":33.5}," +
        "{\"id\":3,\"name\":\"Barkeep Devra\",\"type\":\"Vendor\",\"wcid\":701,\"cell\":\"00070114\",\"place\":\"dungeon\"}]," +
        "\"recalls\":[{\"spell\":5,\"name\":\"Some Recall\",\"ns\":1.0,\"ew\":1.0}]}");

    private static VendorSeen See(CustomVendorStore s, string server, string name, uint wcid, uint cell, bool onMap, double ns, double ew, DateTime at, double x = 10) =>
        s.Saw(server, name, wcid, cell, x, 20, 1, onMap, ns, ew, VendorWorld, at, out _);

    private static void VendorLearned()
    {
        var s = new CustomVendorStore();
        Check(See(s, "S", "Shopkeeper Renald", 700, 0xA9B40105, true, 42.0, 33.5, T0) == VendorSeen.BuiltIn, "one the Atlas has isn't learned");
        Check(See(s, "S", "Renald Renamed", 700, 0xA9B40105, true, 42.01, 33.5, T0) == VendorSeen.BuiltIn, "nor the same creature under another name");
        Check(See(s, "S", "Barkeep Devra", 0, 0x00070120, false, 0, 0, T0) == VendorSeen.BuiltIn, "nor one the Atlas has in that dungeon");
        Check(s.Version == 0 && s.For("S").Count == 0, "nothing to save");
        Check(See(s, "S", "Shopkeeper Renald", 700, 0x11110105, true, -20, -20, T0) == VendorSeen.Added, "the same name somewhere else is another vendor");
        Check(See(s, "S", "Token Trader", 9000, 0xA9B40019, true, 42.1, 33.6, T0) == VendorSeen.Added, "a new one is learned");
        int v = s.Version;
        Check(See(s, "S", "Token Trader", 9000, 0xA9B40019, true, 42.1, 33.6, T0.AddDays(1)) == VendorSeen.Known && s.Version == v, "opened again: nothing to save");
        Check(See(s, "S", "Token Trader", 9000, 0xA9B40019, true, 42.12, 33.6, T0.AddDays(2), x: 14) == VendorSeen.Known && s.Version > v && s.For("S").Count == 2, "moved a little: its spot is updated");
        Check(See(s, "S", "Pit Trader", 9001, 0x01230105, false, 0, 0, T0) == VendorSeen.Added, "one in a dungeon too");
        Check(s.For("Other").Count == 0 && s.For("s").Count == 3, "each server has its own");
    }

    private static void VendorJoinsTheAtlas()
    {
        var s = new CustomVendorStore();
        See(s, "S", "Token Trader", 9000, 0xA9B40019, true, 42.1, 33.6, T0);
        See(s, "S", "Pit Trader", 9001, 0x01230105, false, 0, 0, T0);
        List<AtlasLocation> mine = s.Locations("S");
        Atlas a = VendorWorld.With(mine);
        Check(a.Locations.Count == 5 && VendorWorld.Locations.Count == 3 && a.Recalls.Count == 1, "added to a copy");
        Check(a.FindBest("token trader", false, 0, 0) is { Type: "Vendor", OnMap: true } f && f.Ns == 42.1, "go / arrow find it by name");
        Check(a.Search("trader", "Vendor", 10).Count == 2, "the search lists both");
        Check(a.FindInside("Pit Trader") is { Cell: "01230105" }, "the one in a dungeon is found as someone inside");
        Check(a.ById(CustomVendorStore.FirstId)?.Name == "Token Trader" && a.ById(2)?.Name == "Shopkeeper Renald", "ids don't collide");
        Check(VendorWorld.FindBest("token trader", false, 0, 0) == null, "another server doesn't have it");
    }

    private static void VendorForgetAndMerge()
    {
        var a = new CustomVendorStore();
        See(a, "S", "Token Trader", 9000, 0xA9B40019, true, 42.1, 33.6, T0);
        See(a, "S", "Gem Trader", 9002, 0xA9B40020, true, 50, 50, T0);
        CustomVendorStore b = CustomVendorStore.Parse(a.Serialize());
        Check(b.For("S").Count == 2 && b.Serialize() == a.Serialize(), "saved and read back the same");
        Check(b.Version == 0, "loading isn't a change");

        Check(a.Forget("S", "token trader", T0.AddHours(1)) == 1 && a.For("S").Count == 1, "forgotten by name");
        a.MergeFrom(b);
        Check(a.For("S").Count == 1, "another client's older copy doesn't bring it back");
        b.MergeFrom(CustomVendorStore.Parse(a.Serialize()));
        Check(b.For("S").Count == 1, "and the other client forgets it too");
        Check(See(b, "S", "Token Trader", 9000, 0xA9B40019, true, 42.1, 33.6, T0.AddHours(2)) == VendorSeen.Added, "opening the shop again learns it again");
        a.MergeFrom(CustomVendorStore.Parse(b.Serialize()));
        Check(a.For("S").Count == 2, "which the first client takes in");
        Check(a.Forget("S", "trader", T0.AddHours(3)) == 2 && a.Forget("S", "nobody", T0) == 0, "part of a name forgets all it matches");
        Check(b.Clear("S", T0.AddHours(3)) == 2 && b.For("S").Count == 0, "clear");
        Check(CustomVendorStore.Parse("# note\nbroken\tline\n\nS\t\t1\tZZ\n").For("S").Count == 0, "bad lines are skipped");
    }
}
