using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.PluginSdk;

namespace RynthCore.Plugin.RynthAi.Raycasting
{
    /// <summary>
    /// Provides line-of-sight checking for the combat system.
    /// Converts AC client coordinates to global meter space and
    /// performs raycasting against loaded landblock geometry.
    ///
    /// Coordinate system:
    ///   AC uses a landblock grid where each block is 192x192 meters.
    ///   Landcell ID format: 0xXXYYnnnn where XX=east-west block, YY=north-south block.
    ///   LocationX/Y are local offsets within the landblock (0-192 meters).
    ///
    ///   We convert everything to "global meters" for raycasting:
    ///     GlobalX = (XX * 192) + LocationX
    ///     GlobalY = (YY * 192) + LocationY
    ///     GlobalZ = LocationZ (altitude, 0 = sea level)
    /// </summary>
    public class TargetingFSM
    {
        private readonly GeometryLoader _geoLoader;
        private readonly BlacklistManager _blacklist;

        // Attack type determines which raycast to use
        public enum AttackType
        {
            Linear,       // Peace, magic, or arcs-disabled missiles
            BowArc,       // Bows — moderate arc, arrows go higher than you'd think
            CrossbowArc,  // Crossbows — fastest projectile, flattest arc
            AtlatlArc,    // Atlatls, thrown weapons, darts — similar arc to bows
            MagicArc,     // War/Void magic Arc spells: fixed horizontal speed, gravity (MissileBallistics.SolveLateral)
            Melee         // Melee: one straight ray chest to chest, no silhouette rays (see IsPathBlocked)
        }

        // Lower velocity = higher arc. Defaults tuned against in-game trajectories;
        // CombatManager overrides these from LegacyUiSettings each tick so the user
        // can fine-tune per-weapon in the Misc advanced-settings tab.
        public float BowArcVelocity      { get; set; } = 25.0f;
        public float CrossbowArcVelocity { get; set; } = 40.0f;
        public float AtlatlArcVelocity   { get; set; } = 22.0f;
        // Arc spells: the HORIZONTAL speed (ACE flies them at a fixed lateral speed, 40 m/s for
        // every player arc; see MissileBallistics.SolveLateral). Lower = higher arc.
        public float MagicArcVelocity    { get; set; } = MissileBallistics.AceArcSpellSpeed;

        /// <summary>
        /// How far above the chest-height line (feet + 1 m) an arc spell leaves a caster whose height
        /// isn't known: ACE spawns arcs at the caster's full height, about 1.8 m for a character.
        /// </summary>
        public const float MagicArcLaunchAboveChest = 0.8f;

        // ── Body heights (2026-12-23) ──────────────────────────────────────────────────────────
        // Every shot was tested from 1 m above the character's feet to 1 m above the target's, whatever the
        // target. The server goes by how tall the two are: of the shots that would have flown clear past a wall,
        // 14-21% of bolts and 24-30% of arrows were refused, most of them for this. The client has the same
        // heights (RynthCore API v105, GetObjectBody).

        /// <summary>How tall the two bodies are, in meters (0 = not known), and the height a missile is aimed at
        /// (0 low, 1 medium, 2 high; -1 = no missile is flying).</summary>
        public readonly record struct BodyHeights(float Shooter, float Target, int MissileAim = -1);

        private const float ChestHeight = 1.0f;

        /// <summary>
        /// How far above the feet a shot leaves and lands. ACE: an arrow leaves at 0.8454 of the shooter's height
        /// (Creature_Missile.ProjSpawnHeight) for a third, half or all of the target's (Player.GetAimHeight, by attack
        /// height); a spell at two thirds for two thirds, an arc from the top of the head for five sixths
        /// (WorldObject_Magic). Melee, and a body whose height isn't known: the chest, 1 m up.
        /// </summary>
        internal static (float From, float To) ShotHeights(AttackType type, bool arcSpell, in BodyHeights b)
        {
            if (type == AttackType.Melee) return (ChestHeight, ChestHeight);
            bool missile = IsMissileArc(type);
            float from = b.Shooter > 0f ? b.Shooter * (missile ? 0.8454f : arcSpell ? 1f : 2f / 3f)
                       : arcSpell ? ChestHeight + MagicArcLaunchAboveChest : ChestHeight;
            float to = b.Target > 0f ? b.Target * (missile ? b.MissileAim switch { 0 => 1f / 3f, 2 => 1f, _ => 0.5f } : arcSpell ? 5f / 6f : 2f / 3f)
                     : ChestHeight;
            return (from, to);
        }

