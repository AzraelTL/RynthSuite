// RynthAiPlugin, doors the dungeon patrol can't open (2026-12-15).
//
// The door opener (DoorInteractionController) opens what it can, with a key or a lockpick when Auto Unlock Doors is on. A door it
// gives up on (locked, no key) used to stay on the lap: the patrol ran at it until it counted as stuck for good, every lap.
// Now the opening it stands in is closed and the lap laid again without it, at once; when the door is seen open the opening
// comes back. A door that can't be used at all (a lever opens it) is closed for the lap as soon as it is seen, by the same test
// as the explore's and the hunt's (RynthAiPlugin.DunExplore.cs, ScanShutDoorsInto).

using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private uint _patrolDoorRefused;        // given up on since the last tick
    private string _patrolDoorWhy = "";
    private long _patrolDoorsLookAt;

    private void NotePatrolDoorRefused(uint doorId, string why)
    {
        if (!_dunPatrolActive || doorId == 0 || _dunPatrolShutDoors.ContainsKey(doorId)) return;
        _patrolDoorRefused = doorId;
        _patrolDoorWhy = why;
    }

    /// <summary>True when the lap was laid again because of a door.</summary>
    private bool TickPatrolDoors()
    {
        if (_dunPatrolStuckLb != _dunPatrolLandblock)
        {
            _dunPatrolStuckEdges.Clear(); _dunPatrolStuckSpots.Clear(); _dunPatrolShutDoors.Clear();
            _dunPatrolStuckOpenings = 0; _dunPatrolStuckLb = _dunPatrolLandblock;
        }
        uint refused = _patrolDoorRefused;
        _patrolDoorRefused = 0;
        if (refused != 0 && OpeningsOfDoor(refused) is { Count: > 0 } openings)
        {
            _dunPatrolShutDoors[refused] = openings;
            string name = _objectCache?[unchecked((int)refused)]?.Name is { Length: > 0 } n ? n : "a door";
            ChatLine($"[RynthAi] DunNav-Patrol: {name} {(_patrolDoorWhy == "locked" ? "is locked" : _patrolDoorWhy)} → patrolling round it.");
            BuildDunPatrol(isRebuild: true, stuckOpening: true);
            return true;
        }
        long now = Environment.TickCount64;
        if (now < _patrolDoorsLookAt) return false;
        _patrolDoorsLookAt = now + 1000;
        if (LeverDoorOnTheLap())
        {
            ChatLine("[RynthAi] DunNav-Patrol: a door ahead opens only from elsewhere (a lever) → patrolling round it.");
            BuildDunPatrol(isRebuild: true, stuckOpening: true);
            return true;
        }
        var open = new List<uint>();
        foreach (uint id in _dunPatrolShutDoors.Keys) if (IsDoorOpen(unchecked((int)id))) open.Add(id);
        if (open.Count == 0) return false;
        foreach (uint id in open) _dunPatrolShutDoors.Remove(id);
        BuildDunPatrol(isRebuild: true, stuckOpening: true);
        return true;
    }

    // Closes the openings of the shut doors in view that can't be used; true when the lap goes through one of them.
    private bool LeverDoorOnTheLap()
    {
        if (_objectCache == null) return false;
        bool onLap = false;
        foreach (var wo in _objectCache.GetLandscapeObjects())
        {
            uint id = unchecked((uint)wo.Id);
            if (_dunPatrolShutDoors.ContainsKey(id)) continue;
            bool puzzle = IsPuzzleGate(id);
            if (!puzzle && !IsDoorObject(wo, id)) continue;
            int usable = _objectCache.GetIntProperty(wo.Id, 16, -1);   // ItemUseable
            if (!puzzle && (usable < 0 || (usable & UsableRemote) != 0) || IsDoorOpen(wo.Id)) continue;
            if (OpeningsOfDoor(id) is not { Count: > 0 } openings) continue;
            _dunPatrolShutDoors[id] = openings;
            Host.TryGetObjectPosition(id, out uint cell, out float x, out float y, out float z);
            onLap |= !PatrolKeepsClearOf(new PatrolPortal { Id = id, Cell = cell, X = ((cell >> 24) & 0xFF) * 192.0 + x, Y = ((cell >> 16) & 0xFF) * 192.0 + y, Z = z, Radius = 2.0 });
        }
        return onLap;
    }

    /// <summary>The lap as laid stays out of this circle.</summary>
    private bool PatrolKeepsClearOf(PatrolPortal p)
        => _dunPatrolRoute is { Points.Count: > 1 } lap && DungeonPathfinder.NearestApproach(lap.Points, closed: true, p) >= p.Radius;

    /// <summary>What the patrol keeps out of in the dungeon it is in: shut doors and openings it couldn't get through.</summary>
    private HashSet<ulong>? PatrolShutOpenings()
    {
        if (!_dunPatrolActive || _dunPatrolStuckLb != _dunPatrolLandblock || _dunPatrolShutDoors.Count + _dunPatrolStuckEdges.Count == 0) return null;
        var all = new HashSet<ulong>(_dunPatrolStuckEdges);
        foreach (var d in _dunPatrolShutDoors.Values) all.UnionWith(d);
        return all;
    }

    private HashSet<ulong>? OpeningsOfDoor(uint doorId)
    {
        var cellDat = _raycast?.GeometryLoader?.CellDat;
        if (cellDat is not { IsLoaded: true } || !Host.TryGetObjectPosition(doorId, out uint cell, out float x, out float y, out float z)
            || (cell >> 16) != _dunPatrolLandblock || (cell & 0xFFFF) < 0x0100) return null;
        return DungeonPathfinder.DoorOpenings(DungeonPathfinder.GetGraph(_dunPatrolLandblock, cellDat),
            DungeonPathfinder.GetGeometry(_dunPatrolLandblock, cellDat, _raycast?.GeometryLoader?.DungeonLOS), cell,
            ((cell >> 24) & 0xFF) * 192.0 + x, ((cell >> 16) & 0xFF) * 192.0 + y, z);
    }
}
