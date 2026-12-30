using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Raycasting;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// 2026-12-24: "make sure it never attacks something behind a wall. I think sometimes it fires the next
// attack off so quickly it doesn't even have time to check". The look right before each attack
// (CombatManager.LastLook.cs) and the watch on the shots the server repeats by itself.
internal static class LastLookTests
{
    private const uint Player = 0x50000181;
    private const uint Lb = 0x11BA0000;
    private const uint Mob = 0x802307C1, Mob2 = 0x802307C2, Bow = 0x80000C01, Arrows = 0x80000C02;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("last look: a wall that comes between after the scan stops the arrow, the bolt and the swing; clear again, it goes at once", WallAfterScan);
        r.Add("last look: an arc the wall stops isn't sent on a verdict from before", StaleArc);
        r.Add("last look: the bow's own repeats are cancelled at the first look that finds a wall", RepeatsStopped);
        r.Add("last look: and for a target combat has let go, with combat off, or while another activity has the tick", RepeatsStoppedAnyway);
        r.Add("last look: nothing is attacked while the walls are still being read after login; Enable Raycasting off doesn't wait", WallsLoading);
        r.Add("no game files: a monster nothing hurts is given up on after the no-progress time, as with the files; not while they are being read", NoFilesNoProgress);
        r.Add("no game files: chat says which files are missing and where they go; a broken file is said differently", NoFilesSaid);
        r.Add("no game files: spells that land nothing are counted, not while the files are being read", NoFilesNoDamageCasts);
        r.Add("last look: a position that can't be read is no clear line", UnknownIsNotClear);
        r.Add("last look: a monster held at the last look again and again is left out 5 s, not stood in front of", HeldTooLong);
        r.Add("portal in mid-fight: the seconds nothing can be sent are no stall, and the monster in front is no ghost", PortalIsNoStall);
    }

    private sealed class Rig : IDisposable
    {
        public readonly LegacyUiSettings S;
        public readonly CombatManager C;
        public double Ms;
        private static readonly DateTime T0 = new(2026, 12, 24, 20, 0, 0);
        /// <summary>What a look finds: (monster, how many looks this tick had before).</summary>
        public Func<int, int, bool> Wall = (_, _) => false;
        public int Looks;
        public Action? EachTick;

        public Rig(int mode, bool second = false, MonsterRule? rule = null)
        {
            FakeHost.Reset();
            RynthClock.TestNow = () => T0.AddMilliseconds(Ms);
            FakeHost.WeaponCalls = true; FakeHost.AttackSendCalls = true; FakeHost.CancelAttackCalls = true; FakeHost.CombatModeCalls = true;
            FakeHost.CombatModeValue = mode;
            Place(Player, "Me", 96, 96, 0);
            Place(Mob, "Drudge", 96, mode == CombatMode.Melee ? 98.2f : 108, 0x10);
            if (second) Place(Mob2, "Drudge", 99, 112, 0x10);
            FakeHost.PlayerPose = (Lb | 0x36, 96f, 96f, 0f);
            foreach (string n in new[] { "Flame Bolt VI", "Flame Arc VI" })
                foreach (var row in SpellTable.Named(n)) FakeHost.Spellbook.Add((uint)row.Id);
            FakeHost.Skills[(Player, 34)] = (300, 2);   // War Magic
            bool bow = mode == CombatMode.Missile;
            if (bow)
            {
                FakeHost.EquippedCalls = true;
                foreach (var (id, name, slot) in new[] { (Bow, "Longbow", 0x00400000), (Arrows, "Arrow", 0x00800000) })
                {
                    FakeHost.Names[id] = name; FakeHost.ItemTypes[id] = 0x100;
                    FakeHost.Ints[(id, 9)] = slot; FakeHost.Ints[(id, 10)] = slot; FakeHost.Ints[(id, 50)] = 1;
                    FakeHost.Equipped[id] = (uint)slot;
                }
                FakeHost.Ints[(Bow, 51)] = 2; FakeHost.Ints[(Arrows, 12)] = 100; FakeHost.Ints[(Arrows, 11)] = 250;
            }
            EquippedState.Invalidate();
            S = new LegacyUiSettings
            {
                MonsterRange = 50, IsMacroRunning = true, EnableCombat = true, UseNativeAttack = false, MeleeThroughWalls = false,
                MonsterRules = new List<MonsterRule> { rule ?? new() { Name = "Default", DamageType = "Fire", UseBolt = true } },
                MinSkillLevelTier1 = 0, MinSkillLevelTier2 = 0, MinSkillLevelTier3 = 0, MinSkillLevelTier4 = 0,
                MinSkillLevelTier5 = 0, MinSkillLevelTier6 = 0, MinSkillLevelTier7 = 10000, MinSkillLevelTier8 = 10000,
            };
            if (bow) S.ItemRules = new List<ItemRule> { new() { Id = unchecked((int)Bow), Name = "Longbow", Element = "", ElementSource = "", Action = "Weapon" } };
            var host = FakeHost.Create(Player);
            var ids = new List<uint> { Mob };
            if (second) ids.Add(Mob2);
            if (bow) { ids.Add(Bow); ids.Add(Arrows); }
            C = new CombatManager(host, S, FakeHost.MakeCache(host, Player, ids));
            C.SetPlayerId(Player);
            C.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
            var skills = new CharacterSkills(host);
            skills.SetPlayerId(Player);
            C.SetCharacterSkills(skills);
            var spells = new SpellManager(host, S);
            spells.InitializeNatively();
            spells.SetCharacterSkills(skills);
            spells.RefreshKnownSpells();
            C.SetSpellManager(spells);
            C.Vitals = new PlayerVitalsCache { MaxHealth = 200, CurrentHealth = 200, MaxStamina = 200, CurrentStamina = 200, MaxMana = 300, CurrentMana = 300 };
            C.LosBlockedOverride = id => Wall(id, Looks++);
        }

        public void Dispose() { RynthClock.TestNow = null; EquippedState.Invalidate(); }

        public int Sent => FakeHost.AttackCalls.Count + FakeHost.Casts.Count;
        public DateTime LastAttack => (DateTime)typeof(CombatManager).GetField("lastAttackCmd", Any)!.GetValue(C)!;

        /// <summary>One tick, 60 ms on: every tick scans.</summary>
        public void Tick()
        {
            Ms += 60;
            Looks = 0;
            EachTick?.Invoke();
            S.BotAction = "Combat";
            C.OnHeartbeat();
        }

        public bool Until(Func<bool> done, int ticks = 200)
        {
            for (int i = 0; i < ticks; i++) { Tick(); if (done()) return true; }
            return false;
        }

        public string Why() => C.LastCombatSkipReason + " | " + string.Join(" | ", FakeHost.Logs.TakeLast(8));
    }

    private static void Place(uint id, string name, float x, float y, uint type)
    {
        FakeHost.Names[id] = name;
        FakeHost.Positions[id] = (Lb | 0x36, x, y, 0f);
        if (type != 0) FakeHost.ItemTypes[id] = type;
    }

    private static readonly (int Mode, string Name)[] Ways = { (CombatMode.Missile, "bow"), (CombatMode.Magic, "bolt"), (CombatMode.Melee, "swing") };

    // The hop test (GameTests/Scenarios/walls-hop.psd1, 2026-12-24): 6.7 s of portal space in mid-fight counted as "no
    // swings", the re-issue went out as it ended, and 1.5 s later four monsters in plain view were ghosts for 3 minutes.
    private static void PortalIsNoStall()
    {
        try
        {
            foreach (var (mode, how) in new[] { (CombatMode.Missile, "bow"), (CombatMode.Melee, "swing") })
            {
                using var rig = new Rig(mode);
                rig.Wall = (_, _) => false;
                Check.True(rig.Until(() => rig.Sent > 0), how + ": the fight starts: " + rig.Why());
                FakeHost.Portaling = true;
                rig.Until(() => false, 112);
                FakeHost.Portaling = false;
                rig.Until(() => false, 50);
                Check.False(FakeHost.Logs.Any(l => l.Contains("[StallWatch] step")), how + ": no stall 3 s after landing");
                Check.False(rig.C.Ghosts.IsGhost(unchecked((int)Mob)), how + ": and no ghost");
                // Still no swing long after: the watchdog goes to work as ever.
                Check.True(rig.Until(() => FakeHost.Logs.Any(l => l.Contains("[StallWatch] step 1")), 300), how + ": a real stall is still seen: " + rig.Why());
            }
        }
        finally { FakeHost.Portaling = false; }
    }

    private static void WallAfterScan()
    {
        foreach (var (mode, how) in Ways)
        {
            using var rig = new Rig(mode);
            rig.Wall = (_, before) => before > 0;   // the scan's look is clear, the next one isn't
            // Under the 2 s after which it is left out.
            Check.False(rig.Until(() => rig.Sent > 0, 25), how + ": nothing goes out");
            Check.True(FakeHost.Logs.Any(l => l.Contains("attack held at 0x802307C1")), how + ": the attack came to the last look: " + rig.Why());
            Check.Eq(rig.LastAttack, DateTime.MinValue, how + ": a held attack doesn't start the attack interval");
            rig.Wall = (_, _) => false;
            Check.True(rig.Until(() => rig.Sent > 0, 3), how + ": clear again, it goes: " + rig.Why());
        }
    }

    private static void StaleArc()
    {
        using var rig = new Rig(CombatMode.Magic, rule: new MonsterRule { Name = "Default", DamageType = "Fire", UseArc = true, UseBolt = true });
        int asked = 0;
        rig.C.ArcBlockedOverride = _ => asked++ > 0;   // clear when the shape is chosen, a wall by the time it goes
        Check.True(rig.Until(() => rig.Sent > 0), "something is cast: " + rig.Why());
        Check.True(asked > 1, "the arc was judged again as it went out");
        Check.False(CombatManager.IsArcSpell(FakeHost.Casts[0].SpellId), "and it isn't the arc: " + SpellTable.ById(FakeHost.Casts[0].SpellId)?.Name);

        Check.True(CombatManager.IsArcSpell(SpellTable.Named("Flame Arc VI").First().Id), "an arc by name");
        Check.False(CombatManager.IsArcSpell(SpellTable.Named("Flame Bolt VI").First().Id), "a bolt isn't");
    }

    private static void RepeatsStopped()
    {
        using var rig = new Rig(CombatMode.Missile);
        Check.True(rig.Until(() => rig.Sent > 0), "the bow shoots: " + rig.Why());
        int cancels = FakeHost.CancelAttacks, sent = rig.Sent;
        rig.Tick();
        Check.Eq(FakeHost.CancelAttacks, cancels, "in sight: the server goes on shooting");
        rig.Wall = (_, _) => true;
        rig.Tick();
        Check.Eq(FakeHost.CancelAttacks, cancels + 1, "cancelled at the first look behind the wall");
        for (int i = 0; i < 20; i++) rig.Tick();
        Check.Eq(FakeHost.CancelAttacks, cancels + 1, "once");
        Check.Eq(rig.Sent, sent, "and nothing new is shot");
        rig.Wall = (_, _) => false;
        Check.True(rig.Until(() => rig.Sent > sent), "in sight again: it shoots again: " + rig.Why());
    }

    private static void RepeatsStoppedAnyway()
    {
        void Case(string what, Action<Rig> then)
        {
            using var rig = new Rig(CombatMode.Missile, second: true);
            rig.S.MonsterRange = 50;
            Check.True(rig.Until(() => rig.Sent > 0), what + ": the bow shoots");
            int shotAt = unchecked((int)FakeHost.AttackCalls[^1].Target);
            int cancels = FakeHost.CancelAttacks;
            rig.Wall = (id, _) => id == shotAt;
            then(rig);
            Check.Eq(FakeHost.CancelAttacks, cancels + 1, what + ": cancelled");
        }
        Case("let go", rig => { rig.C.activeTargetId = 0; rig.Tick(); });
        Case("combat off", rig => { rig.S.EnableCombat = false; rig.Tick(); });
        Case("another activity", rig => { rig.Ms += 60; rig.C.StopShotsIntoWalls(); });   // what KeepThreatScanFresh calls
    }

    private static void WallsLoading()
    {
        foreach (var (mode, how) in Ways)
        {
            using var rig = new Rig(mode);
            rig.C.LosBlockedOverride = null;
            rig.S.EnableRaycasting = true;
            bool loading = true;
            rig.C.WallsLoading = () => loading;
            Check.False(rig.Until(() => rig.Sent > 0, 50), how + ": nothing for 3 s of loading");
            loading = false;
            Check.True(rig.Until(() => rig.Sent > 0, 3), how + ": loaded, it goes, without waiting: " + rig.Why());
        }
        using var off = new Rig(CombatMode.Missile);
        off.C.LosBlockedOverride = null;
        off.S.EnableRaycasting = false;
        off.C.WallsLoading = () => true;
        Check.True(off.Until(() => off.Sent > 0), "the player turned the check off: " + off.Why());
    }

    // rynth-host for a client on a PC without Asheron's Call: the raycast never loads, which read as "still
    // warming up" for the whole session, and the monster behind a wall was attacked for good.
    private static void NoFilesNoProgress()
    {
        foreach (var (mode, how) in Ways)
        {
            using var rig = new Rig(mode);
            rig.C.LosBlockedOverride = null;
            rig.S.EnableRaycasting = true;
            rig.S.TargetNoProgressTimeoutSec = 4;   // before the stall watchdog and the out-of-reach check have their say
            rig.S.BlacklistAttempts = 1000;   // only the no-progress time may end it
            rig.C.WallsLoading = () => false;
            rig.EachTick = () => rig.C.OnServerObjectUpdate(Mob);   // the server talks about it: no ghost
            bool GaveUp() => FakeHost.Chat.Any(l => l.Contains("No progress on", StringComparison.Ordinal));
            Check.True(rig.Until(() => rig.Sent > 0), how + ": without the files it still attacks: " + rig.Why());
            Check.False(rig.Until(GaveUp, 45), how + ": not after 2.7 s");
            Check.True(rig.Until(GaveUp, 45), how + ": given up after 4 s of no damage: " + rig.Why());

            using var slow = new Rig(mode);
            slow.C.LosBlockedOverride = null;
            slow.S.EnableRaycasting = true;
            slow.S.TargetNoProgressTimeoutSec = 4;
            slow.C.WallsLoading = () => true;
            slow.EachTick = () => slow.C.OnServerObjectUpdate(Mob);
            Check.False(slow.Until(GaveUp, 300), how + ": still being read after 18 s: the monster isn't blamed");
        }
    }

    private static void NoFilesSaid()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "no-files-test");
        Directory.CreateDirectory(dir);
        string cell = Path.Combine(dir, "client_cell_1.dat"), portal = Path.Combine(dir, "client_portal.dat");
        File.Delete(cell); File.Delete(portal);
        string Said()
        {
            var geo = new GeometryLoader();
            Check.False(geo.Initialize(dir), "not loaded");
            return string.Join("\n", RynthAiPlugin.NoWallsLines(geo));
        }
        Check.True(Said().Contains("weren't found", StringComparison.Ordinal), "an empty folder: not found");
        File.WriteAllBytes(portal, new byte[16]);
        string s = Said();
        Check.True(s.Contains("client_portal.dat and client_cell_1.dat", StringComparison.Ordinal), "only one of them: names both: " + s);
        File.WriteAllBytes(cell, new byte[16]);
        s = Said();
        Check.True(s.Contains("couldn't be read", StringComparison.Ordinal), "there but broken: another line: " + s);
        Directory.Delete(dir, true);
    }

    private static void NoFilesNoDamageCasts()
    {
        int Dropped(bool loading)
        {
            using var rig = new Rig(CombatMode.Magic);
            rig.S.EnableRaycasting = true;
            rig.S.BlacklistAttempts = 3;
            rig.S.BlacklistCastSettleMs = 0;
            rig.C.WallsLoading = () => loading;
            rig.C.EngageForTest(unchecked((int)Mob));
            for (int i = 0; i < 6; i++) { rig.Ms += 1000; rig.C.RecordOffensiveCast(unchecked((int)Mob)); }
            return FakeHost.Chat.Count(l => l.Contains("casts with no damage", StringComparison.Ordinal));
        }
        Check.Eq(Dropped(loading: false), 1, "no files: three casts that land nothing set it aside");
        Check.Eq(Dropped(loading: true), 0, "while they are being read: not counted");
    }

    private static void UnknownIsNotClear()
    {
        FakeHost.Reset();
        Place(Player, "Me", 96, 96, 0);
        FakeHost.PlayerPose = (Lb | 0x36, 96f, 96f, 0f);
        var host = FakeHost.Create(Player);
        var geo = new GeometryLoader();
        typeof(GeometryLoader).GetField("_initialized", Any)!.SetValue(geo, true);
        var fsm = new TargetingFSM(geo, new BlacklistManager());
        fsm.IsTargetBlocked(host, Mob, TargetingFSM.AttackType.Linear, out var d);
        Check.True(d.Unknown, "the monster's position isn't known: line");
        fsm.IsMagicArcBlocked(host, Mob, out d);
        Check.True(d.Unknown, "arc");
        fsm.MaxScanDistanceMeters = 60;
        fsm.IsPathBlocked(Lb | 0x36, new Vector3(3300, 100, 0), new Vector3(3370, 100, 0), TargetingFSM.AttackType.BowArc, out d);
        Check.True(d.Unknown, "farther than it looks");
    }

    private static void HeldTooLong()
    {
        using var rig = new Rig(CombatMode.Missile, second: true);
        int near = unchecked((int)Mob);
        rig.Wall = (id, before) => id == near && before > 1;   // the scan looks at both, then the last look
        Check.True(rig.Until(() => FakeHost.AttackCalls.Any(a => a.Target == Mob2), 200), "the other monster gets its turn: " + rig.Why());
        Check.False(FakeHost.AttackCalls.Any(a => a.Target == Mob), "never the one behind the wall");
    }
}