        /// <summary>The attack height a missile at this target is aimed at (0 low, 1 medium, 2 high), -1 when no
        /// missile weapon is up. Set by CombatManager.</summary>
        public Func<uint, int>? MissileAimFor { get; set; }

        /// <summary>The wielded weapon's own launch speed is in use, not a setting (CombatManager.UseWeaponLaunchSpeed).</summary>
        public bool WeaponSpeedKnown { get; set; }

        /// <summary>What the host knows of the two bodies' heights; zeros on a host without GetObjectBody.</summary>
        internal BodyHeights HeightsFor(RynthCoreHost host, uint targetId)
        {
            if (!host.HasObjectBody) return default;
            host.TryGetObjectBody(host.GetPlayerId(), out _, out float me, out _);
            host.TryGetObjectBody(targetId, out _, out float target, out _);
            return new BodyHeights(me, target, MissileAimFor?.Invoke(targetId) ?? -1);
        }

        // Extra headroom (m) the missile arc must have at mid-flight, on top of the modelled
        // flight path. Covers launch height, the real launch speed and the projectile's size.
        // CombatManager overrides it from LegacyUiSettings.MissileArcClearance each tick.
        public float MissileArcClearance { get; set; } = 0.5f;

        // An arc that rises less than this above the straight line is flown as that line:
        // the straight-line test (multi-ray in dungeons, ±0.3 m) already covers it, and the
        // clearance bump is not applied to short, flat shots.
        private const float ArcSagIgnoreMeters = 0.15f;

        /// <summary>How a LOS verdict was reached, for the LOS debug log.</summary>
        public struct LosDetail
        {
            public AttackType Type;
            public bool  Dungeon;
            public bool  Checked;       // false = no verdict computed (no geometry near, too far, no position)
            /// <summary>The walls or a position couldn't be read, so "not blocked" is no answer: combat holds the attack.</summary>
            public bool  Unknown;
            public float Velocity;      // launch speed used for a missile arc (0 = straight line)
            public bool  LineBlocked;
            public bool  ArcChecked;
            public RaycastEngine.ArcLosResult Arc;
            public bool  TerrainBlocked;   // outdoors: the ground rises above the path (a hill between)
            public float TerrainAlong;     // where along the path, in meters from the shooter
            // Where the path is blocked (2026-11-26, Show Line of Sight): the wall or object the line
            // or the arc hits, or the ground above the path; global meters (landblock * 192 + local,
            // Z the height). HasHit false: clear, or blocked with no point (an arc out of reach).
            public bool    HasHit;
            public Vector3 Hit;
        }

        // ── Hills (2026-11-22, R-20261122-203611-ff3d) ─────────────────────────────────────────
        // The verdict tested objects and buildings only, never the ground: on the Withered Tumerok
        // hills a caster 56-68 m below its targets (11 m lower) cast Blade Arc after Blade Arc into
        // the hillside ("stopped short of the target"), three no-damage casts and a blacklist per
        // monster, round the whole group. Outdoors the path is now sampled every TerrainStepMeters
        // against the landscape: the ground above it by TerrainClearance anywhere past the first and
        // before the last TerrainEndSkipMeters (the slopes the two stand on) blocks the shot.
        // Stricter since 2026-12-20 (R-20261217-190338-94af: war bolts cast through a slight hill at
        // targets 25-36 m off and 1.6-1.8 m higher, three no-damage casts and a blacklist each): ground
        // within 0.2 m BELOW the path now blocks (it had to rise 0.25 m above it), sampled every 0.5 m
        // instead of 1.5 m so a narrow crest isn't stepped over - the rule Tools/RynthCore.LosProof uses.
        internal const float TerrainStepMeters = 0.5f, TerrainEndSkipMeters = 2.0f, TerrainClearance = -0.2f;

        // ── Water (2026-12-22, R-20261222-195141-bfb4) ─────────────────────────────────────────
        // AC stands a body in deep water 0.9 m under the landscape (0.45 m at its edge), so a chest there is 0.1 m
        // above "the ground": inside the 0.2 m above, and every shot past 4 m between two bodies in water was "a hill
        // between" (a mage walked to 4 m of each monster whatever Monster Range said). The path is lifted by what each
        // end stands under the ground. Less than the minimum is a slope's own unevenness; more is not water (a cellar).
        internal const float WaterSinkMin = 0.25f, WaterSinkMax = 1.0f;

