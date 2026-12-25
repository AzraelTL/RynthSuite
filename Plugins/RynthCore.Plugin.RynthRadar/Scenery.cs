using System;

namespace RynthRadar
{
    /// <summary>One object of a scene, as the game's files give it (its size, spread and turning).</summary>
    internal struct SceneItem
    {
        public float Freq, BaseX, BaseY, DisplaceX, DisplaceY, MinScale, MaxScale, MaxRotation;
        public uint Align, WeenieObj;
    }

    /// <summary>The formula by which the game scatters outdoor trees and rocks (gx, gy are global land-vertex numbers).</summary>
    internal static class SceneryRules
    {
        private const double ToFraction = 2.3283064e-10;    // the game's 1 / 2^32
        private const uint SaltAppears = 23399, SaltShiftX = 45773, SaltShiftY = 72719, SaltSize = 32593, SaltTurn = 63127;
        private const float Cell = 24f, RoadHalf = 5f;
        private const int Cells = 8;

        // pseudo-random [0,1) for a vertex; the salt makes each use of it independent
        private static double Noise(uint gx, uint gy, uint salt)
        {
            unchecked { return (1813693831u * gy - 1109124029u * gx - salt * (1360117743u * gx * gy + 1888038839u)) * ToFraction; }
        }

        /// <summary>Which of the terrain's `count` scenes stands at this vertex.</summary>
        public static int SceneIndex(uint gx, uint gy, int count)
        {
            uint bits;
            unchecked { bits = gy * (712977289u * gx + 1813693831u) - 1109124029u * gx + 2139937281u; }
            int i = (int)(bits * ToFraction * count);
            return i < count ? i : 0;
        }

        /// <summary>Does object j of the scene appear here, and at what offset (m) from the vertex?</summary>
        public static bool Place(ref SceneItem o, uint gx, uint gy, uint j, out float offX, out float offY)
        {
            offX = offY = 0;
            if (o.WeenieObj != 0 || !(Noise(gx, gy, SaltAppears + j) < o.Freq)) return false;

            double x = o.BaseX, y = o.BaseY;
            if (o.DisplaceX > 0) x += o.DisplaceX * Noise(gx, gy, SaltShiftX + j);
            if (o.DisplaceY > 0) y += o.DisplaceY * Noise(gx, gy, SaltShiftY + j);

            uint turn;
            unchecked { turn = 1813693831u * gy - gx * (1870387557u * gy + 1109124029u) - 402451965u; }
            switch ((int)(turn * ToFraction * 4))       // quarter turns, counter-clockwise
            {
                case 0: offX = (float)x; offY = (float)y; break;
                case 1: offX = (float)-y; offY = (float)x; break;
                case 2: offX = (float)-x; offY = (float)-y; break;
                default: offX = (float)y; offY = (float)-x; break;
            }
            return true;
        }

        /// <summary>Degrees; NaN = keep the model's own turn. `downhill` is for objects that lie with the slope.</summary>
        public static double Heading(ref SceneItem o, uint gx, uint gy, uint j, double downhill)
        {
            if (o.Align != 0) return downhill;
            return o.MaxRotation > 0 ? Noise(gx, gy, SaltTurn + j) * o.MaxRotation : double.NaN;
        }

        public static float Scale(ref SceneItem o, uint gx, uint gy, uint j)
        {
            if (o.MinScale == o.MaxScale) return o.MaxScale;
            return (float)(o.MinScale * Math.Pow((double)o.MaxScale / o.MinScale, Noise(gx, gy, SaltSize + j)));
        }

        /// <summary>Is (x, y), in metres within the landblock, on a road? `terrain` = its 9 x 9 vertex words.</summary>
        public static bool OnRoad(ushort[] terrain, float x, float y)
        {
            int cx = (int)Math.Floor(x / Cell), cy = (int)Math.Floor(y / Cell);
            if (cx < 0 || cy < 0 || cx >= Cells || cy >= Cells) return false;

            // corners as x side + y side: ll = low-low, hl = high x, low y
            bool ll = Road(terrain, cx, cy), hl = Road(terrain, cx + 1, cy),
                 lh = Road(terrain, cx, cy + 1), hh = Road(terrain, cx + 1, cy + 1);
            float left = x - cx * Cell, right = Cell - left, bottom = y - cy * Cell, top = Cell - bottom;   // distances to the sides

            switch ((ll ? 1 : 0) + (hl ? 1 : 0) + (lh ? 1 : 0) + (hh ? 1 : 0))
            {
                case 0: return false;
                case 4: return true;
                case 1: return (ll || lh ? left : right) + (ll || hl ? bottom : top) < RoadHalf;
                case 2:
                    if (ll && hh) return Math.Abs(left - bottom) < RoadHalf;
                    if (hl && lh) return Math.Abs(left - top) < RoadHalf;
                    break;
            }
            return ll && lh && left < RoadHalf || hl && hh && right < RoadHalf
                || ll && hl && bottom < RoadHalf || lh && hh && top < RoadHalf;
        }

        private static bool Road(ushort[] terrain, int vx, int vy) { return (terrain[vx * 9 + vy] & 3) != 0; }
    }
}
