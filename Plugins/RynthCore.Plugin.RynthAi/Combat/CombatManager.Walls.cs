using System;
using System.Collections.Generic;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.Plugin.RynthAi;

// 2026-12-23: walls that are live objects. The Drudge Fort's outer and inner walls are creatures the server
// places (AC's own content, weenies "Wall", attackable, 12 m high); no dat has them, so melee ran at monsters
// behind them. Each one in sight of the client is given its model's collision polygons where it stands. Shots
// are left alone: the server lets one through every creature but its target (TargetingFSM.ReadLiveWalls), though
// the client, which isn't told the target, draws it stopping at the wall. The plugin can't read an object's model from the client, so it knows them by weenie class; without
// that read, by name, being a monster and standing outdoors (other, smaller creatures named "Wall" stand in
// the dungeons 0x00D7, 0x013E and 0x9F02).
public partial class CombatManager
{
    internal const string LiveWallName = "Wall";
    internal const uint LiveWallModel = 0x020016F7;
    internal const uint LiveWallFirstWcid = 35582, LiveWallLastWcid = 35585;
    private const double LiveWallRefreshMs = 2000.0;

    private readonly List<(uint Id, List<BoundingVolume> Mesh)> _liveWalls = new();
    private DateTime _liveWallsAt = DateTime.MinValue;

    /// <summary>The live walls' polygons, without <paramref name="targetId"/>'s own (a wall can be attacked).</summary>
    private List<BoundingVolume>? LiveWallsFor(uint targetId)
    {
        if ((RynthClock.Now - _liveWallsAt).TotalMilliseconds >= LiveWallRefreshMs) ReadLiveWalls();
        if (_liveWalls.Count == 0) return null;
        var found = new List<BoundingVolume>();
        foreach (var (id, mesh) in _liveWalls)
            if (id != targetId) found.AddRange(mesh);
        return found.Count > 0 ? found : null;
    }

    /// <summary>Whether an object in this cell is one of the fort's walls, still standing.</summary>
    internal bool IsFortWall(WorldObject wo, uint cell)
    {
        if (wo.ObjectClass != AcObjectClass.Monster || wo.Name != LiveWallName || (cell & 0xFFFF) >= 0x0100) return false;
        if (_worldFilter.GetHealthRatio(wo.Id) == 0f) return false;   // broken down
        return !_host.HasGetObjectWcid || !_host.TryGetObjectWcid(unchecked((uint)wo.Id), out uint wcid)
               || wcid is >= LiveWallFirstWcid and <= LiveWallLastWcid;
    }

    private void ReadLiveWalls()
    {
        _liveWallsAt = RynthClock.Now;
        _liveWalls.Clear();
        var geo = _raycastSystem?.GeometryLoader;
        if (geo == null) return;
        foreach (var wo in _worldFilter.GetLandscapeObjects())
        {
            if (wo.Name != LiveWallName) continue;
            uint id = unchecked((uint)wo.Id);
            if (!_host.TryGetObjectPosition(id, out uint cell, out float x, out float y, out float z) || cell == 0 || !IsFortWall(wo, cell)) continue;
            if (!_host.TryGetObjectHeading(id, out float heading)) continue;
            var mesh = new List<BoundingVolume>();
            geo.AddPlacedCollision(LiveWallModel, PlacedAt((float)Gx(cell, x), (float)Gy(cell, y), z, heading), 1f, 0f, 0f, mesh);
            if (mesh.Count > 0) _liveWalls.Add((id, mesh));
        }
    }

    /// <summary>A model's placement from a client heading (0 = north, clockwise; the engine reads it as minus the yaw).</summary>
    internal static Frame PlacedAt(float x, float y, float z, float headingDegrees)
    {
        double half = -headingDegrees * Math.PI / 360.0;
        return new Frame { OriginX = x, OriginY = y, OriginZ = z, RotW = (float)Math.Cos(half), RotZ = (float)Math.Sin(half) };
    }
}