        /// <summary>How deep feet at <paramref name="feetZ"/> stand in water where the ground is at <paramref name="ground"/>; 0 = not in water.</summary>
        internal static float WaterSink(float ground, float feetZ)
        {
            float sink = ground - feetZ;   // unknown ground (NaN): no water
            return sink >= WaterSinkMin && sink <= WaterSinkMax ? sink : 0f;
        }

        /// <summary>
        /// Outdoors, whether the ground rises above the path from <paramref name="a"/> to <paramref name="b"/>
        /// (chest heights, global meters); with <paramref name="sag"/> &gt; 0 the path bows up by that much at
        /// its middle (an arc). <paramref name="along"/>: where, in meters from <paramref name="a"/>.
        /// </summary>
        public bool TerrainBetween(Vector3 a, Vector3 b, float sag, out float along)
            => TerrainBetween(a, b, sag, out along, out _);

        /// <summary>As above; <paramref name="hit"/> is the ground point that rises above the path.</summary>
        public bool TerrainBetween(Vector3 a, Vector3 b, float sag, out float along, out Vector3 hit)
            => TerrainBetween(_geoLoader.GetTerrainZWorld, a, b, sag, out along, out hit, _geoLoader.InRoom);

        // Known heights: the path is the shot's own, so the ground only has to stay the shot's radius under it. Two
        // thirds up a small monster is less than the 0.2 m above.
        private const float KnownPathTerrainClearance = -ProjectileRadius;

        /// <summary>The same against any ground (<paramref name="groundAt"/>: x, y to z; NaN = unknown).</summary>
        /// <param name="inRoom">Whether a ground spot lies in a building's room: a house dug into a slope has the
        /// landscape running through it, and nothing in its rooms collides with that.</param>
        internal static bool TerrainBetween(Func<float, float, float> groundAt, Vector3 a, Vector3 b, float sag, out float along, out Vector3 hit,
                                            Func<float, float, float, bool>? inRoom = null, float clearance = TerrainClearance)
        {
            along = 0f;
            hit = Vector3.Zero;
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float flat = (float)Math.Sqrt(dx * dx + dy * dy);
            if (flat <= 2 * TerrainEndSkipMeters) return false;
            for (float s = TerrainEndSkipMeters; s <= flat - TerrainEndSkipMeters; s += TerrainStepMeters)
            {
                float f = s / flat;
                float x = a.X + dx * f, y = a.Y + dy * f;
                float ground = groundAt(x, y);
                if (float.IsNaN(ground)) continue;
                float pathZ = a.Z + (b.Z - a.Z) * f + (sag > 0 ? 4f * sag * f * (1f - f) : 0f);
                if (ground > pathZ + clearance && inRoom?.Invoke(x, y, ground) != true) { along = s; hit = new Vector3(x, y, ground); return true; }
            }
            return false;
        }

        /// <summary>
        /// Fill <see cref="LosDetail.HasHit"/>/<see cref="LosDetail.Hit"/> for a blocked straight line too
        /// (an arc's hit and the ground point are always given). Off: the straight-line test stops at the first wall
        /// it finds, as before; on, it looks on for the nearest (Show Line of Sight sets it; the verdict
        /// is the same either way).
        /// </summary>
        public bool ReportHitPoints { get; set; }

        private bool LineTest(Vector3 origin, Vector3 targetPos, List<BoundingVolume> geometry, bool multiRay, ref LosDetail detail,
                              float upDown = RaycastEngine.RayVerticalOffset)
        {
            if (ReportHitPoints)
            {
                detail.LineBlocked = RaycastEngine.IsLinearPathBlocked(origin, targetPos, geometry, multiRay, out Vector3 hit, upDown);
                if (detail.LineBlocked) { detail.HasHit = true; detail.Hit = hit; }
            }
            else
                detail.LineBlocked = RaycastEngine.IsLinearPathBlocked(origin, targetPos, geometry, multiRay, upDown);
            return detail.LineBlocked;
        }

        // What flies has a size: the collision sphere of arrows, quarrels, darts and most spell bolts is 0.1 m
        // (their setups in the portal dat). A path passing a corner closer than that hits it, and the line down
        // the middle read clear (2026-12-23). Melee flies nothing. Dungeon lines already have wider side rays.
        private const float ProjectileRadius = 0.1f;
        private static readonly Vector3 ShotUp = new(0, 0, ProjectileRadius);

        private static Vector3 BesidePath(Vector3 from, Vector3 to)
        {
            var side = new Vector3(from.Y - to.Y, to.X - from.X, 0);
            float len = side.Length();
            return len > 1e-4f ? side * (ProjectileRadius / len) : new Vector3(ProjectileRadius, 0, 0);
        }

