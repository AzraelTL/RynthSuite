using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.PluginCore;
using RynthCore.PluginSdk.Net;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

/// <summary>Follow's fellowship leader (RynthAiPlugin.Fellowship.cs) and the Nav window's Follow tab.</summary>
internal static class FollowLeaderTests
{
    public static void Register(Runner r)
    {
        r.Add("follow: the fellowship leader comes from the server's fellowship events (rynth-host has no client memory)", FollowLeaderFromEvents);
        r.Add("nav panel: the Follow tab knows players: the one selected, who is around", FollowTabKnowsPlayers);
    }

    // 12-17 (in a fellowship led by another character, on Mattekar): RynthAi said "not in a fellowship", because it only read the
    // retail client's memory. The leader now comes from the server's fellowship events on every client (the memory only until
    // the first event of a login), and goes with a disband, our own quit or a logout.
    private static void FollowLeaderFromEvents()
    {
        FakeHost.Reset(); FakeHost.Create(playerId: 0x50000005);
        var plugin = new RynthAiPlugin();
        var any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        typeof(RynthPluginBase).GetMethod("Attach", any)!.Invoke(plugin, new object[] { FakeHost.LastApi });
        Check.Eq(plugin.FellowshipLeaderId(), 0u, "no fellowship yet: no leader");
        plugin.NoteFellowshipEvent(GameEventType.FellowshipFullUpdate, FullUpdate(0x50000006, (0x50000006, "Fellow Leader"), (0x50000005, "Fellow Tester")));
        Check.Eq(plugin.FellowshipLeaderId(), 0x50000006u, "the leader from the full update");
        plugin.NoteFellowshipEvent(GameEventType.FellowshipDisband, Array.Empty<byte>());
        Check.Eq(plugin.FellowshipLeaderId(), 0u, "disbanded: no leader");
        plugin.NoteFellowshipEvent(GameEventType.FellowshipFullUpdate, FullUpdate(0x50000005, (0x50000005, "Fellow Tester")));
        Check.Eq(plugin.FellowshipLeaderId(), 0x50000005u, "we lead: the id is ours (follow leaves it alone)");
        plugin.OnLogout();
        Check.Eq(plugin.FellowshipLeaderId(), 0u, "after a logout nothing is kept: the next login's events say");
        plugin.NoteFellowshipEvent(GameEventType.FellowshipFullUpdate, FullUpdate(0x50000006, (0x50000006, "Fellow Leader"), (0x50000005, "Fellow Tester")));
        plugin.NoteFellowshipEvent(GameEventType.FellowshipQuit, BitConverter.GetBytes(0x50000005u));
        Check.Eq(plugin.FellowshipLeaderId(), 0u, "we quit: no leader");
    }

    /// <summary>A 0x02BE body as the server sends it: the fellows table, name, leader, four flags, empty departed and lock tables.</summary>
    private static byte[] FullUpdate(uint leader, params (uint Id, string Name)[] members)
    {
        var b = new List<byte>();
        void U16(int v) => b.AddRange(BitConverter.GetBytes((ushort)v));
        void U32(uint v) => b.AddRange(BitConverter.GetBytes(v));
        void Str(string s) { byte[] e = System.Text.Encoding.Latin1.GetBytes(s); U16(e.Length); b.AddRange(e); for (int i = (4 - ((2 + e.Length) & 3)) & 3; i > 0; i--) b.Add(0); }
        U16(members.Length); U16(16);
        foreach (var (id, name) in members) { U32(id); for (int i = 0; i < 9; i++) U32(100); U32(1); Str(name); }
        Str("Fellows"); U32(leader); U32(1); U32(1); U32(1); U32(0);
        U16(0); U16(0); U16(0); U16(0);
        return b.ToArray();
    }

    private static NavBridgePayload Panel(DunRouteTests.Rig rig)
    {
        var p = new NavBridgePayload();
        rig.Call("FillNavPanelState", p);
        return p;
    }

    /// <summary>The Follow tab: the fellowship leader, whoever is selected and who is around, with players as the game sends
    /// them (creatures by type: the cache files them as Monster, and the tab knew none of them, 2026-12-20).</summary>
    private static void FollowTabKnowsPlayers()
    {
        const uint Friend = 0x50000077, MobA = 0x80E0F001;
        var rig = new DunRouteTests.Rig("NavProfiles-follow-tab");
        FakeHost.Positions[(uint)rig.Get("_playerId")!] = FakeHost.PlayerPose;
        FakeHost.Names[Friend] = "Fellow Leader";
        FakeHost.ItemTypes[Friend] = 0x10;
        FakeHost.Positions[Friend] = FakeHost.PlayerPose;
        FakeHost.Names[MobA] = "West Mob";
        FakeHost.ItemTypes[MobA] = 0x10;
        FakeHost.Positions[MobA] = FakeHost.PlayerPose;
        var cache = (WorldObjectCache)rig.Get("_objectCache")!;
        cache.OnCreateObject(Friend); cache.OnCreateObject(MobA);
        for (int i = 0; i < 5; i++) cache.Tick();

        FakeHost.SelectedItem = MobA;
        Check.Eq(Panel(rig).SelectedName, "", "a monster selected: nobody to follow");
        FakeHost.SelectedItem = Friend;
        var p = Panel(rig);
        Check.Eq(p.SelectedName, "Fellow Leader", "a player selected: offered by name");
        Check.Eq(string.Join(",", p.Nearby.Select(n => n.Name)), "Fellow Leader", "who is around: the player, not the monster");
        Check.Eq(p.LeaderName, "", "no fellowship: no leader");
        rig.P.HandleNavPanelCommand(new NavCommand { Cmd = "follow", Text = "target" });
        Check.True(rig.S.FollowMode && rig.S.FollowNamedTargetId == Friend, "Follow with them selected: on, after them");
    }
}
