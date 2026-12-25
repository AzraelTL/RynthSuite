// ============================================================================
//  RynthSuite - Combat/CombatManager.Doors.cs
//  A closed door between the character and a monster: not a target.
//
//  R-20261208-184141-bf95, R-20261208-184431-5b12 (landblock 0x6679, a mage on
//  a dungeon patrol with Open Doors on): a monster 45-50 m off behind a closed
//  gate was locked, and every Force Bolt came back with only "The spell consumed
//  the following components" (no hit, no resist): the bolts hit the gate. The
//  line-of-sight raycast tests only the dungeon's dat walls, where a doorway is
//  an opening; doors are server objects the dats don't hold, so a closed one was
//  invisible to it. Open Doors opens only a door on the character's own path, so
//  a gate across a side branch stayed shut while targeting looked through it.
//
//  The scan now also asks: does a closed door (DoorObjects: static, BF_DOOR, not
//  ETHEREAL) stand near the straight line to the monster, strictly between the
//  two and at about their height? Then the monster is left out, like one across
//  a building's wall: noted as passed over, and NOT counted as out of sight
//  (losBlk), which would hold navigation - the patrol walks on and opens doors on
//  its path as before. The engaged target is re-checked every scan, so a door
//  that closes between drops it after the usual scan grace.
//
//  Cost: the door ids are found by one landscape walk every DoorIdsRefreshMs (a
//  door is a door for good); each scan that reaches the test reads only those
//  doors' state and position, once, and one position per monster tested.
// ============================================================================

using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.Plugin.RynthAi;

public partial class CombatManager
{
    /// <summary>A door this close to the line (sideways, metres) is in the way: half a 3.3 m dungeon doorway.</summary>
    internal const double DoorLineLateralM = 1.6;
    /// <summary>Strictly between: a door within this of either end (the character in the doorway) doesn't count.</summary>
    internal const double DoorLineEndClearM = 0.25;
    /// <summary>A door more than this above or below the line where it passes is on another floor.</summary>
    internal const double DoorLineHeightM = 3.0;
    /// <summary>How often the landscape is walked again for door ids.</summary>
    private const double DoorIdsRefreshMs = 2000.0;

    internal const string PassedOverClosedDoor = "a closed door between (the raycast sees only the dungeon's walls)";

    private struct ClosedDoor
    {
        public uint Id;
        public double X, Y;   // global metres (landblock * 192 + local)
        public float Z;
        public DoorSpan Span;
    }

    private readonly Dictionary<uint, DoorSpan> _doorSpans = new();   // doors stay where they are

    private readonly List<uint> _knownDoorIds = new();
    private DateTime _knownDoorIdsAt = DateTime.MinValue;
    private uint _knownDoorIdsLandblock;
    private readonly List<ClosedDoor> _scanClosedDoors = new();
    private bool _scanClosedDoorsRead;
    private DateTime _engagedDoorBlockedAt = DateTime.MinValue;
    // Monster -> the door last logged in its way: one line per monster and door, not one per scan.
    private readonly Dictionary<int, uint> _doorSkipLogged = new();

    /// <summary>Start of a scan: the closed doors are read again when the first monster needs them.</summary>
    private void BeginDoorScan() => _scanClosedDoorsRead = false;

    /// <summary>
    /// The scan's door test for a monster that passed line of sight: true (with the door) when a closed door
    /// stands near the straight line from the character to it, strictly between and at about their height.
    /// An engine that can't read a door's state never blocks (unknown is not closed).
    /// </summary>
    private bool ClosedDoorBetween(uint meCell, float meX, float meY, float meZ, int monsterId, double reach, out uint doorId)
    {
        doorId = 0;
        if (!_scanClosedDoorsRead)
        {
            _scanClosedDoorsRead = true;
            ReadClosedDoors(meCell, meX, meY, reach);
        }
        if (_scanClosedDoors.Count == 0) return false;
        if (!_host.TryGetObjectPosition(unchecked((uint)monsterId), out uint mCell, out float mx, out float my, out float mz) || mCell == 0)
            return false;

        double ax = Gx(meCell, meX), ay = Gy(meCell, meY);
        double bx = Gx(mCell, mx), by = Gy(mCell, my);
        double dx = bx - ax, dy = by - ay;
        double len2 = dx * dx + dy * dy;
        if (len2 < 1e-6) return false;
        double len = Math.Sqrt(len2);

        foreach (var d in _scanClosedDoors)
        {
            double t = ((d.X - ax) * dx + (d.Y - ay) * dy) / len2;
            double ex = ax + dx * t - d.X, ey = ay + dy * t - d.Y;
            if (ex * ex + ey * ey > DoorLineLateralM * DoorLineLateralM                       // off to the side of its middle
                && !d.Span.Crosses(d.X - ax, d.Y - ay, dx, dy, out t)) continue;         // and past a wide one's end
            double along = t * len;
            if (along <= DoorLineEndClearM || along >= len - DoorLineEndClearM) continue;   // behind either end, or at it
            double lineZ = meZ + (mz - meZ) * t;
            if (Math.Abs(d.Z - lineZ) > DoorLineHeightM) continue;                           // another floor
            doorId = d.Id;
            return true;
        }
        return false;
    }