        // knownPath: the ends are where the shot leaves and lands, so its top and bottom count too, as its sides do.
        // Indoors its five rays go no further up and down than that: 0.3 m under a shot at a rat is the floor.
        private bool ShotTest(Vector3 origin, Vector3 targetPos, List<BoundingVolume> geometry, bool multiRay, ref LosDetail detail, bool knownPath = false)
        {
            if (LineTest(origin, targetPos, geometry, multiRay, ref detail, knownPath ? ProjectileRadius : RaycastEngine.RayVerticalOffset)) return true;
            if (multiRay) return false;
            Vector3 side = BesidePath(origin, targetPos);
            return LineTest(origin - side, targetPos - side, geometry, false, ref detail)
                || LineTest(origin + side, targetPos + side, geometry, false, ref detail)
                || (knownPath && (LineTest(origin + ShotUp, targetPos + ShotUp, geometry, false, ref detail)
                                  || LineTest(origin - ShotUp, targetPos - ShotUp, geometry, false, ref detail)));
        }

        /// <summary>The arc the shot really flies (heights and speed known), as thick as the shot: no headroom, and no
        /// straight line under it, so a shot that arcs over a low wall counts.</summary>
        private static bool KnownArcTest(Vector3 launch, Vector3 targetPos, in MissileArc arc, List<BoundingVolume> geometry, ref LosDetail detail)
        {
            if (RaycastEngine.IsBallisticArcBlocked(launch, targetPos, in arc, 0f, geometry, out detail.Arc))
                return true;
            Vector3 side = BesidePath(launch, targetPos);
            for (int i = 0; i < 4; i++)
            {
                Vector3 off = i switch { 0 => side, 1 => side * -1f, 2 => ShotUp, _ => ShotUp * -1f };
                if (!RaycastEngine.IsBallisticArcBlocked(launch + off, targetPos + off, arc.Beside(off.X, off.Y, off.Z), 0f, geometry, out var beside))
                    continue;
                detail.Arc = beside;
                return true;
            }
            return false;
        }

        private bool ArcTest(Vector3 launch, Vector3 targetPos, in MissileArc arc, List<BoundingVolume> geometry, ref LosDetail detail)
        {
            if (RaycastEngine.IsBallisticArcBlocked(launch, targetPos, in arc, MissileArcClearance, geometry, out detail.Arc))
                return true;
            Vector3 side = BesidePath(launch, targetPos);
            for (int i = 0; i < 2; i++, side = side * -1f)
            {
                if (!RaycastEngine.IsBallisticArcBlocked(launch + side, targetPos + side, arc.Beside(side.X, side.Y),
                        MissileArcClearance, geometry, out var beside))
                    continue;
                detail.Arc = beside;
                return true;
            }
            return false;
        }

        private static bool IsMissileArc(AttackType t) =>
            t == AttackType.BowArc || t == AttackType.CrossbowArc || t == AttackType.AtlatlArc;

        /// <summary>
        /// The path an arc spell flies from <paramref name="launch"/> (the caster's head) to
        /// <paramref name="target"/>: at <paramref name="lateralSpeed"/> horizontally, landing on it.
        /// </summary>
        public static MissileArc MagicArcPath(Vector3 launch, Vector3 target, float lateralSpeed)
            => MissileBallistics.SolveLateral(launch.X, launch.Y, launch.Z, target.X, target.Y, target.Z, lateralSpeed);

        /// <summary>Launch speed configured for a missile attack type.</summary>
        public float VelocityFor(AttackType t) => t switch
        {
            AttackType.BowArc      => BowArcVelocity,
            AttackType.CrossbowArc => CrossbowArcVelocity,
            AttackType.AtlatlArc   => AtlatlArcVelocity,
            AttackType.MagicArc    => MagicArcVelocity,
            _                      => 0f,
        };

        // Max scan distance in meters. Only check LOS for targets within this range.
        // Set from CombatManager based on MonsterRange + buffer.
        public float MaxScanDistanceMeters { get; set; } = 120.0f;

        public TargetingFSM(GeometryLoader geoLoader, BlacklistManager blacklist)
        {
            _geoLoader = geoLoader ?? throw new ArgumentNullException(nameof(geoLoader));
            _blacklist = blacklist ?? throw new ArgumentNullException(nameof(blacklist));
        }

        /// <summary>
        /// Checks if line-of-sight to a target is blocked by geometry.
        ///
        /// Returns true if the target IS blocked (should skip this target).
        /// Returns false if the target is clear to attack.
        /// </summary>
        public bool IsTargetBlocked(RynthCoreHost host, uint targetId, AttackType attackType)
            => IsTargetBlocked(host, targetId, attackType, out _);

