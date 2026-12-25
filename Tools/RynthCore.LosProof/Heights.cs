using System;
using System.Collections.Generic;
using System.Linq;
using RynthCore.Plugin.RynthAi.Raycasting;

namespace RynthCore.LosProof;

// 2026-12-23: every shot was tested 1 m above the feet, whatever the monster. The server flies a bolt from two thirds
// of the caster's height to two thirds of the target's, an arrow from 0.85 of it to the target's third, half or top.
internal static partial class Program
{
    private const float Me = 1.835f;   // a character

    private static void HeightsInDungeon(List<Pair> pairs, List<TriSet> solid)
    {
        Console.WriteLine($"\n=== Monsters of different heights, landblock 0x{Lb:X4} (walls and placed objects) ===");
        var objects = _geo.GetStaticCollision(Lb).SelectMany(s => s.Parts).Select(part => new List<BoundingVolume> { part }).ToList();
        foreach (float tall in new[] { 0.5f, 1.8f, 3f })
            foreach (var (name, type, aim) in new[] { ("bolt", TargetingFSM.AttackType.Linear, -1), ("arrow", TargetingFSM.AttackType.BowArc, 1) })
            {
                _fsm.BowArcVelocity = 27.3f; _fsm.WeaponSpeedKnown = true;
                var body = new TargetingFSM.BodyHeights(Me, tall, aim);
                var (from, to) = TargetingFSM.ShotHeights(type, false, body);
                bool Object(Vector3 a, Vector3 b) => objects.Any(o => RaycastEngine.IsLinearPathBlocked(a, b, o, false));
                int hits = 0, brush = 0, missed = 0, open = 0, refused = 0, before = 0, near = 0, nearRefused = 0;
                foreach (var p in pairs)
                {
                    Vector3 leaves = p.A + new Vector3(0, 0, from), lands = p.B + new Vector3(0, 0, to);
                    bool really = Hits(leaves, lands, solid, 0.2f, 0.3f) || Object(leaves, lands);
                    if (!really)   // the shot is 0.1 m round: brushing a wall is hitting it
                    {
                        Vector3 along = lands - leaves, side = Vector3.Cross(along, new Vector3(0, 0, 1)); side = side * (0.1f / side.Length());
                        var up = new Vector3(0, 0, 0.1f);
                        really = new[] { side, side * -1f, up, up * -1f }.Any(o => Hits(leaves + o, lands + o, solid, 0.2f, 0.3f) || Object(leaves + o, lands + o));
                        if (really) brush++;
                    }
                    bool now = _fsm.IsPathBlocked(p.Cell, p.A, p.B, type, out _, body);
                    if (really) { hits++; if (!now) missed++; continue; }
                    if (p.Kind == 'M') { near++; if (now && !_fsm.IsPathBlocked(p.Cell, p.A, p.B, type, out _)) nearRefused++; continue; }
                    open++;
                    if (now) refused++;
                    if (_fsm.IsPathBlocked(p.Cell, p.A, p.B, type, out _)) before++;
                }
                Console.WriteLine($"  {name,-5} at {tall:0.0} m: hits a wall {hits} ({brush} brush it), missed {missed}; clear {open}, refused {refused} (1 m up: {before}); 1.5 m away {near}, refused only now {nearRefused}");
                Expect(hits > 100 && missed == 0, "every shot that meets a wall is blocked");
                // Nearly all of these are one doorway seen at an angle: the side rays are 0.35 m out on purpose.
                Expect(refused <= open * (tall < 1f ? 0.12 : 0.09), "few clear ones are refused");
                Expect(nearRefused == 0, "nothing 1.5 m away in the same room is newly refused");
            }
        _fsm.WeaponSpeedKnown = false; _fsm.BowArcVelocity = 25f;
    }

    /// <summary>Real spots the 1 m line got wrong, both ways: judged on ACE's own reading of the dats with the shot's
    /// size (landblock, feet, feet, how tall the target is, arrow, a wall in the way).</summary>
    private static void HeightsOutdoors()
    {
        Console.WriteLine("\n=== Monsters of different heights, outdoors ===");
        var spots = new (uint Lb, float[] P, float Tall, bool Arrow, bool Wall)[]
        {
            (0x0408, new[] { 98.22f, 129.28f, 79.73f, 108.88f, 132.63f, 81.14f }, 3.5f, false, true),
            (0x1E14, new[] { 10.96f, 33.75f, 0f, 14.78f, 40.09f, 0f }, 0.5f, false, true),
            (0x957A, new[] { 12.08f, 43.83f, 20f, 20.73f, 63.22f, 20f }, 0.5f, false, true),
            (0xD96F, new[] { 53.98f, 30.69f, 30f, 52.47f, 40.34f, 30f }, 6f, false, true),
            (0x8387, new[] { 155.88f, 7.93f, 154f, 153.76f, 28.34f, 154f }, 6f, true, true),
            (0xC98D, new[] { 2.83f, 81.76f, 4f, 5.22f, 78.92f, 4f }, 0.5f, true, true),
            (0x1035, new[] { 157.09f, 93.86f, 72f, 157.39f, 89.57f, 72f }, 1.8f, false, false),
            (0x1035, new[] { 161.90f, 83.43f, 72f, 154.28f, 105.58f, 72f }, 3.5f, false, false),
            (0x2F84, new[] { 107.23f, 147.71f, 26f, 104.92f, 156.98f, 26f }, 3.5f, true, false),
            (0x3B11, new[] { 71.90f, 99.54f, 8.01f, 69.52f, 124.09f, 9.02f }, 3.5f, true, false),
        };
        _fsm.BowArcVelocity = 25f; _fsm.WeaponSpeedKnown = true;
        foreach (var (lb, p, tall, arrow, wall) in spots)
        {
            float bx = (lb >> 8) * 192f, by = (lb & 0xFF) * 192f;
            var a = new Vector3(bx + p[0], by + p[1], p[2]); var b = new Vector3(bx + p[3], by + p[4], p[5]);
            var type = arrow ? TargetingFSM.AttackType.BowArc : TargetingFSM.AttackType.Linear;
            bool before = _fsm.IsPathBlocked((lb << 16) | 1u, a, b, type, out _);
            bool now = _fsm.IsPathBlocked((lb << 16) | 1u, a, b, type, out _, new TargetingFSM.BodyHeights(Me, tall, arrow ? 1 : -1));
            Expect(now == wall && before != wall, $"0x{lb:X4}, {(arrow ? "an arrow" : "a bolt")} at a {tall:0.0} m monster {(b - a).Length():0} m off: {(wall ? "a wall in the way" : "clear")} (1 m up said the opposite)");
        }
        _fsm.WeaponSpeedKnown = false;
    }
}