    /// <summary>The closed doors within <paramref name="reach"/> m of the character (flat), into _scanClosedDoors.</summary>
    private void ReadClosedDoors(uint meCell, float meX, float meY, double reach)
    {
        _scanClosedDoors.Clear();
        RefreshKnownDoorIds(meCell);
        if (_knownDoorIds.Count == 0) return;

        double ax = Gx(meCell, meX), ay = Gy(meCell, meY);
        double reach2 = reach * reach;
        foreach (uint id in _knownDoorIds)
        {
            if (!DoorObjects.TryIsOpen(_host, id, out bool open) || open) continue;
            if (!_host.TryGetObjectPosition(id, out uint cell, out float x, out float y, out float z) || cell == 0) continue;
            double gx = Gx(cell, x), gy = Gy(cell, y);
            if ((gx - ax) * (gx - ax) + (gy - ay) * (gy - ay) > reach2) continue;
            _scanClosedDoors.Add(new ClosedDoor { Id = id, X = gx, Y = gy, Z = z, Span = DoorSpanOf(id, cell, (float)gx, (float)gy, z) });
        }
    }

    private DoorSpan DoorSpanOf(uint id, uint cell, float x, float y, float z)
    {
        if (_doorSpans.TryGetValue(id, out var span)) return span;
        var geo = _raycastSystem?.GeometryLoader;
        if (geo is not { IsInitialized: true } || !_host.HasGetObjectHeading || !_host.TryGetObjectHeading(id, out float heading)) return default;
        if (_doorSpans.Count >= 512) _doorSpans.Clear();
        // A door in a house: the outdoor list, which has its rooms too. Asking for the room's would drop that one,
        // and the next line-of-sight check would load nine landblocks again.
        if (geo.RoomSeesOutside(cell)) cell = (cell & 0xFFFF0000u) | 1u;
        return _doorSpans[id] = DoorSpan.Measure(geo.GetLandblockGeometry(cell), x, y, z, heading, DoorLineLateralM);
    }

    /// <summary>For /ra lostest: a closed door between the character and a target.</summary>
    internal bool ClosedDoorInTheWay(uint targetId, out uint doorId)
    {
        doorId = 0;
        if (_playerId == 0 || !_host.TryGetObjectPosition(_playerId, out uint cell, out float x, out float y, out float z)) return false;
        BeginDoorScan();
        bool closed = ClosedDoorBetween(cell, x, y, z, unchecked((int)targetId), Math.Max(_settings.MonsterRange, DisengageDistance) + DoorSpan.HalfWidthMaxM, out doorId);
        BeginDoorScan();   // the next scan reads its own
        return closed;
    }

    /// <summary>The door ids on the landscape: walked again every DoorIdsRefreshMs, and at once on a new landblock.</summary>
    private void RefreshKnownDoorIds(uint meCell)
    {
        DateTime now = RynthClock.Now;
        uint lb = meCell >> 16;
        if (lb == _knownDoorIdsLandblock && (now - _knownDoorIdsAt).TotalMilliseconds < DoorIdsRefreshMs) return;
        _knownDoorIdsLandblock = lb;
        _knownDoorIdsAt = now;
        _knownDoorIds.Clear();
        foreach (var wo in _worldFilter.GetLandscapeObjects())
        {
            uint uid = unchecked((uint)wo.Id);
            if (DoorObjects.IsDoor(_host, uid, wo.Name)) _knownDoorIds.Add(uid);
        }
    }

    /// <summary>One log line per monster and door in its way.</summary>
    private void LogDoorSkip(WorldObject wo, uint doorId, double dist, bool engaged)
    {
        if (_doorSkipLogged.TryGetValue(wo.Id, out uint logged) && logged == doorId) return;
        if (_doorSkipLogged.Count >= 64) _doorSkipLogged.Clear();
        _doorSkipLogged[wo.Id] = doorId;
        _host.Log($"[CombatTarget] 0x{(uint)wo.Id:X8} '{wo.Name}' left out: closed door 0x{doorId:X8} between, d={dist:0.0}m{(engaged ? " (the target: dropped after the scan grace)" : "")}");
    }

    /// <summary>The monster has no closed door in its way this scan: a later door gets its own line.</summary>
    private void ClearDoorSkip(int id)
    {
        if (_doorSkipLogged.Count > 0) _doorSkipLogged.Remove(id);
    }

    private static double Gx(uint cell, float x) => ((cell >> 24) & 0xFF) * 192.0 + x;
    private static double Gy(uint cell, float y) => ((cell >> 16) & 0xFF) * 192.0 + y;
}