        /// <summary>
        /// As <see cref="IsTargetBlocked(RynthCoreHost, uint, AttackType)"/>, and reports how the
        /// verdict was reached.
        ///
        /// Missile weapons (bow, crossbow, atlatl): the target must pass the
        /// straight line (walls, corner seams) AND the arc the missile really flies, low
        /// ballistic solution at the weapon's launch speed plus MissileArcClearance headroom.
        /// Indoors this is what catches ceilings: the old code forced a straight-line test in
        /// dungeons, so a target 20-50 m down a corridor passed LOS while the arrow, rising
        /// 2-6 m on its way there, hit the ceiling (2026-09-27, Longbow, Olthoi swarm).
        /// </summary>
        public bool IsTargetBlocked(RynthCoreHost host, uint targetId, AttackType attackType, out LosDetail detail)
        {
            detail = default;
            detail.Type = attackType;
            if (!_geoLoader.IsInitialized)
                return false;

            try
            {
                Vector3 origin = GetPlayerPosition(host);
                Vector3 targetPos = GetObjectPosition(host, targetId);
                if (origin == Vector3.Zero || targetPos == Vector3.Zero)
                {
                    detail.Unknown = true;
                    return false;
                }

                ReadLiveWalls(targetId, attackType);
                return IsPathBlocked(GetPlayerLandcell(host), origin, targetPos, attackType, out detail, HeightsFor(host, targetId));
            }
            catch (Exception ex)
            {
                NoteFault(ex, "line of sight");
                detail.Unknown = true;
                return false;
            }
            finally { _liveNow = null; }
        }

        /// <summary>
        /// Walls the server places as live objects, which no dat holds (CombatManager.Walls.cs): those that
        /// stand between for the given target, never the target itself. Null = none.
        /// </summary>
        public Func<uint, List<BoundingVolume>?>? LiveWalls { get; set; }
        private List<BoundingVolume>? _liveNow;

        /// <summary>They stand in the way of a body only. A shot flies through every creature but its target, and
        /// those walls are creatures: ACE's ObjectInfo.MissileIgnore, the client's OBJECTINFO::missile_ignore.</summary>
        private void ReadLiveWalls(uint targetId, AttackType attackType)
            => _liveNow = attackType == AttackType.Melee ? LiveWalls?.Invoke(targetId) : null;

        // A check that throws has no answer (LosDetail.Unknown): the first few go to the log.
        private int _faultsLogged;
        private void NoteFault(Exception ex, string where)
        {
            System.Diagnostics.Debug.WriteLine($"[Targeting] {where}: {ex.Message}");
            if (_faultsLogged >= 5) return;
            _faultsLogged++;
            RynthLog.Exception(LogCat.Raycast, ex, where + " (no answer: combat holds the attack)");
        }

        /// <summary>
        /// Would an ARC SPELL cast at <paramref name="targetId"/> now reach it? The straight line
        /// (walls) and the arc the spell really flies (ceilings, in dungeons too). True = blocked.
        /// No geometry or no positions: false (clear), the arc is cast as before.
        /// </summary>
        public bool IsMagicArcBlocked(RynthCoreHost host, uint targetId, out LosDetail detail)
        {
            detail = default;
            detail.Type = AttackType.MagicArc;
            if (!_geoLoader.IsInitialized)
                return false;
            try
            {
                Vector3 origin = GetPlayerPosition(host);
                Vector3 targetPos = GetObjectPosition(host, targetId);
                if (origin == Vector3.Zero || targetPos == Vector3.Zero)
                {
                    detail.Unknown = true;
                    return false;
                }
                ReadLiveWalls(targetId, AttackType.MagicArc);
                return IsPathBlockedCore(GetPlayerLandcell(host), origin, targetPos, AttackType.MagicArc, out detail, HeightsFor(host, targetId));
            }
            catch (Exception ex)
            {
                NoteFault(ex, "arc check");
                detail.Unknown = true;
                return false;
            }
            finally { _liveNow = null; }
        }

        /// <summary>As <see cref="IsMagicArcBlocked(RynthCoreHost, uint, out LosDetail)"/> for
        /// known feet positions (global meters), for tools running against the dats offline.</summary>
        public bool IsMagicArcPathBlocked(uint landcell, Vector3 origin, Vector3 targetPos, out LosDetail detail, BodyHeights heights = default)
            => IsPathBlockedCore(landcell, origin, targetPos, AttackType.MagicArc, out detail, heights);

