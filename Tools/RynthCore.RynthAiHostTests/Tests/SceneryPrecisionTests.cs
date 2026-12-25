using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RynthCore.Plugin.RynthAi.Raycasting;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// 2026-12-21, from an outside patch series (its scenery and wall findings; its uphill and Sanamar cases are kept
// here): each tree and rock was a box 20 m up and 20 m down from the nearest terrain corner, so open shots on
// hillsides were refused; a shot wholly inside a building's box never met its walls; and a landblock without
// loose objects lost its buildings. The placement was compared with RynthNav.Baker's Scenery over 1,489
// landblocks when written: 92,034 pieces, none elsewhere.
internal static class SceneryPrecisionTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Register(Runner r)
    {
        r.Add("scenery los: a piece is the shapes AC collides with, at its size, with no padding", Shapes);
        r.Add("scenery los: a line inside a mesh's box meets its walls; a silhouette ray keeps the old rule", InsideTheBox);
        r.Add("scenery los: Sanamar's wall blocks, its open ground and gate stay clear", Sanamar);
        r.Add("scenery los: uphill lines past trees are clear, lines through a trunk are blocked", Uphill);
        r.Add("scenery los: a landblock without loose objects keeps its buildings", BuildingsAlone);
    }

    private static Vector3 V(double x, double y, double z) => new((float)x, (float)y, (float)z);
    private static bool Line(Vector3 a, Vector3 b, params BoundingVolume[] v) => RaycastEngine.IsLinearPathBlocked(a, b, v.ToList());

    private static void Shapes()
    {
        var loader = new GeometryLoader();
        var setups = (Dictionary<uint, SetupInfo>)typeof(GeometryLoader).GetField("_setupCache", Any)!.GetValue(loader)!;
        List<BoundingVolume> Place(uint id, float scale)
        {
            var into = new List<BoundingVolume>();
            loader.AddPlacedCollision(id, new Frame { OriginX = 10, OriginY = 20, OriginZ = 30 }, scale, 100f, 200f, into);
            return into;
        }

        setups[0x02000001] = new SetupInfo { PartIds = Array.Empty<uint>(), BoundingSphereRadius = 15, Height = 30, Radius = 15 };
        Check.Eq(Place(0x02000001, 1f).Count, 0, "drawing bounds alone are no obstacle: AC has nothing to collide with");

        var tree = new SetupInfo { PartIds = Array.Empty<uint>(), BoundingSphereRadius = 15 };
        tree.Spheres.Add(new CollisionSphere { Center = V(0, 0, 9), Radius = 6 });
        tree.Cylinders.Add(new CollisionCylinder { BottomCenter = V(0, 0, 0), Radius = 0.4f, Height = 5 });
        setups[0x02000002] = tree;
        var one = Place(0x02000002, 1f);
        Check.Eq(one.Count, 1, "AC takes the cylinders where a setup has both");
        var trunk = one[0];
        Check.Eq(trunk.Type, BoundingVolume.VolumeType.Cylinder, "a trunk stays round");
        Check.Eq(trunk.Min.Z, 30f, "it starts on the ground");
        Check.Eq(trunk.Max.Z, 35f, "and is as tall as AC has it");
        Check.True(Line(V(108, 220, 32), V(112, 220, 32), trunk), "the trunk stops a shot");
        Check.False(Line(V(108, 220.6, 32), V(112, 220.6, 32), trunk), "beside it is open");
        Check.False(Line(V(108, 220, 40), V(112, 220, 40), trunk), "over it is open");
        Check.False(Line(V(108, 220, 25), V(112, 220, 25), trunk), "under the hill it stands on is open");

        var big = Place(0x02000002, 2f)[0];
        Check.Eq(big.Dimensions.X, 0.8f, "a piece twice the size has twice the trunk");
        Check.Eq(big.Max.Z, 40f, "and twice the height");

        var ball = new SetupInfo { PartIds = Array.Empty<uint>() };
        ball.Spheres.Add(new CollisionSphere { Center = V(0, 0, 1), Radius = 0.5f });
        setups[0x02000003] = ball;
        var rock = Place(0x02000003, 2f)[0];
        Check.Eq(rock.Type, BoundingVolume.VolumeType.Sphere, "a sphere stays a sphere");
        Check.True(rock.Center.Z == 32f && rock.Dimensions.X == 1f, "scaled about the object's origin");
    }

    private static void InsideTheBox()
    {
        // A 20 x 20 m building with one wall across its middle (x = 10, y 0..15): a gap from y 15 to 20.
        var tris = new[]
        {
            V(10, 0, 0), V(10, 15, 0), V(10, 15, 5), V(10, 0, 0), V(10, 15, 5), V(10, 0, 5),
            V(0, 0, 0), V(0, 20, 0), V(0, 20, 5), V(20, 0, 0), V(20, 20, 0), V(20, 20, 5),
        };
        var house = GeometryLoader.MeshOf(tris);
        Check.True(Line(V(5, 5, 1), V(15, 5, 1), house), "both ends inside the box, a wall between: blocked");
        Check.False(Line(V(5, 17, 1), V(15, 17, 1), house), "through the gap: clear");
        Check.False(Line(V(2, 5, 1), V(8, 5, 1), house), "one side of the wall: clear");
        Check.True(house.RayIntersect(V(5, 5, 1), V(1, 0, 0), 10f, out float at) && Math.Abs(at - 5f) < 0.001f, "met 5 m along");
        Check.False(house.RayIntersect(V(5, 5, 1), V(1, 0, 0), 10f, out _, inBox: false), "a silhouette ray inside the box isn't tested");

        // A caster 0.3 m from a room's wall, whose second layer stands 0.15 m into the room: the shoulder ray starts in it.
        var room = GeometryLoader.MeshOf(new[]
        {
            V(0, 0, 0), V(20, 0, 0), V(20, 0, 5), V(0, 0, 0), V(20, 0, 5), V(0, 0, 5),
            V(0, 0.15, 0), V(20, 0.15, 0), V(20, 0.15, 5), V(0, 0.15, 0), V(20, 0.15, 5), V(0, 0.15, 5),
            V(0, 10, 0), V(20, 10, 0), V(20, 10, 5),
        });
        var one = new List<BoundingVolume> { room };
        Check.False(RaycastEngine.IsLinearPathBlocked(V(2, 0.45, 1), V(12, 1.2, 1), one, multiRay: true), "an open shot along the wall stays clear");
        Check.True(RaycastEngine.IsLinearPathBlocked(V(5, 5, 1), V(15, 5, 1), new List<BoundingVolume> { house }, multiRay: true), "the centre ray still meets a wall inside the box");
    }

    private static GeometryLoader? Loader() => StaticCollisionTests.Loader();

    private static void Sanamar()
    {
        var geo = Loader();
        if (geo == null) return;
        try
        {
            const uint cell = 0x33D90005;
            var fsm = new TargetingFSM(geo, new BlacklistManager());
            bool Blocked(Vector3 a, Vector3 b) => fsm.IsPathBlocked(cell, a, b, TargetingFSM.AttackType.Linear, out _);
            foreach (var target in new[] { V(9776.94, 41758, 52.008), V(9776.944, 41760.64, 52.008), V(9776.873, 41763.27, 52.008) })
                Check.True(Blocked(V(9809.829, 41761.2, 52.005), target), "a shot across the east wall");
            foreach (var (a, b) in new[] { (V(9816, 41758, 52), V(9825, 41765, 52)), (V(9760, 41724, 52), V(9800, 41724, 52)), (V(9852, 41730, 52), V(9852, 41765, 52)) })
                Check.False(Blocked(a, b), "open ground and the gate");
        }
        finally { geo.Dispose(); }
    }

    private static void Uphill()
    {
        var geo = Loader();
        if (geo == null) return;
        try
        {
            foreach (var (cell, from, to, blocked) in new (uint, Vector3, Vector3, bool)[]
                     {
                         (0xF832000E, V(47656.390, 9720.898, 48.056), V(47624.570, 9738.034, 61.450), false),
                         (0xF832000E, V(47652.380, 9722.734, 49.365), V(47627.650, 9751.185, 60.564), false),
                         (0xF832000E, V(47642.100, 9727.443, 52.721), V(47607.580, 9736.314, 70.866), false),
                         (0xF8320006, V(47625.960, 9735.265, 60.399), V(47592.710, 9746.020, 77.873), true),
                         (0xF8320006, V(47625.960, 9735.265, 60.399), V(47591.200, 9736.969, 78.350), true),
                     })
                Check.Eq(RaycastEngine.IsLinearPathBlocked(from + V(0, 0, 1), to + V(0, 0, 1), geo.GetLandblockGeometry(cell)), blocked,
                    $"the scenery's verdict to {to}");
        }
        finally { geo.Dispose(); }
    }

    private static void BuildingsAlone()
    {
        var geo = Loader();
        if (geo == null) return;
        try
        {
            var dat = (DatDatabase)typeof(GeometryLoader).GetField("_cellDat", Any)!.GetValue(geo)!;
            var parse = typeof(GeometryLoader).GetMethod("ParseLandblockObjects", Any)!;
            int tried = 0;
            for (uint lb = 0x1010; lb < 0xF0F0 && tried < 5; lb++)
            {
                var info = dat.GetFileData((lb << 16) | 0xFFFE);
                if (info == null || info.Length < 16 || BitConverter.ToUInt32(info, 8) != 0 || BitConverter.ToUInt16(info, 12) == 0) continue;
                tried++;
                var volumes = new List<BoundingVolume>();
                var cells = new HashSet<int>();
                parse.Invoke(geo, new object[] { info, lb, volumes, cells });
                Check.True(volumes.Count > 0 && cells.Count > 0, $"0x{lb:X4}: its buildings are loaded");
            }
            Check.Eq(tried, 5, "found landblocks to test");
        }
        finally { geo.Dispose(); }
    }
}
