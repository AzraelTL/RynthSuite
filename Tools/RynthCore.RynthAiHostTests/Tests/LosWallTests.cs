using System;
using System.Collections.Generic;
using System.Reflection;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.RynthAi.Raycasting;
using RynthCore.PluginCore;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// 2026-12-23: shots into walls. A mesh is a whole building or room, and only its nearest hit came back: a
// railing or jamb inside the near skip hid every wall behind it. A wall under 0.5 m in front was passed over.
// A target dropped behind a wall kept the server's repeating missile attack. The arc test flew settings the
// server doesn't (magic 10 m/s; a fixed bow speed whatever the bow). The collision polygons AC doesn't draw
// are Tools/RynthCore.LosProof's UndrawnWalls (they need the dats).
internal static class LosWallTests
{
    private const uint Player = 0x50000180;
    private const uint Lb = 0x11BA0000;
    private const uint Mob = 0x802307B1, Bow = 0x80000B01, Arrows = 0x80000B02;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("los walls: a near hit doesn't hide a farther wall of the same mesh (line and arc)", NearHitSameMesh);
        r.Add("los walls: a wall 0.3 m in front of the character blocks", WallCloseInFront);
        r.Add("los walls: melee at a target behind a wall gets the server's attack cancelled; one short gap doesn't (a bow's: LastLookTests)", WalledCancel);
        r.Add("los walls: a shot passing a corner closer than its own size is blocked (line and arc)", CornerClip);
        r.Add("los walls: a wall the server places stands in the way of others, not of a shot at itself", LiveWall);
        r.Add("los walls: only the fort's own walls are given its shape, not other creatures named Wall or a broken one", FortWallsOnly);
        r.Add("los walls: a fort wall is a target like any monster: picked and attacked with melee, arrows and spells", FortWallFought);
        r.Add("los walls: the ground inside a building's room is no hill", GroundInRoom);
        r.Add("los arcs: an arc spell flies 40 m/s for a setting of 10 or 25; a higher one is kept", MagicSpeed);
        r.Add("los heights: a shot leaves and lands by the two bodies' heights, as the server has it; not known, 1 m up", ShotHeights);
        r.Add("los heights: an arrow at a small monster meets the low wall 1 m up passed over; one lobbed over a wall is clear", LowWall);
        r.Add("los arcs: Use Fast Missiles flies a fifth faster and lower, never over the cap", FastMissiles);
        r.Add("los arcs: an arrow always flies its arc: there is no setting, and an older profile's off is ignored", NoArcSetting);
        r.Add("los arcs: the wielded bow's MaximumVelocity is the launch speed when the client knows it", BowSpeed);
    }

    // A wall across the x axis at x, 4 m wide and 3 m high, as two triangles.
    private static IEnumerable<Vector3> Wall(float x)
    {
        var a = new Vector3(x, -2, 0); var b = new Vector3(x, 2, 0);
        var c = new Vector3(x, 2, 3); var d = new Vector3(x, -2, 3);
        return new[] { a, b, c, a, c, d };
    }

    private static List<BoundingVolume> Mesh(params float[] walls)
    {
        var tris = new List<Vector3>();
        foreach (float x in walls) tris.AddRange(Wall(x));
        return new List<BoundingVolume>
        {
            new() { Type = BoundingVolume.VolumeType.TriangleMesh, MeshTriangles = tris.ToArray(),
                    Min = new Vector3(walls[0], -2, 0), Max = new Vector3(12, 2, 3), NoAabbFallback = true },
        };
    }

    private static void NearHitSameMesh()
    {
        var from = new Vector3(0, 0, 1); var to = new Vector3(10, 0, 1);
        var both = Mesh(0.1f, 6f);
        Check.True(RaycastEngine.IsLinearPathBlocked(from, to, both), "one ray: the wall at 6 m");
        Check.True(RaycastEngine.IsLinearPathBlocked(from, to, both, multiRay: true), "five rays: the wall at 6 m");
        Check.True(RaycastEngine.IsBallisticArcBlocked(from, to, 40f, 0f, both, out var det), "the arc: the wall at 6 m");
        Check.True(det.HitAlong > 5f, "and reports that wall, not the near one");
    }

    private static void WallCloseInFront()
    {
        var from = new Vector3(0, 0, 1); var to = new Vector3(10, 0, 1);
        Check.True(RaycastEngine.IsLinearPathBlocked(from, to, Mesh(0.3f)), "straight line");
        Check.True(RaycastEngine.IsBallisticArcBlocked(from, to, 40f, 0f, Mesh(0.3f), out _), "arc");
        Check.False(RaycastEngine.IsLinearPathBlocked(from, to, Mesh(0.1f)), "what the body stands in is still passed over");
    }

    // Shots along the wall's end (it spans y -2..2): 5 cm past it a 0.1 m arrow hits, 20 cm past it doesn't.
    private static void CornerClip()
    {
        var fsm = new TargetingFSM(new GeometryLoader(), new BlacklistManager());
        var shot = typeof(TargetingFSM).GetMethod("ShotTest", Any)!;
        var lob = typeof(TargetingFSM).GetMethod("ArcTest", Any)!;
        foreach (var (y, blocked) in new[] { (2.05f, true), (-2.05f, true), (2.2f, false) })
        {
            var from = new Vector3(0, y, 1); var to = new Vector3(10, y, 1);
            var args = new object[] { from, to, Mesh(6f), false, default(TargetingFSM.LosDetail), false };
            Check.Eq((bool)shot.Invoke(fsm, args)!, blocked, $"straight, {y} across");
            var arc = MissileBallistics.Solve(from.X, from.Y, from.Z, to.X, to.Y, to.Z, 25f);
            args = new object[] { from, to, arc, Mesh(6f), default(TargetingFSM.LosDetail) };
            Check.Eq((bool)lob.Invoke(fsm, args)!, blocked, $"arc, {y} across");
        }
    }

    private static void LiveWall()
    {
        FakeHost.Reset();
        var host = FakeHost.Create(Player);
        var c = new CombatManager(host, new LegacyUiSettings(), FakeHost.MakeCache(host, Player, Array.Empty<uint>()));
        var walls = (List<(uint Id, List<BoundingVolume> Mesh)>)typeof(CombatManager).GetField("_liveWalls", Any)!.GetValue(c)!;
        typeof(CombatManager).GetField("_liveWallsAt", Any)!.SetValue(c, DateTime.MaxValue);   // no re-read
        walls.Add((Mob, Mesh(6f)));
        var forTarget = typeof(CombatManager).GetMethod("LiveWallsFor", Any)!;
        Check.True(forTarget.Invoke(c, new object[] { Bow }) is List<BoundingVolume> { Count: 1 }, "in the way of another target");
        Check.True(forTarget.Invoke(c, new object[] { Mob }) == null, "not of a shot at the wall itself");

        // The engine's heading is minus the yaw: a wall running east-west, turned to 90, runs north-south.
        var turned = CombatManager.PlacedAt(10, 20, 0, 90).TransformPoint(new Vector3(4, 0, 0));
        Check.Near(turned.X, 10, 0.01, "x");
        Check.Near(turned.Y, 16, 0.01, "y");
    }

    private static void FortWallsOnly()
    {
        FakeHost.Reset();
        Place(Mob, "Wall", 96, 98, 0x10);
        var host = FakeHost.Create(Player);
        var cache = FakeHost.MakeCache(host, Player, new[] { Mob });
        var c = new CombatManager(host, new LegacyUiSettings(), cache);
        var wo = cache[unchecked((int)Mob)]!;
        FakeHost.Wcids[Mob] = 35583;
        Check.True(c.IsFortWall(wo, 0xB89E0035), "a fort wall");
        FakeHost.Wcids[Mob] = 73183;
        Check.False(c.IsFortWall(wo, 0xB89E0035), "another creature of the name");
        FakeHost.Wcids.Remove(Mob);
        Check.True(c.IsFortWall(wo, 0xB89E0035), "class unknown, outdoors: by name");
        Check.False(c.IsFortWall(wo, 0x013E0105), "class unknown, in a dungeon");
        FakeHost.Wcids[Mob] = 35583;
        var ratios = (Dictionary<int, float>)typeof(WorldObjectCache).GetField("_healthRatios", Any)!.GetValue(cache)!;
        ratios[unchecked((int)Mob)] = 0f;
        Check.False(c.IsFortWall(wo, 0xB89E0035), "broken down");
    }

    // "As long as Rynth kills the walls?" (2026-12-23). A fort's wall is a creature: 2,000 health, immune to cold.
    private static void FortWallFought()
    {
        foreach (int mode in new[] { CombatMode.Melee, CombatMode.Missile, CombatMode.Magic })
        {
            string how = mode == CombatMode.Melee ? "melee" : mode == CombatMode.Missile ? "missile" : "magic";
            FakeHost.Reset();
            FakeHost.WeaponCalls = true; FakeHost.AttackSendCalls = true; FakeHost.CombatModeCalls = true;
            FakeHost.CombatModeValue = mode;
            Place(Player, "Me", 96, 96, 0);
            Place(Mob, "Wall", 96, mode == CombatMode.Melee ? 98.2f : 108, 0x10);
            FakeHost.Wcids[Mob] = 35583;
            FakeHost.Heights[Player] = 1.835f; FakeHost.Heights[Mob] = 6f;
            FakeHost.PlayerPose = (Lb | 0x36, 96f, 96f, 0f);
            foreach (string n in new[] { "Frost Bolt VI", "Flame Bolt VI", "Lightning Bolt VI", "Acid Stream VI" })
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
            var s = new LegacyUiSettings
            {
                MonsterRange = 50, IsMacroRunning = true, EnableCombat = true, UseNativeAttack = false,
                MonsterRules = new List<MonsterRule> { new() { Name = "Default" } },
                MinSkillLevelTier1 = 0, MinSkillLevelTier2 = 0, MinSkillLevelTier3 = 0, MinSkillLevelTier4 = 0,
                MinSkillLevelTier5 = 0, MinSkillLevelTier6 = 0, MinSkillLevelTier7 = 10000, MinSkillLevelTier8 = 10000,
            };
            if (bow) s.ItemRules = new List<ItemRule> { new() { Id = unchecked((int)Bow), Name = "Longbow", Element = "", ElementSource = "", Action = "Weapon" } };
            var host = FakeHost.Create(Player);
            var c = new CombatManager(host, s, FakeHost.MakeCache(host, Player, bow ? new[] { Mob, Bow, Arrows } : new[] { Mob }));
            c.SetPlayerId(Player);
            c.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
            var skills = new CharacterSkills(host);
            skills.SetPlayerId(Player);
            c.SetCharacterSkills(skills);
            var spells = new SpellManager(host, s);
            spells.InitializeNatively();
            spells.SetCharacterSkills(skills);
            spells.RefreshKnownSpells();
            c.SetSpellManager(spells);
            c.Vitals = new PlayerVitalsCache { MaxHealth = 200, CurrentHealth = 200, MaxStamina = 200, CurrentStamina = 200, MaxMana = 300, CurrentMana = 300 };
            var lastAttack = typeof(CombatManager).GetField("lastAttackCmd", Any)!;
            bool Hit() => FakeHost.AttackCalls.Count + FakeHost.Casts.Count > 0;
            for (int i = 0; i < 60 && !Hit(); i++)
            {
                s.BotAction = "Combat";
                lastAttack.SetValue(c, DateTime.MinValue);
                c.ScanNearbyTargets();
                c.OnHeartbeat();
            }
            Check.Eq(unchecked((uint)c.activeTargetId), Mob, how + ": the wall is the target");
            Check.True(Hit(), how + ": and attacked. " + string.Join(" | ", System.Linq.Enumerable.TakeLast(FakeHost.Logs, 8)));
            if (mode != CombatMode.Magic) continue;
            Check.Eq(FakeHost.Casts[0].Target, Mob, "the spell is at the wall");
            var frost = new HashSet<int>();
            foreach (var row in SpellTable.Named("Frost Bolt VI")) frost.Add((int)row.Id);
            Check.False(frost.Contains(FakeHost.Casts[0].SpellId), "and isn't cold, which does nothing to it");
        }
    }

    private static void ShotHeights()
    {
        void Is(TargetingFSM.AttackType type, bool arc, float me, float mob, int aim, double from, double to, string what)
        {
            var (f, t) = TargetingFSM.ShotHeights(type, arc, new TargetingFSM.BodyHeights(me, mob, aim));
            Check.Near(f, from, 0.005, what + ": leaves");
            Check.Near(t, to, 0.005, what + ": lands");
        }
        const float Me = 1.835f;
        Is(TargetingFSM.AttackType.BowArc, false, Me, 3f, 0, 1.551, 1.0, "arrow, low");
        Is(TargetingFSM.AttackType.BowArc, false, Me, 3f, 1, 1.551, 1.5, "arrow, medium");
        Is(TargetingFSM.AttackType.CrossbowArc, false, Me, 3f, 2, 1.551, 3.0, "quarrel, high");
        Is(TargetingFSM.AttackType.Linear, false, Me, 3f, -1, 1.223, 2.0, "bolt");
        Is(TargetingFSM.AttackType.MagicArc, true, Me, 3f, -1, 1.835, 2.5, "arc spell");
        Is(TargetingFSM.AttackType.Melee, false, Me, 3f, -1, 1, 1, "melee: chest to chest as before");
        Is(TargetingFSM.AttackType.BowArc, false, 0, 0, 1, 1, 1, "arrow, neither known");
        Is(TargetingFSM.AttackType.Linear, false, 0, 0, -1, 1, 1, "bolt, neither known");
        Is(TargetingFSM.AttackType.MagicArc, true, 0, 0, -1, 1.8, 1, "arc spell, neither known");
        Is(TargetingFSM.AttackType.Linear, false, Me, 0, -1, 1.223, 1, "bolt, the target not known yet");

        // From the host, for this target; the arrow's aim is the Attack Height setting, and only with a missile weapon up.
        FakeHost.Reset();
        FakeHost.WeaponCalls = true;
        FakeHost.CombatModeCalls = true;
        FakeHost.CombatModeValue = CombatMode.Missile;
        FakeHost.Heights[Player] = Me; FakeHost.Heights[Mob] = 0.6f;
        var host = FakeHost.Create(Player);
        var c = new CombatManager(host, new LegacyUiSettings { MissileAttackHeight = 2 }, FakeHost.MakeCache(host, Player, Array.Empty<uint>()));
        var aimFor = typeof(CombatManager).GetMethod("MissileAimForLos", Any)!;
        var fsm = new TargetingFSM(new GeometryLoader(), new BlacklistManager()) { MissileAimFor = id => (int)aimFor.Invoke(c, new object[] { id })! };
        Check.True(fsm.HeightsFor(host, Mob) == new TargetingFSM.BodyHeights(Me, 0.6f, 2), "both bodies, aimed high: " + fsm.HeightsFor(host, Mob));
        FakeHost.CombatModeValue = CombatMode.Magic;
        c = new CombatManager(host, new LegacyUiSettings(), FakeHost.MakeCache(host, Player, Array.Empty<uint>()));
        Check.Eq(fsm.HeightsFor(host, Mob).MissileAim, -1, "a wand up: no missile flies");
        var old = new RynthCore.PluginSdk.RynthCoreHost(new RynthCore.PluginSdk.RynthCoreApiNative { Version = 104 });
        Check.True(fsm.HeightsFor(old, Mob) == default, "an older engine: not known");
    }

    // The wall in Mesh, cut down to `high` metres.
    private static List<BoundingVolume> LowMesh(float x, float high)
    {
        var tris = new List<Vector3>();
        foreach (var v in Wall(x)) tris.Add(new Vector3(v.X, v.Y, Math.Min(v.Z, high)));
        return new List<BoundingVolume>
        {
            new() { Type = BoundingVolume.VolumeType.TriangleMesh, MeshTriangles = tris.ToArray(),
                    Min = new Vector3(x, -2, 0), Max = new Vector3(x + 0.01f, 2, high), NoAabbFallback = true },
        };
    }

    private static void LowWall()
    {
        var known = typeof(TargetingFSM).GetMethod("KnownArcTest", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Blocked(float mob, float distance, float wallAt, float wallHigh, float speed)
        {
            var (from, to) = TargetingFSM.ShotHeights(TargetingFSM.AttackType.BowArc, false, new TargetingFSM.BodyHeights(1.835f, mob, 1));
            var a = new Vector3(0, 0, from); var b = new Vector3(distance, 0, to);
            var arc = MissileBallistics.Solve(a.X, a.Y, a.Z, b.X, b.Y, b.Z, speed);
            return (bool)known.Invoke(null, new object[] { a, b, arc, LowMesh(wallAt, wallHigh), default(TargetingFSM.LosDetail) })!;
        }
        // A rat 0.5 m tall, 12 m off, a wall 0.8 m high 1 m before it: chest to chest passes over the wall.
        Check.False(RaycastEngine.IsLinearPathBlocked(new Vector3(0, 0, 1), new Vector3(12, 0, 1), LowMesh(11, 0.8f)), "the old line: clear");
        Check.True(Blocked(0.5f, 12, 11, 0.8f, 27.3f), "the arrow comes down to 0.25 m: it hits the wall");
        Check.False(Blocked(3f, 12, 11, 0.8f, 27.3f), "at a 3 m monster it goes over");
        // 40 m, a wall 2.2 m high half way: the arc is over 3 m up there, the straight line isn't.
        Check.True(RaycastEngine.IsLinearPathBlocked(new Vector3(0, 0, 1), new Vector3(40, 0, 1), LowMesh(20, 2.2f)), "the old line: blocked");
        Check.False(Blocked(1.8f, 40, 20, 2.2f, 27.3f), "the arrow flies over it");
        // Use Fast Missiles flies lower: a wall the normal arc clears stops it.
        Check.False(Blocked(1.8f, 36, 18, 3f, 27.3f), "a 3 m wall, the normal arc: over it");
        Check.True(Blocked(1.8f, 36, 18, 3f, 27.3f * 1.2f), "the lower arc of a fast missile: into it");
    }

    private static void NoArcSetting()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize("{\"UseArcs\":false,\"MonsterRange\":33}", RynthAiJsonContext.Default.LegacyUiSettings)!;
        Check.Eq((int)s.MonsterRange, 33, "the profile loads");
        Check.False(System.Text.Json.JsonSerializer.Serialize(s, RynthAiJsonContext.Default.LegacyUiSettings).Contains("UseArcs"), "and is saved without the key");
        var fsm = new TargetingFSM(new GeometryLoader(), new BlacklistManager());
        foreach (var (weapon, type) in new[] { ("Longbow", TargetingFSM.AttackType.BowArc), ("Heavy Crossbow", TargetingFSM.AttackType.CrossbowArc),
                                               ("Atlatl", TargetingFSM.AttackType.AtlatlArc), ("", TargetingFSM.AttackType.BowArc) })
            Check.Eq(fsm.DetermineAttackType(CombatMode.Missile, weapon), type, weapon);
    }

    private static void FastMissiles()
    {
        FakeHost.Reset();
        FakeHost.WeaponCalls = true;
        FakeHost.CombatModeCalls = true;
        FakeHost.CombatModeValue = CombatMode.Missile;
        Place(Player, "Me", 96, 96, 0);
        FakeHost.Names[Bow] = "Composite Bow";
        FakeHost.ItemTypes[Bow] = 0x100;
        var host = FakeHost.Create(Player);
        var c = new CombatManager(host, new LegacyUiSettings(), FakeHost.MakeCache(host, Player, new[] { Bow }));
        c.SetPlayerId(Player);
        typeof(CombatManager).GetField("_equippedWeaponId", Any)!.SetValue(c, unchecked((int)Bow));
        var use = typeof(CombatManager).GetMethod("UseWeaponLaunchSpeed", Any)!;
        var fsm = new TargetingFSM(new GeometryLoader(), new BlacklistManager());
        float Speed(double weapon, uint? options)
        {
            FakeHost.Options2 = options;
            if (weapon > 0) FakeHost.Doubles[(Bow, 26u)] = weapon; else FakeHost.Doubles.Remove((Bow, 26u));
            fsm.BowArcVelocity = 25f;
            use.Invoke(c, new object[] { fsm });
            return fsm.BowArcVelocity;
        }
        Check.Near(Speed(27.3, 0x10000), 32.76, 0.01, "on: a fifth faster");
        Check.True(fsm.WeaponSpeedKnown, "and known");
        Check.Near(Speed(27.3, 0xFFFEFFFF), 27.3, 0.01, "every other option on: the weapon's own speed");
        Check.Near(Speed(27.3, null), 27.3, 0.01, "the option not known: the weapon's own speed");
        Check.Near(Speed(45, 0x10000), 50, 0.01, "45 x 1.2 is over the cap");
        Check.Near(Speed(1, 0), 20, 0.01, "appraised as 1, a weapon with no speed of its own: the server's 20");
        Check.Near(Speed(1, 0x10000), 24, 0.01, "and a fifth faster with the option");
        Check.Near(Speed(0, 0x10000), 25, 0, "a weapon not appraised: the setting as it is");
        Check.False(fsm.WeaponSpeedKnown, "and not taken for known");
        var slow = MissileBallistics.Solve(0, 0, 1.55f, 40, 0, 0.9f, 27.3f); var fast = MissileBallistics.Solve(0, 0, 1.55f, 40, 0, 0.9f, 32.76f);
        Check.True(fast.MaxRiseAboveChord < slow.MaxRiseAboveChord * 0.75, $"the curve is lower: {fast.MaxRiseAboveChord:0.00} m against {slow.MaxRiseAboveChord:0.00} m at 40 m");
    }

    private static void GroundInRoom()
    {
        // Ground 3 m up between x = 8 and 12; both ends on the flat.
        float Ground(float x, float y) => x is > 8 and < 12 ? 3f : 0f;
        var a = new Vector3(0, 0, 1); var b = new Vector3(20, 0, 1);
        Check.True(TargetingFSM.TerrainBetween(Ground, a, b, 0, out _, out _), "a hill");
        Check.False(TargetingFSM.TerrainBetween(Ground, a, b, 0, out _, out _, (x, _, _) => x is > 7 and < 13), "the same ground inside a house");
        Check.True(TargetingFSM.TerrainBetween(Ground, a, b, 0, out _, out _, (x, _, _) => x < 10), "a house over half of it");
    }

    private static void Place(uint id, string name, float x, float y, uint type)
    {
        FakeHost.Names[id] = name;
        FakeHost.Positions[id] = (Lb | 0x36, x, y, 0f);
        if (type != 0) FakeHost.ItemTypes[id] = type;
    }

    private static void WalledCancel()
    {
        FakeHost.Reset();
        FakeHost.WeaponCalls = true;
        FakeHost.AttackSendCalls = true;
        FakeHost.CancelAttackCalls = true;
        FakeHost.CombatModeCalls = true;
        FakeHost.CombatModeValue = CombatMode.Melee;
        Place(Player, "Me", 96, 96, 0);
        Place(Mob, "Drudge", 96, 98.2f, 0x10);
        FakeHost.PlayerPose = (Lb | 0x36, 96f, 96f, 0f);
        FakeHost.HeadingDeg = 0;
        var s = new LegacyUiSettings
        {
            MonsterRange = 50, IsMacroRunning = true, EnableCombat = true, UseNativeAttack = false,
            MeleeThroughWalls = false, MonsterRules = new List<MonsterRule> { new() { Name = "Default" } },
        };
        var host = FakeHost.Create(Player);
        var c = new CombatManager(host, s, FakeHost.MakeCache(host, Player, new[] { Mob }));
        c.SetPlayerId(Player);
        c.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
        bool walled = false;
        c.LosBlockedOverride = _ => walled;
        var lastAttack = typeof(CombatManager).GetField("lastAttackCmd", Any)!;
        var lost = typeof(CombatManager).GetField("_targetLostScanTime", Any)!;
        var lastScan = typeof(CombatManager).GetField("_lastScanTime", Any)!;
        void Tick()
        {
            s.BotAction = "Combat";
            lastAttack.SetValue(c, DateTime.MinValue);
            lastScan.SetValue(c, DateTime.MinValue); // every tick rescans, however fast the ticks run
            c.ScanNearbyTargets();
            c.OnHeartbeat();
        }
        for (int i = 0; i < 40 && FakeHost.AttackCalls.Count == 0; i++) Tick();
        Check.True(FakeHost.AttackCalls.Count > 0, "the attack is on");

        int cancels = FakeHost.CancelAttacks;
        walled = true;
        Tick();
        Check.Eq(FakeHost.CancelAttacks, cancels, "one blocked look doesn't cancel");
        lost.SetValue(c, ((DateTime)lost.GetValue(c)!).AddMilliseconds(-500));
        Tick();
        Check.Eq(FakeHost.CancelAttacks, cancels + 1, "half a second behind the wall: cancelled");
        Tick();
        Check.Eq(FakeHost.CancelAttacks, cancels + 1, "once");
    }

    private static void MagicSpeed()
    {
        Check.Near(LegacyUiSettings.EffectiveMagicArcVelocity(10f), 40, 0, "10 (the slider's floor)");
        Check.Near(LegacyUiSettings.EffectiveMagicArcVelocity(25f), 40, 0, "25 (the old default)");
        Check.Near(LegacyUiSettings.EffectiveMagicArcVelocity(float.NaN), 40, 0, "nonsense");
        Check.Near(LegacyUiSettings.EffectiveMagicArcVelocity(48f), 48, 0, "a server with fast arcs");
    }

    private static void BowSpeed()
    {
        FakeHost.Reset();
        FakeHost.WeaponCalls = true;
        FakeHost.CombatModeCalls = true;
        FakeHost.CombatModeValue = CombatMode.Missile;
        Place(Player, "Me", 96, 96, 0);
        FakeHost.Names[Bow] = "Composite Bow";
        FakeHost.ItemTypes[Bow] = 0x100;
        var host = FakeHost.Create(Player);
        var c = new CombatManager(host, new LegacyUiSettings(), FakeHost.MakeCache(host, Player, new[] { Bow }));
        c.SetPlayerId(Player);
        typeof(CombatManager).GetField("_equippedWeaponId", Any)!.SetValue(c, unchecked((int)Bow));
        var use = typeof(CombatManager).GetMethod("UseWeaponLaunchSpeed", Any)!;
        var fsm = new TargetingFSM(new GeometryLoader(), new BlacklistManager());
        use.Invoke(c, new object[] { fsm });
        Check.Near(fsm.BowArcVelocity, 25, 0, "not appraised: the setting stands");
        FakeHost.Doubles[(Bow, 26u)] = 27.3;
        use.Invoke(c, new object[] { fsm });
        Check.Near(fsm.BowArcVelocity, 27.3, 0.01, "the bow's own speed");
        FakeHost.Doubles[(Bow, 26u)] = 60;
        use.Invoke(c, new object[] { fsm });
        Check.Near(fsm.BowArcVelocity, 50, 0.01, "faster than the server flies anything: its cap");
    }
}