        /// <summary>
        /// The LOS verdict for known positions: <paramref name="origin"/> is the player's feet
        /// and <paramref name="targetPos"/> the target's feet, both in global meters
        /// (landblock * 192 + landblock-local origin), <paramref name="landcell"/> the
        /// player's cell. No client reads, so tools can run it against the dat files offline
        /// (Tools/RynthCore.LosProof).
        /// </summary>
        public bool IsPathBlocked(uint landcell, Vector3 origin, Vector3 targetPos, AttackType attackType, out LosDetail detail, BodyHeights heights = default)
            => IsPathBlockedCore(landcell, origin, targetPos, attackType, out detail, heights);

        private bool IsPathBlockedCore(uint landcell, Vector3 origin, Vector3 targetPos, AttackType attackType, out LosDetail detail, BodyHeights heights)
        {
            detail = default;
            detail.Type = attackType;
            if (!_geoLoader.IsInitialized)
                return false;

            try
            {
                // Early-out: skip raycast if target is beyond scan distance
                float dx = targetPos.X - origin.X;
                float dy = targetPos.Y - origin.Y;
                float flatDist = (float)Math.Sqrt(dx * dx + dy * dy);
                if (flatDist > MaxScanDistanceMeters)
                {
                    detail.Unknown = true;   // too far to look: not "clear"
                    return false;
                }

                float feet = origin.Z, targetFeet = targetPos.Z;
                uint cellPart = landcell & 0xFFFF;
                bool isDungeon = cellPart >= 0x0100;
                detail.Dungeon = isDungeon;

                // Out of a building (2026-12-23): its rooms are cells like a dungeon's, so a character in a house or
                // a tower was given its own landblock only and no hills. Of the shots out of buildings that read
                // clear, one in ten went into a hillside. From a room that sees the landscape, on or above the
                // ground (not a cellar), it is the outdoors: the landblocks round it and the ground.
                bool outOfBuilding = isDungeon && _geoLoader.RoomSeesOutside(landcell)
                                     && !(feet < _geoLoader.GetTerrainZWorld(origin.X, origin.Y) - WaterSinkMin);

                // Arc spells fly the arc ACE gives them (fixed horizontal speed, from the
                // caster's head), tested like a missile's: straight line, then the arc, ceilings
                // included. They used to get the old flat-ground arc outdoors and a straight line
                // in dungeons, so an arc into a low ceiling passed.
                bool magicArc = attackType == AttackType.MagicArc;
                bool missileArc = IsMissileArc(attackType) || magicArc;

                // From where the shot leaves to where it lands.
                var (from0, to0) = ShotHeights(attackType, magicArc, in heights);
                bool knownHeights = heights.Shooter > 0f && heights.Target > 0f && attackType != AttackType.Melee;
                origin.Z += from0;
                targetPos.Z += to0;

                var geometry = _geoLoader.GetLandblockGeometry(outOfBuilding ? (landcell & 0xFFFF0000u) | 1u : landcell);
                if (_liveNow != null)   // never into the cached list
                    geometry = geometry == null ? _liveNow : new List<BoundingVolume>(geometry.Concat(_liveNow));

                // Walls that couldn't be read, or a room without any: no answer. Open country with nothing
                // standing on it still has its hills (this returned "clear" before they were looked at).
                bool noWalls = isDungeon && !outOfBuilding && !(geometry?.Count > 0);
                bool unread = _geoLoader.WallsUnread(landcell, !isDungeon || outOfBuilding, origin, targetPos);
                if (noWalls || unread)
                {
                    if (!unread) _geoLoader.SayNoWalls(landcell >> 16);
                    detail.Unknown = true;
                    return false;
                }
                geometry ??= new List<BoundingVolume>();

                // The missile's real path: solved up front so the pre-filter box covers its apex.
                MissileArc arc = default;
                Vector3 launch = origin;
                float arcHeadroom = 0f;
                if (missileArc)
                {
                    detail.Velocity = VelocityFor(attackType);
                    arc = magicArc
                        ? MagicArcPath(launch, targetPos, detail.Velocity)
                        : MissileBallistics.Solve(origin.X, origin.Y, origin.Z,
                                                  targetPos.X, targetPos.Y, targetPos.Z, detail.Velocity);
                    // A caster of unknown height: the line under the arc is still the chest's.
                    if (magicArc && heights.Shooter <= 0f) origin.Z = feet + ChestHeight;
                    arcHeadroom = arc.ApexAboveLaunch + (launch.Z - origin.Z) + Math.Max(0f, MissileArcClearance) + 0.5f;
                }

                // Outdoors: a hill between (TerrainBetween). Before the pre-filter below, which only
                // knows objects: open hillsides have none near the path.
                if (!isDungeon || outOfBuilding)
                {
                    float sag = missileArc && arc.Valid ? arc.MaxRiseAboveChord : 0f;
                    Vector3 from = missileArc ? launch : origin, to = targetPos;
                    from.Z += WaterSink(_geoLoader.GetTerrainZWorld(origin.X, origin.Y), feet);
                    to.Z += WaterSink(_geoLoader.GetTerrainZWorld(targetPos.X, targetPos.Y), targetFeet);
                    if (TerrainBetween(_geoLoader.GetTerrainZWorld, from, to, sag, out float along, out Vector3 ground, _geoLoader.InRoom,
                                       knownHeights ? KnownPathTerrainClearance : TerrainClearance))
                    {
                        detail.Checked = true;
                        detail.TerrainBlocked = true;
                        detail.TerrainAlong = along;
                        detail.HasHit = true;
                        detail.Hit = ground;
                        return true;
                    }
                }

                // Pre-filter: skip full ray test if no geometry near the path
                float margin = Math.Min(flatDist * 0.3f, 15.0f);
                margin = Math.Max(margin, 3.0f);
                margin = Math.Max(margin, arcHeadroom);
                if (!RaycastEngine.HasNearbyGeometry(origin, targetPos, geometry, margin))
                    return false;

                detail.Checked = true;

                // Outdoors, a shot whose heights and speed are known is tested along the arc it flies and nothing else.
                // Indoors the wider test stays: corners there have let shots through.
                if (missileArc && knownHeights && !isDungeon && (magicArc || WeaponSpeedKnown) && arc.Valid
                    && arc.MaxRiseAboveChord >= ArcSagIgnoreMeters)
                {
                    detail.ArcChecked = true;
                    bool hit = KnownArcTest(launch, targetPos, in arc, geometry, ref detail);
                    if (hit) { detail.HasHit = true; detail.Hit = detail.Arc.HitPoint; }
                    return hit;
                }

                if (missileArc)
                {
                    // Walls first (cheap, and most blocked targets stop here). In dungeons use
                    // multi-ray: 5 rays covering the player silhouette catch thin corner
                    // geometry that a single center ray slips through.
                    if (ShotTest(origin, targetPos, geometry, isDungeon, ref detail, knownHeights))
                        return true;

                    // A short, flat shot is the straight line just tested.
                    if (arc.Valid && arc.MaxRiseAboveChord < ArcSagIgnoreMeters)
                    {
                        detail.Arc.Sag  = arc.MaxRiseAboveChord;
                        detail.Arc.Apex = arc.ApexAboveLaunch;
                        return false;
                    }

                    detail.ArcChecked = true;
                    bool arcBlocked = ArcTest(launch, targetPos, in arc, geometry, ref detail);
                    if (arcBlocked && !detail.Arc.OutOfReach)
                    {
                        detail.HasHit = true;
                        detail.Hit = detail.Arc.HitPoint;
                    }
                    return arcBlocked;
                }

                // In dungeons use multi-ray checks — 5 rays covering the player silhouette
                // catch thin corner geometry that a single center ray slips through.
                switch (attackType)
                {
                    case AttackType.Linear:
                        return ShotTest(origin, targetPos, geometry, isDungeon, ref detail, knownHeights);

                    // Melee: nothing flies, so the only question is whether a wall stands
                    // between the two bodies: one ray, chest to chest. The five silhouette rays
                    // (0.35 m to each side, 0.3 m up and down) are there for spells slipping
                    // through corner seams; for melee they clip door jambs and hide a monster
                    // seen through a doorway at an angle. Offline in landblock 0x6346
                    // (Tools/RynthCore.LosProof) they blocked 297 of 1404 such open lines, the
                    // single ray 88, and both block every one of 199 walls, also with the
                    // player and the monster pressed against it.
                    case AttackType.Melee:
                        return LineTest(origin, targetPos, geometry, false, ref detail);

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                NoteFault(ex, "line of sight");
                detail.Unknown = true;
                return false;
            }
        }

        /// <summary>
        /// Finds the best unblocked target from a list of candidates.
        /// Returns the target ID, or 0 if no clear target is found.
        /// </summary>
        public uint FindBestTarget(RynthCoreHost host, List<uint> candidateIds, AttackType attackType)
        {
            if (candidateIds == null || candidateIds.Count == 0)
                return 0;

            foreach (uint id in candidateIds)
            {
                try
                {
                    // Skip blacklisted targets
                    if (_blacklist.IsBlacklisted((int)id))
                        continue;

                    // Skip blocked targets
                    if (IsTargetBlocked(host, id, attackType))
                    {
                        System.Diagnostics.Debug.WriteLine($"[Targeting] Target 0x{id:X8} blocked by geometry, skipping");
                        continue;
                    }

                    return id; // Found a clear target
                }
                catch
                {
                    continue;
                }
            }

            return 0; // No clear targets
        }

        /// <summary>
        /// Gets the player's position in global meter coordinates.
        /// Uses RynthCoreHost.TryGetPlayerPose for landcell + local position.
        /// </summary>
        private Vector3 GetPlayerPosition(RynthCoreHost host)
        {
            try
            {
                if (!host.TryGetPlayerPose(out uint objCellId, out float localX, out float localY, out float localZ,
                        out _, out _, out _, out _))
                    return Vector3.Zero;

                uint blockX = (objCellId >> 24) & 0xFF;
                uint blockY = (objCellId >> 16) & 0xFF;

                float globalX = blockX * 192.0f + localX;
                float globalY = blockY * 192.0f + localY;

                return new Vector3(globalX, globalY, localZ);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Targeting] Error getting player pos: {ex.Message}");
                return Vector3.Zero;
            }
        }

        /// <summary>
        /// Gets an object's position in global meter coordinates.
        /// Uses RynthCoreHost.TryGetObjectPosition for landcell + local position.
        /// </summary>
        private Vector3 GetObjectPosition(RynthCoreHost host, uint objectId)
        {
            try
            {
                if (!host.TryGetObjectPosition(objectId, out uint objCellId, out float localX, out float localY, out float localZ))
                    return Vector3.Zero;

                uint blockX = (objCellId >> 24) & 0xFF;
                uint blockY = (objCellId >> 16) & 0xFF;

                float globalX = blockX * 192.0f + localX;
                float globalY = blockY * 192.0f + localY;

                return new Vector3(globalX, globalY, localZ);
            }
            catch
            {
                return Vector3.Zero;
            }
        }

        /// <summary>
        /// Gets the player's current Landcell value for geometry lookup.
        /// </summary>
        private uint GetPlayerLandcell(RynthCoreHost host)
        {
            try
            {
                if (host.TryGetPlayerPose(out uint objCellId, out _, out _, out _, out _, out _, out _, out _))
                    return objCellId;
                return 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Determines the attack type based on combat mode and wielded weapon name.
        /// Magic mode ALWAYS returns Linear (spells travel straight).
        /// Missile weapons each get their own arc: bow, crossbow,
        /// or atlatl. Melee and peace modes are Linear.
        ///
        /// Combat modes: 1=noncombat, 2=melee, 4=missile, 8=magic
        /// </summary>
        public AttackType DetermineAttackType(int currentCombatMode, string wieldedWeaponName)
        {
            try
            {
                // MAGIC MODE: Always linear — spells (bolts, streaks, arcs, rings)
                // all use straight-line LOS in AC, regardless of equipped weapon
                if (currentCombatMode == 8)
                    return AttackType.Linear;

                // PEACE MODE: Default to linear
                if (currentCombatMode == 1)
                    return AttackType.Linear;

                // MELEE MODE: one straight ray, no projectile arc
                if (currentCombatMode == 2)
                    return AttackType.Melee;

                // MISSILE MODE: Check the weapon name for bow vs crossbow vs thrown.
                // No name (weapon not resolved yet) is still a missile shot: bow arc. The
                // combat scan used to pass "" here, which fell through to Linear, so no missile
                // LOS check ever used an arc or the per-weapon velocities.
                if (currentCombatMode == 4 && string.IsNullOrEmpty(wieldedWeaponName))
                    return AttackType.BowArc;

                if (currentCombatMode == 4)
                {
                    string name = wieldedWeaponName.ToLower();

                    // Crossbows — flattest arc, high velocity
                    if (name.Contains("crossbow"))
                        return AttackType.CrossbowArc;

                    // Atlatls and thrown weapons arc more
                    if (name.Contains("atlatl") || name.Contains("thrown") || name.Contains("dart"))
                        return AttackType.AtlatlArc;

                    // Regular bows — fast, flat arc
                    if (name.Contains("bow"))
                        return AttackType.BowArc;

                    // Unknown missile weapon — treat as bow arc
                    return AttackType.BowArc;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Targeting] Error determining attack type: {ex.Message}");
            }

            return AttackType.Linear; // Default to linear
        }
    }
}
