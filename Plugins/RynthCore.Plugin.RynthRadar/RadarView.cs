// RynthRadar - RadarView.cs
// The round radar that is also the map (2026-12-07: "for the most part the radar can serve as the map with mouse
// wheel in and out capability"), drawn with ImGui for rynth-host. rynth-host sends the
// client draw lists and only the font picture, so everything is drawn from triangles and lines:
//   - a dungeon: my level's floors night-blue, lit along the walls (fading inward), ramps warm, the faint 10 m
//     dungeon grid, cyan-white walls with a soft glow outside them, the levels below dark and fading with depth;
//   - outdoors: the land by terrain type, lit from the north-west, roads, roofs with a lit rim and a drop shadow,
//     walls, trees with a lit side, rocks; towns, lifestones and portals from the places catalog; wheel out to a world map;
//   - marks: monsters, players, NPCs as dots, portals glowing rings with their names, doors as a bar across the
//     doorway (dashed when open), corpses as an X, the selection ringed gold, me as the arrow; the rest as small
//     triangles on the rim pointing their way;
//   - rings: round steps, the thrown ring (40 m) and the bow ring (78 m); the bronze bezel with ticks and
//     N/E/S/W (they turn in heading-up), the place name and coordinates low inside, a scale bar.
// 2026-12-13: "lets bring our shapes and looks back but just make it so that rynth themes impact the colors".
// Every colour is worked out from the Rynth theme each frame (Palette): the default theme lands on the radar's own colours,
// another theme recolours the radar; monsters stay red, players green, the selection gold, tinted to the theme.
// Mouse: wheel zooms, click selects a dot, double-click uses it, drag the map to pan it (12-16; "Me" goes back),
// drag the rim to move the window, N flips
// north-up / heading-up, a click on the coordinates copies them.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;
using RynthCore.Plugin.Shared.RynthUi;
using RynthCore.PluginSdk;

namespace RynthRadar
{
    /// <summary>The radar's colours from the Rynth theme (ImGui ABGR). Default theme = the radar's own palette.</summary>
    internal sealed class Palette
    {
        public uint Bg, Floor, FloorLit, Ramp, RampLit, Wall, Glow, Lower, LowerEdge, Grid;
        public uint Road, RoadEdge, Roof, RoofEdge, ObjFill, ObjEdge, Shadow, Tree, TreeLit, Rock;
        public uint Monster, Player, PkEnemy, PkAlly, Npc, Vendor, Portal, PortalGlow, PortalCore, Door, DoorDark, DoorOpen, Corpse, Life, Place, Edge, Gold;
        public uint Ring, RingInk, Bow, BowInk, Thrown, ThrownInk, Plate, Label, Town, Caption, Coords, Note;
        public uint BezelLight, BezelDark, BezelLine, BezelHi, Tick, Disc, Letter, NorthUp, NorthHead, Me, MeEdge, MeHalo;
        public uint TerrainTint; public float TerrainTintK;
        private uint _key;

        // RGB helpers on ABGR
        private static Vector3 V(uint c) => new Vector3(c & 0xFF, (c >> 8) & 0xFF, (c >> 16) & 0xFF);
        private static uint U(Vector3 v, int a = 255) =>
            ((uint)a << 24) | ((uint)Math.Clamp((int)MathF.Round(v.Z), 0, 255) << 16) | ((uint)Math.Clamp((int)MathF.Round(v.Y), 0, 255) << 8) | (uint)Math.Clamp((int)MathF.Round(v.X), 0, 255);
        public static uint Mix(uint a, uint b, float t, int alpha = 255) => U(Vector3.Lerp(V(a), V(b), Math.Clamp(t, 0, 1)), alpha);
        public static uint A(uint c, int alpha) => (c & 0x00FFFFFF) | ((uint)Math.Clamp(alpha, 0, 255) << 24);
        public static uint Rgb(int r, int g, int b) => 0xFF000000u | ((uint)b << 16) | ((uint)g << 8) | (uint)r;
        private static uint Scale(uint c, float k) => U(V(c) * k);

        /// <summary>Re-worked out when the theme's colours change.</summary>
        private int _colorVersion = -1;
        private Settings _from;

        /// <summary>0xRRGGBB (as the settings keep a colour) from a picker's red, green, blue (0..1).</summary>
        public static uint ToRgb(Vector3 v) =>
            ((uint)Math.Clamp((int)MathF.Round(v.X * 255), 0, 255) << 16) | ((uint)Math.Clamp((int)MathF.Round(v.Y * 255), 0, 255) << 8) | (uint)Math.Clamp((int)MathF.Round(v.Z * 255), 0, 255);
        private static uint FromRgb(uint rgb) => Rgb((int)((rgb >> 16) & 0xFF), (int)((rgb >> 8) & 0xFF), (int)(rgb & 0xFF));

        /// <summary>The colour now in use for a settings key (Settings.ColorKeys).</summary>
        public uint Shown(string key) => key switch
        {
            "pkEnemy" => PkEnemy, "pkAlly" => PkAlly, "player" => Player, "monster" => Monster, "npc" => Npc, "vendor" => Vendor,
            "portal" => Portal, "door" => Door, "corpse" => Corpse, "lifestone" => Life, "selection" => Gold, _ => 0xFFFFFFFF,
        };

        /// <summary>The theme's colours, then the ones the player set (Radar Settings).</summary>
        public void Update(Settings set)
        {
            if (set != null && (set.ColorVersion != _colorVersion || !ReferenceEquals(set, _from))) { _key = 0; _colorVersion = set.ColorVersion; _from = set; }
            if (!Update() || set == null) return;
            if (set.TryColor("pkEnemy", out uint c)) PkEnemy = FromRgb(c);
            if (set.TryColor("pkAlly", out c)) PkAlly = FromRgb(c);
            if (set.TryColor("player", out c)) Player = FromRgb(c);
            if (set.TryColor("monster", out c)) Monster = FromRgb(c);
            if (set.TryColor("npc", out c)) Npc = FromRgb(c);
            if (set.TryColor("vendor", out c)) Vendor = FromRgb(c);
            if (set.TryColor("portal", out c)) { Portal = FromRgb(c); PortalGlow = A(Portal, 70); }
            if (set.TryColor("door", out c)) Door = FromRgb(c);
            if (set.TryColor("corpse", out c)) Corpse = FromRgb(c);
            if (set.TryColor("lifestone", out c)) Life = FromRgb(c);
            if (set.TryColor("selection", out c)) Gold = A(FromRgb(c), 240);
        }

        /// <summary>True when the colours were worked out again (the theme changed).</summary>
        public bool Update()
        {
            uint acc = RynthUi.Color(RynthUiColor.Accent), hi = RynthUi.Color(RynthUiColor.Highlight), bg = RynthUi.Color(RynthUiColor.Background);
            uint title = RynthUi.Color(RynthUiColor.TitleBar), button = RynthUi.Color(RynthUiColor.Button), border = RynthUi.Color(RynthUiColor.Border);
            uint txt = RynthUi.Color(RynthUiColor.Text), mut = RynthUi.Color(RynthUiColor.TextMuted);
            uint red = RynthUi.Color(RynthUiColor.Red), green = RynthUi.Color(RynthUiColor.Green);
            uint key = acc * 31 + hi * 17 + bg * 13 + button * 7 + border * 5 + txt * 3 + mut + red * 11 + green * 19 + title * 23;
            if (key == _key && _key != 0) return false;
            _key = key;
            uint black = Rgb(0, 0, 0), white = Rgb(255, 255, 255);

            // a dungeon: 13,15,23 / 44,74,104 / 84,134,170 / 178,228,246 / 40,84,110 / 104,84,50 / 156,124,70
            Bg = Mix(bg, title, 0.35f);
            Floor = Mix(button, border, 0.6f);
            FloorLit = Mix(border, acc, 0.35f);
            Wall = Mix(acc, txt, 0.55f);
            Glow = Mix(bg, acc, 0.35f);
            Ramp = Mix(bg, hi, 0.42f);
            RampLit = Mix(bg, hi, 0.65f);
            Lower = Mix(Bg, border, 0.28f);
            LowerEdge = Mix(Bg, border, 0.55f);
            Grid = A(black, 46);

            // outdoors
            TerrainTint = Mix(bg, acc, 0.25f); TerrainTintK = 0.10f;
            Road = Mix(Rgb(150, 132, 98), hi, 0.12f); RoadEdge = Mix(Rgb(112, 98, 72), bg, 0.15f);
            Roof = Mix(Rgb(96, 84, 78), title, 0.25f); RoofEdge = Mix(Rgb(170, 156, 140), txt, 0.2f);
            ObjFill = Mix(Rgb(128, 124, 116), mut, 0.15f); ObjEdge = Mix(Rgb(150, 146, 136), txt, 0.15f);
            Shadow = A(Mix(black, bg, 0.2f), 90);
            Tree = Mix(Rgb(38, 74, 40), green, 0.12f); TreeLit = Mix(Rgb(64, 108, 58), green, 0.15f); Rock = Mix(Rgb(122, 118, 108), mut, 0.15f);

            // marks: kept recognisable, tinted to the theme
            // Fixed, not tinted: an enemy player killer red, one of my allegiance green, any other player white,
            // monsters brownish yellow (so a monster is never mistaken for an enemy).
            Monster = Rgb(201, 162, 39);
            Player = Rgb(255, 255, 255);
            PkEnemy = Rgb(255, 42, 42);
            PkAlly = Rgb(51, 221, 85);
            Npc = Mix(Rgb(96, 168, 255), acc, 0.25f);
            Vendor = Mix(Rgb(120, 200, 255), acc, 0.3f);
            Portal = Mix(Rgb(225, 150, 255), acc, 0.15f);
            PortalGlow = A(Mix(Rgb(200, 110, 255), acc, 0.15f), 70);
            PortalCore = Mix(Rgb(250, 235, 255), txt, 0.3f);
            Place = A(Mix(Rgb(200, 130, 255), acc, 0.15f), 210);
            Door = Mix(Rgb(206, 146, 82), hi, 0.2f); DoorDark = A(Mix(Rgb(20, 12, 6), bg, 0.3f), 220); DoorOpen = A(Mix(Rgb(186, 132, 78), hi, 0.2f), 150);
            Corpse = Mix(Rgb(240, 205, 80), hi, 0.4f);
            Life = Mix(Rgb(120, 220, 255), acc, 0.4f);
            Gold = A(Mix(Rgb(250, 214, 90), hi, 0.5f), 240);
            Edge = A(Mix(black, bg, 0.3f), 200);
            Me = Mix(white, txt, 0.5f); MeEdge = Mix(Rgb(20, 30, 40), bg, 0.4f); MeHalo = A(Me, 60);

            // rings, text
            Ring = A(Mix(Rgb(230, 230, 240), txt, 0.5f), 70); RingInk = A(Mix(Rgb(230, 230, 240), mut, 0.5f), 150);
            Bow = A(Mix(Rgb(236, 196, 92), hi, 0.5f), 150); BowInk = A(Bow, 210);
            Thrown = A(Mix(Rgb(120, 220, 210), acc, 0.4f), 150); ThrownInk = A(Thrown, 210);
            Plate = A(Mix(Rgb(10, 8, 20), bg, 0.5f), 170);
            Label = Mix(Rgb(236, 214, 255), txt, 0.4f);
            Town = Mix(Rgb(246, 222, 150), hi, 0.35f);
            Caption = Mix(Rgb(236, 210, 140), hi, 0.35f);
            Coords = Mix(Rgb(240, 236, 220), txt, 0.5f);
            Note = mut;

            // the bezel: bronze (222,186,110 -> 70,50,26) from the theme's highlight
            BezelLight = Mix(Mix(Mix(Rgb(222, 186, 110), hi, 0.55f), acc, 0.14f), txt, 0.1f);
            BezelDark = Mix(Mix(Mix(Rgb(70, 50, 26), Scale(hi, 0.3f), 0.55f), Scale(acc, 0.3f), 0.18f), bg, 0.25f);
            BezelLine = A(Mix(Rgb(30, 20, 10), bg, 0.4f), 230);
            BezelHi = A(Mix(Rgb(255, 236, 180), Mix(hi, white, 0.5f), 0.55f), 120);
            Tick = A(Mix(Rgb(40, 28, 12), bg, 0.4f), 200);
            Disc = A(Mix(Rgb(26, 18, 10), bg, 0.45f), 240);
            Letter = A(Mix(Rgb(250, 236, 200), Mix(hi, txt, 0.4f), 0.35f), 255);   // brighter, full opacity (12-15)
            NorthUp = Mix(Rgb(250, 120, 90), red, 0.4f);
            NorthHead = Mix(Rgb(120, 220, 240), acc, 0.5f);
            return true;
        }

        public uint Grade(uint terrain) => Mix(terrain, TerrainTint, TerrainTintK);
    }

    internal sealed class RadarView
    {
        private ImDrawListPtr _dl;
        private Vector2 _c, _uv;
        private float _r, _b, _s;              // map radius (px), bezel width, scale (px a metre)
        // The gold arrow (2026-12-15): a goal outdoors, in map metres; set from coordinates
        // the player types in chat or /radar arrow, cleared within 5 m or by /radar arrow off
        /// <summary>A distance in the radar's units: metres/km, or yards/miles (Settings.Imperial).</summary>
        public bool Imperial;
        public bool AllLevels;
        public string Dist(double metres, bool round = true)
        {
            if (Imperial)
            {
                double yd = metres * 1.0936133;
                return yd < 1760 ? Math.Round(yd) + " yd" : (yd / 1760).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " mi";
            }
            return metres < 1000 ? Math.Round(metres) + " m" : (metres / 1000).ToString(round ? "0.0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " km";
        }
        public bool GoalOn; public float GoalX, GoalY; public string GoalText = "";
        private float _half;       // half the radar's square side (its corners sit outside the ring)
        private double _srvTime;   // the server's game clock (host time sync), for day and night
        private float _meX, _meY, _meZ, _hd;   // the map's centre: map metres (world outdoors, landblock in a dungeon); heading (deg, clockwise from north)
        private float _pX, _pY;                // where I am (the centre is me plus the pan)
        private float _panX, _panY;            // map metres; stays until "Me" is clicked, or the map changes (in or out, another dungeon)
        private bool _panning, _panOut; private int _panLb = -1;
        private Vector2 _meBtnMin, _meBtnMax; private bool _meBtn;
        private Vector2 _rmA, _rmB, _rmC; private bool _resizing;   // the gold corner: drag it to size the radar
        private Vector2 _rsMouse; private float _rsSide;             // where the drag on it began, and the size then
        /// <summary>The size the corner was dragged to (0 = none), for the window to ask its host for: RynthCore draws
        /// the radar inside a panel, where SetWindowSize doesn't reach, and resizes to it when the mouse is let go.</summary>
        public float WantSide;
        private int _wantFrames;
        private bool _out, _rot;
        private int _lb;
        private bool _dragOk;
        private Things _things;
        private RynthCoreHost _h;
        private readonly Palette _pal = new Palette();
        internal Palette Pal => _pal;
        private Settings _set;
        /// <summary>The gear (or a right click) was pressed: the plugin opens or closes Radar Settings.</summary>
        public bool WantSettings;
        private Vector2 _gearMin, _gearMax;
        private Vector2 _nAt = new Vector2(-999), _coordsMin, _coordsMax;
        private string _coordsCopy, _plateTown;
        private readonly List<(Vector2 At, uint Id, string Name, Kind Kind, uint Color)> _hits = new List<(Vector2, uint, string, Kind, uint)>();
        private readonly List<(Vector2 Min, Vector2 Max)> _labels = new List<(Vector2, Vector2)>();
        private readonly HashSet<string> _labelled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, float[]> _doorSpans = new Dictionary<uint, float[]>();
        private float _spansBand = float.NaN; private int _spansLb;
        private static readonly Vector2[] Unit = MakeUnit(72);

        private static Vector2[] MakeUnit(int n)
        {
            var u = new Vector2[n];
            for (int i = 0; i < n; i++) u[i] = new Vector2((float)Math.Cos(i * Math.PI * 2 / n), (float)Math.Sin(i * Math.PI * 2 / n));
            return u;
        }

        // ------------------------------------------------------------------ the frame

        public void Draw(RynthCoreHost h, MapWorld world, Things things, Settings set, float w, float hgt)
        {
            if (KeepPlace(set)) return;   // moved back this frame: draw from the next, at the right spot
            Vector2 origin = ImGui.GetCursorScreenPos();
            if (w < 40 || hgt < 40) return;
            _h = h;
            _pal.Update(set);
            _set = set;
            float side = Math.Min(w, Math.Max(w / 2, hgt - PlateRoom));   // the ring's square; the plate is under it
            _half = side / 2;
            _c = origin + new Vector2(w / 2, side / 2);
            _b = Math.Max(11f, side / 18f);   // 12-15 (N/E/S/W hard to see): wider band, was side/24, min 8
            _r = side / 2 - _b - 10;   // room outside the bezel for the rim triangles
            _dl = ImGui.GetWindowDrawList();
            _uv = ImGui.GetFontTexUvWhitePixel();
            _hits.Clear(); _labels.Clear(); _labelled.Clear();
            _things = things;
            _coordsCopy = null;

            ImGui.SetCursorScreenPos(origin);
            ImGui.InvisibleButton("##ehradar", new Vector2(w, hgt));
            bool hovered = ImGui.IsItemHovered();
            bool pressed = ImGui.IsItemClicked(ImGuiMouseButton.Left);
            bool active = ImGui.IsItemActive();

            if (!h.TryGetPlayerPose(out uint cell, out float px, out float py, out float pz, out _, out _, out _, out _) || cell == 0)
            {
                Disc(); Bezel(); Note("where am I?");
                if (pressed) _dragOk = true;
                if (_dragOk && active) h.PanelDragWithLastItem(); else _dragOk = false;
                return;
            }
            // Host.TryGetPlayerHeading is 0 = East, counter-clockwise (RynthAi PlayerCompass); the radar wants a compass
            // bearing (0 = North, clockwise). 12-13: heading-up showed the building behind him in front.
            if (h.TryGetPlayerHeading(out float rawHd)) _hd = (float)(((90.0 - rawHd) % 360.0 + 360.0) % 360.0);
            _srvTime = h.HasGetServerTime ? h.GetServerTime() : 0;
            // Mattekar doesn't pass the server's clock on (12-15): ACE's game clock is real time counted from a fixed point
            // (ACE.Common DerethDateTime.UtcNowToEMUTime: UTC-5 since 2017-01-31 12:00, and it runs in real seconds)
            if (!(_srvTime > 0)) _srvTime = (DateTime.UtcNow.AddHours(-5) - new DateTime(2017, 1, 31, 12, 0, 0)).TotalSeconds;
            _lb = (int)(cell >> 16);
            int low = (int)(cell & 0xFFFF);
            _out = low < 0x100 || world == null || world.IsBuildingCell(_lb, low) != false;
            _rot = !set.NorthUp;
            if (_out) { _pX = ((_lb >> 8) & 0xFF) * 192f + px; _pY = (_lb & 0xFF) * 192f + py; }
            else { _pX = px; _pY = py; }
            _plateTown = _out ? Catalog.NearestTown(_pX, _pY, 1500) : null;
            _meZ = pz;
            _s = _out ? set.ScaleOut : set.ScaleIn;
            // the pan: outdoors in world metres (kept across landblocks), in a dungeon in its own (dropped on leaving it)
            if (_out != _panOut || !_out && _lb != _panLb) { _panX = _panY = 0; _panning = false; }
            _panOut = _out; _panLb = _lb;
            // the gold corner (12-16): the window is sized from the radar's own corner and kept square
            if (_resizing && active)
            {
                // the corner sits about 0.85 of the way out along the diagonal, so the size changes by the drag / 0.85
                // and the corner stays under the mouse
                Vector2 dm = ImGui.GetMousePos() - _rsMouse;
                float want = Math.Max(150f, _rsSide + (dm.X + dm.Y) / 2 / 0.854f);
                ImGui.SetWindowSize(new Vector2(want, want + PlateRoom) + ImGui.GetWindowSize() - new Vector2(w, hgt));
                WantSide = want; _wantFrames = 0;
            }
            else if (!active) _resizing = false;
            // asked for over a few frames after the drag, then dropped, so a host that limits the size isn't fought
            if (!_resizing && WantSide > 0 && (++_wantFrames > 3 || Math.Abs(side - WantSide) < 2)) WantSide = 0;
            if (_panning && active)
            {
                Vector2 d = ImGui.GetIO().MouseDelta;
                float rx = d.X / _s, ry = -d.Y / _s, dx = rx, dy = ry;
                if (_rot) { double a = _hd * Math.PI / 180; float c = (float)Math.Cos(a), sn = (float)Math.Sin(a); dx = rx * c + ry * sn; dy = -rx * sn + ry * c; }
                _panX -= dx; _panY -= dy;   // the map follows the mouse
            }
            else if (!active) _panning = false;
            _meX = _pX + _panX; _meY = _pY + _panY;

            if (hovered && ImGui.GetIO().MouseWheel != 0)
            {
                float f = ImGui.GetIO().MouseWheel > 0 ? 1.25f : 0.8f;
                _s = Math.Max(_out ? 0.03f : 0.5f, Math.Min(12f, _s * f));
                if (_out) set.ScaleOut = _s; else set.ScaleIn = _s;
                set.Changed();
            }

            Disc();
            if (world == null) Note("no map files (client_cell_1.dat)");
            else if (_out) DrawOutdoors(world);
            else DrawDungeon(world);
            if (!Panned && set.RangeRings) Rings();   // distances from me: they'd sit off centre
            DrawThings(things, world);
            DrawMe();
            // ScaleBar() removed 12-15: the labelled range rings already give the distances
            if (set.Plate) Captions();
            Bezel();
            if (set.RimMarks) RimMarks();
            GoalArrow();
            if (set.Clock) DayNight();
            MeButton();
            GearButton();
            ResizeMark();
            if (_resizing && Math.Abs(side - WantSide) > 2)   // the size it will be when let go
            {
                _dl.PushClipRectFullScreen();
                _dl.AddCircle(origin + new Vector2(WantSide / 2), WantSide / 2 - 2, Palette.A(Palette.Rgb(255, 226, 140), 220), 96, 1.5f);
                _dl.PopClipRect();
            }

            Vector2 mouse = ImGui.GetMousePos();
            var pick = hovered ? Pick(mouse) : default;
            if (set.HoverNames && pick.Id != 0 && !string.IsNullOrEmpty(pick.Name))
            {
                Vector2 sz = ImGui.CalcTextSize(pick.Name);
                Vector2 at = new Vector2(Math.Max(_c.X - _r, Math.Min(_c.X + _r - sz.X, pick.At.X - sz.X / 2)), pick.At.Y - sz.Y - 9);
                _dl.AddRectFilled(at - new Vector2(3, 1), at + sz + new Vector2(3, 1), Palette.A(_pal.Plate, 215));
                _dl.AddText(at, _pal.Coords, pick.Name);
            }

            if (pressed)
            {
                _dragOk = false;
                if (InTri(mouse, _rmA, _rmB, _rmC)) { _resizing = true; _rsMouse = mouse; _rsSide = w; }
                else if (mouse.X >= _gearMin.X && mouse.X <= _gearMax.X && mouse.Y >= _gearMin.Y && mouse.Y <= _gearMax.Y) WantSettings = true;
                else if (_meBtn && mouse.X >= _meBtnMin.X && mouse.X <= _meBtnMax.X && mouse.Y >= _meBtnMin.Y && mouse.Y <= _meBtnMax.Y) { _panX = _panY = 0; }
                else if (Vector2.DistanceSquared(mouse, _nAt) <= (_b / 2 + 4) * (_b / 2 + 4)) { set.NorthUp = !set.NorthUp; set.Changed(); }
                else if (_coordsCopy != null && mouse.X >= _coordsMin.X && mouse.X <= _coordsMax.X && mouse.Y >= _coordsMin.Y && mouse.Y <= _coordsMax.Y)
                {
                    bool ok = Clip.Copy(_coordsCopy);
                    h.WriteToChat(ok ? "[Radar] Copied " + _coordsCopy : "[Radar] Couldn't copy " + _coordsCopy, 1);
                }
                else if (pick.Id != 0) { if (!h.SelectItem(pick.Id)) h.SetSelectedObjectId(pick.Id); }
                else if (Vector2.DistanceSquared(mouse, _c) <= _r * _r) _panning = true;   // in the map: pan
                else _dragOk = true;   // the rim and the corners: move the window
            }
            if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right)) WantSettings = true;
            if (hovered && pick.Id != 0 && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) h.UseObject(pick.Id);
            if (_dragOk && active) h.PanelDragWithLastItem(); else if (!active) _dragOk = false;
        }

        private (Vector2 At, uint Id, string Name, Kind Kind) Pick(Vector2 m)
        {
            float best = 81;
            (Vector2, uint, string, Kind) found = default;
            foreach (var t in _hits)
            {
                if (Vector2.DistanceSquared(t.At, _c) > _r * _r) continue;
                float d = Vector2.DistanceSquared(t.At, m);
                if (d < best) { best = d; found = (t.At, t.Id, t.Name, t.Kind); }
            }
            return found;
        }

        // ------------------------------------------------------------------ geometry

        private Vector2 V(float x, float y)
        {
            float dx = x - _meX, dy = y - _meY;
            if (_rot)
            {
                double a = _hd * Math.PI / 180; float c = (float)Math.Cos(a), sn = (float)Math.Sin(a);
                float rx = dx * c - dy * sn, ry = dx * sn + dy * c;
                dx = rx; dy = ry;
            }
            return new Vector2(_c.X + dx * _s, _c.Y - dy * _s);
        }

        private bool Inside(Vector2 p, float pad = 0) => Vector2.DistanceSquared(p, _c) <= (_r - pad) * (_r - pad);

        private struct P { public Vector2 Pos; public Vector4 Col; }
        private readonly List<P> _poly = new List<P>(16), _tmp = new List<P>(16);

        /// <summary>A filled triangle with a colour at each corner, cut to the ring.</summary>
        private void Tri(Vector2 a, uint ca, Vector2 b, uint cb, Vector2 c, uint cc)
        {
            float r2 = _r * _r;
            bool ia = Vector2.DistanceSquared(a, _c) <= r2, ib = Vector2.DistanceSquared(b, _c) <= r2, ic = Vector2.DistanceSquared(c, _c) <= r2;
            if (ia && ib && ic) { Emit(a, ca, b, cb, c, cc); return; }
            float minX = Math.Min(a.X, Math.Min(b.X, c.X)), maxX = Math.Max(a.X, Math.Max(b.X, c.X));
            float minY = Math.Min(a.Y, Math.Min(b.Y, c.Y)), maxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
            float qx = Math.Max(minX, Math.Min(_c.X, maxX)) - _c.X, qy = Math.Max(minY, Math.Min(_c.Y, maxY)) - _c.Y;
            if (qx * qx + qy * qy > r2) return;
            _poly.Clear();
            _poly.Add(new P { Pos = a, Col = ImGui.ColorConvertU32ToFloat4(ca) });
            _poly.Add(new P { Pos = b, Col = ImGui.ColorConvertU32ToFloat4(cb) });
            _poly.Add(new P { Pos = c, Col = ImGui.ColorConvertU32ToFloat4(cc) });
            int n = Unit.Length;
            for (int i = 0; i < n && _poly.Count >= 3; i++)
            {
                Vector2 e0 = _c + Unit[i] * _r, e1 = _c + Unit[(i + 1) % n] * _r;
                Vector2 dir = e1 - e0;
                bool allIn = true;
                foreach (P q in _poly) if (Cross(dir, q.Pos - e0) < 0) { allIn = false; break; }
                if (allIn) continue;
                _tmp.Clear();
                for (int k = 0; k < _poly.Count; k++)
                {
                    P s = _poly[k], t = _poly[(k + 1) % _poly.Count];
                    float ds = Cross(dir, s.Pos - e0), dt = Cross(dir, t.Pos - e0);
                    if (ds >= 0) _tmp.Add(s);
                    if ((ds >= 0) != (dt >= 0))
                    {
                        float f = ds / (ds - dt);
                        _tmp.Add(new P { Pos = Vector2.Lerp(s.Pos, t.Pos, f), Col = Vector4.Lerp(s.Col, t.Col, f) });
                    }
                }
                _poly.Clear(); _poly.AddRange(_tmp);
            }
            if (_poly.Count < 3) return;
            uint c0 = ImGui.ColorConvertFloat4ToU32(_poly[0].Col);
            for (int k = 1; k + 1 < _poly.Count; k++)
                Emit(_poly[0].Pos, c0, _poly[k].Pos, ImGui.ColorConvertFloat4ToU32(_poly[k].Col), _poly[k + 1].Pos, ImGui.ColorConvertFloat4ToU32(_poly[k + 1].Col));
        }

        private void Quad(Vector2 a, uint ca, Vector2 b, uint cb, Vector2 c, uint cc, Vector2 d, uint cd)
        {
            Tri(a, ca, b, cb, c, cc);
            Tri(a, ca, c, cc, d, cd);
        }

        private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

        private void Emit(Vector2 a, uint ca, Vector2 b, uint cb, Vector2 c, uint cc)
        {
            _dl.PrimReserve(3, 3);
            _dl.PrimVtx(a, _uv, ca);
            _dl.PrimVtx(b, _uv, cb);
            _dl.PrimVtx(c, _uv, cc);
        }

        /// <summary>A wide line cut to the ring along its edges too: Line cuts only its middle, so zoomed in the square
        /// end of a road stuck out past the bezel.</summary>
        private void Band(Vector2 a, Vector2 b, uint col, float th)
        {
            Vector2 d = b - a;
            float len = d.Length();
            if (len < 1e-3f) return;
            Vector2 n = new Vector2(-d.Y, d.X) * (th / 2 / len);
            Quad(a + n, col, b + n, col, b - n, col, a - n, col);
        }

        /// <summary>A filled circle cut to the ring.</summary>
        private void Blob(Vector2 p, float r, uint col)
        {
            if (Inside(p, r)) { _dl.AddCircleFilled(p, r, col, 12); return; }
            if (Vector2.Distance(p, _c) >= _r + r) return;
            for (int i = 0; i < Unit.Length; i += 6) Tri(p, col, p + Unit[i] * r, col, p + Unit[(i + 6) % Unit.Length] * r, col);
        }

        /// <summary>A line cut to the ring (less a margin).</summary>
        private void Line(Vector2 a, Vector2 b, uint col, float th, float pad = 0)
        {
            float r = _r - pad;
            Vector2 d = b - a, f = a - _c;
            float A = Vector2.Dot(d, d);
            if (A < 1e-6f) return;
            float B = 2 * Vector2.Dot(f, d), Cc = Vector2.Dot(f, f) - r * r;
            float disc = B * B - 4 * A * Cc;
            if (disc <= 0) return;
            float sq = (float)Math.Sqrt(disc);
            float t0 = Math.Max(0, (-B - sq) / (2 * A)), t1 = Math.Min(1, (-B + sq) / (2 * A));
            if (t0 >= t1) return;
            _dl.AddLine(a + d * t0, a + d * t1, col, th);
        }

        private void Dashed(Vector2 a, Vector2 b, uint col, float th, float dash)
        {
            float len = Vector2.Distance(a, b);
            if (len < 0.5f) return;
            Vector2 u = (b - a) / len;
            for (float t = 0; t < len; t += dash * 2) Line(a + u * t, a + u * Math.Min(len, t + dash), col, th);
        }

        // ------------------------------------------------------------------ the ground

        private void Disc() { _dl.AddCircleFilled(_c, _r + 1, _pal.Bg, 96); }

        private void DrawOutdoors(MapWorld world)
        {
            float reach = _r / _s * 1.42f;
            int lx0 = Math.Max(0, (int)Math.Floor((_meX - reach) / 192)), lx1 = Math.Min(0xFE, (int)Math.Floor((_meX + reach) / 192));
            int ly0 = Math.Max(0, (int)Math.Floor((_meY - reach) / 192)), ly1 = Math.Min(0xFE, (int)Math.Floor((_meY + reach) / 192));
            float tilePx = 192 * _s;
            int k = 1;
            while (k < 8 && 24 * k * _s < 7) k *= 2;
            int every = tilePx >= 4 ? 1 : (int)Math.Ceiling(4 / tilePx);
            float reach2 = _r / _s + 192 * every * 0.75f;

            for (int lx = lx0 - lx0 % every; lx <= lx1; lx += every)
                for (int ly = ly0 - ly0 % every; ly <= ly1; ly += every)
                {
                    float ox = lx * 192f, oy = ly * 192f;
                    float cx = ox + 96 * every, cy = oy + 96 * every;
                    if ((cx - _meX) * (cx - _meX) + (cy - _meY) * (cy - _meY) > reach2 * reach2) continue;
                    LandTile t = world.Land((lx << 8) | ly);
                    if (t == null || t.None) continue;
                    if (k >= 8 && (tilePx < 10 || every > 1))
                    {
                        float sz = 192f * every;
                        uint g = _pal.Grade(t.Avg);
                        Quad(V(ox, oy), g, V(ox + sz, oy), g, V(ox + sz, oy + sz), g, V(ox, oy + sz), g);
                        continue;
                    }
                    for (int x = 0; x < 8; x += k)
                        for (int y = 0; y < 8; y += k)
                        {
                            float qx = ox + (x + k / 2f) * 24, qy = oy + (y + k / 2f) * 24;
                            float lim = _r / _s + 24 * k;
                            if ((qx - _meX) * (qx - _meX) + (qy - _meY) * (qy - _meY) > lim * lim) continue;
                            int sw = x * 9 + y, se = (x + k) * 9 + y, ne = (x + k) * 9 + y + k, nw = x * 9 + y + k;
                            Quad(V(ox + x * 24, oy + y * 24), _pal.Grade(t.Col[sw]), V(ox + (x + k) * 24, oy + y * 24), _pal.Grade(t.Col[se]),
                                 V(ox + (x + k) * 24, oy + (y + k) * 24), _pal.Grade(t.Col[ne]), V(ox + x * 24, oy + (y + k) * 24), _pal.Grade(t.Col[nw]));
                        }
                    if (_s >= 0.12f && t.Roads.Length > 0)
                    {
                        // a darker rim under the road
                        float th = Math.Max(1f, 13f * _s);
                        for (int i = 0; i + 3 < t.Roads.Length; i += 4)
                            Band(V(ox + t.Roads[i], oy + t.Roads[i + 1]), V(ox + t.Roads[i + 2], oy + t.Roads[i + 3]), _pal.RoadEdge, th + (_s >= 0.6f ? 2f : 0f));
                        for (int i = 0; i + 3 < t.Roads.Length; i += 4)
                            Band(V(ox + t.Roads[i], oy + t.Roads[i + 1]), V(ox + t.Roads[i + 2], oy + t.Roads[i + 3]), _pal.Road, th);
                        if (_s >= 0.35f)
                            for (int i = 0; i + 3 < t.Roads.Length; i += 4)
                            {
                                Vector2 a = V(ox + t.Roads[i], oy + t.Roads[i + 1]), b = V(ox + t.Roads[i + 2], oy + t.Roads[i + 3]);
                                Blob(a, th / 2, _pal.Road);   // round joints
                                Blob(b, th / 2, _pal.Road);
                            }
                    }
                }

            if (_s >= 0.5f)
            {
                int mx = (int)(_meX / 192), my = (int)(_meY / 192), span = _s >= 1.2f ? 1 : 2;
                var near = new List<(float Ox, float Oy, Shapes S)>();
                for (int lx = Math.Max(0, mx - span); lx <= Math.Min(0xFE, mx + span); lx++)
                    for (int ly = Math.Max(0, my - span); ly <= Math.Min(0xFE, my + span); ly++)
                    {
                        float ox = lx * 192f, oy = ly * 192f;
                        float cx = ox + 96, cy = oy + 96, lim = _r / _s + 140;
                        if ((cx - _meX) * (cx - _meX) + (cy - _meY) * (cy - _meY) > lim * lim) continue;
                        Shapes s = world.ShapesOf((lx << 8) | ly);
                        if (s != null) near.Add((ox, oy, s));
                    }
                Vector2 sh = new Vector2(Math.Min(4f, 1 + _s), Math.Min(4f, 1 + _s));
                // drop shadows, then walls and objects, then roofs, then their lit rims
                foreach (var (ox, oy, s) in near) { Fill(s.Roofs, ox, oy, _pal.Shadow, sh); Fill(s.Objs, ox, oy, _pal.Shadow, sh); }
                foreach (var (ox, oy, s) in near) { Fill(s.Objs, ox, oy, _pal.ObjFill, Vector2.Zero); }
                foreach (var (ox, oy, s) in near) { Fill(s.Roofs, ox, oy, _pal.Roof, Vector2.Zero); }
                float rim = Math.Max(1f, Math.Min(2f, _s * 0.6f));
                foreach (var (ox, oy, s) in near)
                {
                    for (int i = 0; i + 3 < s.ObjEdges.Length; i += 4)
                        Line(V(ox + s.ObjEdges[i], oy + s.ObjEdges[i + 1]), V(ox + s.ObjEdges[i + 2], oy + s.ObjEdges[i + 3]), _pal.ObjEdge, 1f);
                    for (int i = 0; i + 3 < s.RoofEdges.Length; i += 4)
                        Line(V(ox + s.RoofEdges[i], oy + s.RoofEdges[i + 1]), V(ox + s.RoofEdges[i + 2], oy + s.RoofEdges[i + 3]), _pal.RoofEdge, rim);
                }
                if (_s >= 1.0f)
                    foreach (var (ox, oy, s) in near)
                        for (int i = 0; i + 3 < s.Trees.Length; i += 4)
                        {
                            Vector2 p = V(ox + s.Trees[i], oy + s.Trees[i + 1]);
                            float tr = Math.Max(1.5f, s.Trees[i + 2] * _s);
                            if (!Inside(p, tr)) continue;
                            if (s.Trees[i + 3] > 0)
                            {
                                _dl.AddCircleFilled(p + sh, tr, _pal.Shadow, 12);
                                _dl.AddCircleFilled(p, tr, _pal.Tree, 12);
                                _dl.AddCircleFilled(p - new Vector2(tr * 0.25f), tr * 0.5f, _pal.TreeLit, 10);
                            }
                            else _dl.AddCircleFilled(p, tr, _pal.Rock, 8);
                        }
            }

            // the places catalog: towns, lifestones, outdoor portals (a live portal within 8 m stands for its row)
            bool acx = _h.TryGetWorldName(out string wn) && wn != null && wn.IndexOf("ACX", StringComparison.OrdinalIgnoreCase) >= 0;
            float far = _r / _s + 40;
            var livePortals = new List<Vector2>();
            foreach (Thing t in _things.Shown)
                if (t.Kind == Kind.Portal) livePortals.Add(new Vector2(((t.Lb >> 8) & 0xFF) * 192f + t.X, (t.Lb & 0xFF) * 192f + t.Y));
            var portalLabels = new List<(float D, string Name, Vector2 At, float R)>();
            foreach (Catalog.Place p in Catalog.Places)
            {
                if (p.Acx && !acx) continue;
                if (Math.Abs(p.X - _meX) > far || Math.Abs(p.Y - _meY) > far) continue;
                Vector2 at = V(p.X, p.Y);
                if (p.Kind == Kind.Town)
                {
                    if (p.Name == null || p.Name == _plateTown || !_labelled.Add("town:" + p.Name)) continue;   // the plate has that one
                    Vector2 sz = ImGui.CalcTextSize(p.Name);
                    Vector2 tl = at - sz / 2;
                    if (!Inside(at, sz.X / 2) || Taken(tl, tl + sz)) continue;
                    _labels.Add((tl, tl + sz));
                    _dl.AddText(tl + new Vector2(1, 1), Palette.A(Palette.Rgb(0, 0, 0), 200), p.Name);
                    _dl.AddText(tl, _pal.Town, p.Name);
                }
                else if (p.Kind == Kind.Lifestone)
                {
                    if (Inside(at, 3)) Dot(at, Math.Max(2.5f, Rad() * 0.7f), _pal.Life);
                }
                else if (p.Kind == Kind.Place)
                {
                    bool covered = false;
                    foreach (Vector2 lp in livePortals) if (Math.Abs(lp.X - p.X) < 8 && Math.Abs(lp.Y - p.Y) < 8) { covered = true; break; }
                    if (covered || !Inside(at, 4)) continue;
                    float qr = Math.Max(2.8f, Rad() * 0.9f);
                    _dl.AddCircle(at, qr, _pal.Place, 14, 1.8f);
                    _dl.AddCircleFilled(at, 1.2f, Palette.A(_pal.PortalCore, 200), 6);
                    if (_s >= 0.7f && p.Name != null) portalLabels.Add(((p.X - _meX) * (p.X - _meX) + (p.Y - _meY) * (p.Y - _meY), p.Name, at, qr * 0.8f));
                }
            }
            // live portals' names first (DrawThings), then the catalog's, nearest first, each name once
            _pendingPlaceLabels = portalLabels;
        }

        private List<(float D, string Name, Vector2 At, float R)> _pendingPlaceLabels;

        private void Fill(float[] t, float ox, float oy, uint col, Vector2 off)
        {
            for (int i = 0; i + 5 < t.Length; i += 6)
            {
                Vector2 a = V(ox + t[i], oy + t[i + 1]) + off, b = V(ox + t[i + 2], oy + t[i + 3]) + off, c = V(ox + t[i + 4], oy + t[i + 5]) + off;
                Tri(a, col, b, col, c, col);
            }
        }

        private void DrawDungeon(MapWorld world)
        {
            _pendingPlaceLabels = null;
            DungeonMesh m = world.Dungeon(_lb);
            if (m == null) { Note("reading the map..."); return; }
            if (m.Count == 0) { Note("no floors here"); return; }
            const float Below = 3.5f, Above = 2.5f, Deep = 24f;
            float blo = (float)Math.Floor(_meZ - Below), bhi = (float)Math.Ceiling(_meZ + Above);
            MapWorld.Walls(m, blo, bhi);
            float reach = _r / _s + 12;
            float[] T = m.T;
            Palette P = _pal;

            // the levels below: dark, fading with depth, their outlines a shade lighter
            for (int i = 0; i < m.Count; i++)
            {
                float z = m.Z[i];
                if (z >= blo || z < blo - Deep) continue;
                int o = i * 9;
                if (Math.Abs(T[o] - _meX) > reach || Math.Abs(T[o + 1] - _meY) > reach) continue;
                uint col = Palette.Mix(P.Lower, P.Bg, Math.Min(1, (_meZ - z - Below) / Deep) * 0.8f);
                Tri(V(T[o], T[o + 1]), col, V(T[o + 3], T[o + 4]), col, V(T[o + 6], T[o + 7]), col);
            }
            float[] L = m.LowerWalls;
            for (int i = 0; i + 4 < L.Length; i += 5)
            {
                if (Math.Abs(L[i] - _meX) > reach || Math.Abs(L[i + 1] - _meY) > reach) continue;
                uint col = Palette.Mix(P.LowerEdge, P.Bg, Math.Min(1, (_meZ - L[i + 4] - Below) / Deep) * 0.8f);
                Line(V(L[i], L[i + 1]), V(L[i + 2], L[i + 3]), col, 1f);
            }

            // the glow outside my level's walls (the floors cover its inner half)
            float[] W = m.Walls;
            float glow = Math.Max(2f, _s * 1.2f);
            for (int i = 0; i + 6 < W.Length; i += 7)
            {
                if (Math.Abs(W[i] - _meX) > reach || Math.Abs(W[i + 1] - _meY) > reach) continue;
                foreach (var (t0, t1, seen) in Runs(m, W, i))
                {
                    if (!seen) continue;
                    Vector2 a = V(W[i] + (W[i + 2] - W[i]) * t0, W[i + 1] + (W[i + 3] - W[i + 1]) * t0), b = V(W[i] + (W[i + 2] - W[i]) * t1, W[i + 1] + (W[i + 3] - W[i + 1]) * t1);
                    Line(a, b, Palette.A(P.Glow, 70), glow * 2.4f);
                    Line(a, b, Palette.A(P.Glow, 140), glow * 1.4f);
                }
            }

            // my level's floors, ramps warm; dimmed where I haven't been this visit (12-16), lit where I have
            MapWorld.Explore(m, _pX, _pY, _meZ, blo, bhi);
            for (int i = 0; i < m.Count; i++)
            {
                float z = m.Z[i];
                if (z < blo || z > bhi) continue;
                int o = i * 9;
                if (Math.Abs(T[o] - _meX) > reach || Math.Abs(T[o + 1] - _meY) > reach) continue;
                uint col = Palette.Mix(m.Ramp[i] ? P.Ramp : P.Floor, P.Bg, Unseen);
                Tri(V(T[o], T[o + 1]), col, V(T[o + 3], T[o + 4]), col, V(T[o + 6], T[o + 7]), col);
            }
            foreach (var (tri, p) in m.Seen)
            {
                float z = m.Z[tri];
                if (z < blo || z > bhi) continue;
                if (Math.Abs(p[0] - _meX) > reach || Math.Abs(p[1] - _meY) > reach) continue;
                uint col = m.Ramp[tri] ? P.Ramp : P.Floor;
                Vector2 a = V(p[0], p[1]);
                for (int k = 2; k + 3 < p.Length; k += 2) Tri(a, col, V(p[k], p[k + 1]), col, V(p[k + 2], p[k + 3]), col);
            }

            // lit along the walls, fading over 2.2 m inward (lit squared)
            const float LitM = 2.2f;
            for (int i = 0; i + 6 < W.Length; i += 7)
            {
                if (Math.Abs(W[i] - _meX) > reach || Math.Abs(W[i + 1] - _meY) > reach) continue;
                uint lit = W[i + 6] > 0 ? P.RampLit : P.FloorLit;
                float nx = W[i + 4], ny = W[i + 5];
                foreach (var (t0, t1, seen) in Runs(m, W, i))
                {
                    float ax = W[i] + (W[i + 2] - W[i]) * t0, ay = W[i + 1] + (W[i + 3] - W[i + 1]) * t0;
                    float bx = W[i] + (W[i + 2] - W[i]) * t1, by = W[i + 1] + (W[i + 3] - W[i + 1]) * t1;
                    Vector2 p0 = V(ax, ay), p1 = V(bx, by);
                    Vector2 q0 = V(ax + nx * LitM * 0.4f, ay + ny * LitM * 0.4f), q1 = V(bx + nx * LitM * 0.4f, by + ny * LitM * 0.4f);
                    Vector2 r0 = V(ax + nx * LitM, ay + ny * LitM), r1 = V(bx + nx * LitM, by + ny * LitM);
                    float k = seen ? 1f : 0.3f;
                    uint full = Palette.A(lit, (int)(230 * k)), mid = Palette.A(lit, (int)(95 * k)), none = Palette.A(lit, 0);
                    Quad(p0, full, p1, full, q1, mid, q0, mid);
                    Quad(q0, mid, q1, mid, r1, none, r0, none);
                }
            }

            // 12-15 ("levels all", and up must read different from down): the levels above as a pale see-through
            // veil over mine, fainter the higher they are; the levels below stay dark
            if (AllLevels)
                for (int i = 0; i < m.Count; i++)
                {
                    float z = m.Z[i];
                    if (z <= bhi || z > bhi + Deep) continue;
                    int o = i * 9;
                    if (Math.Abs(T[o] - _meX) > reach || Math.Abs(T[o + 1] - _meY) > reach) continue;
                    uint col = Palette.A(Palette.Rgb(235, 225, 190), (int)(70 - 45 * Math.Min(1, (z - bhi) / Deep)));
                    Tri(V(T[o], T[o + 1]), col, V(T[o + 3], T[o + 4]), col, V(T[o + 6], T[o + 7]), col);
                }

            // the faint 10 m grid on the floors
            if (_s >= 0.8f)
                for (int i = 0; i < m.Count; i++)
                {
                    float z = m.Z[i];
                    if (z < blo || z > bhi) continue;
                    int o = i * 9;
                    if (Math.Abs(T[o] - _meX) > reach || Math.Abs(T[o + 1] - _meY) > reach) continue;
                    GridOn(T, o, true); GridOn(T, o, false);
                }

            // the walls
            float wallPx = Math.Max(1.5f, _s * 0.45f);
            for (int i = 0; i + 6 < W.Length; i += 7)
            {
                if (Math.Abs(W[i] - _meX) > reach || Math.Abs(W[i + 1] - _meY) > reach) continue;
                foreach (var (t0, t1, seen) in Runs(m, W, i))
                {
                    Vector2 a = V(W[i] + (W[i + 2] - W[i]) * t0, W[i + 1] + (W[i + 3] - W[i + 1]) * t0), b = V(W[i] + (W[i + 2] - W[i]) * t1, W[i + 1] + (W[i + 3] - W[i + 1]) * t1);
                    if (!seen) { Line(a, b, Palette.Mix(P.Wall, P.Bg, Unseen), wallPx); continue; }
                    Line(a, b, Palette.A(P.Wall, 115), wallPx + 2f);
                    Line(a, b, P.Wall, wallPx);
                }
            }

            // door spans are worked out against these walls
            if (_spansLb != _lb || _spansBand != blo) { _doorSpans.Clear(); _spansLb = _lb; _spansBand = blo; }
            _walls = W;
        }

        private float[] _walls;

        // ----- where the window sits (12-16) -----
        // The host keeps a window's place only while the game's screen keeps its size. Mattekar's Status Only shrinks it
        // to a small window, the window gets pushed inside, and nothing moves it back when the 3D world returns. So the
        // radar keeps its own place: the nearest screen corner and the gap to it, saved in its settings; put back when the
        // screen changes size (if it fits there) and on the first frame (the host doesn't save places between starts).
        private Vector2 _placeScreen; private bool _placeDone, _squeezed;

        /// <summary>True when it moved the window this frame.</summary>
        private bool KeepPlace(Settings set)
        {
            Vector2 screen = ImGui.GetIO().DisplaySize, pos = ImGui.GetWindowPos(), size = ImGui.GetWindowSize();
            if (screen.X < 50 || screen.Y < 50 || size.X < 20) return false;
            bool same = Math.Abs(screen.X - _placeScreen.X) < 1 && Math.Abs(screen.Y - _placeScreen.Y) < 1;
            if (!_placeDone || !same)
            {
                _placeDone = true; _placeScreen = screen;
                if (PlaceAt(set.Place, size, screen, out Vector2 at))
                {
                    _squeezed = false;
                    if (Vector2.DistanceSquared(at, pos) > 1) { ImGui.SetWindowPos(at); return true; }
                }
                else if (set.Place.Length > 0) _squeezed = true;   // too small a screen for its spot: back when it grows
                return false;
            }
            if (_squeezed) return false;
            string now = PlaceOf(pos, size, screen);
            if (now != set.Place) { set.Place = now; set.Changed(); }
            return false;
        }

        private static string PlaceOf(Vector2 pos, Vector2 size, Vector2 screen)
        {
            bool right = pos.X + size.X / 2 > screen.X / 2, bottom = pos.Y + size.Y / 2 > screen.Y / 2;
            float dx = right ? screen.X - (pos.X + size.X) : pos.X, dy = bottom ? screen.Y - (pos.Y + size.Y) : pos.Y;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}{1},{2:0},{3:0}", bottom ? "b" : "t", right ? "r" : "l", dx, dy);
        }

        private static bool PlaceAt(string place, Vector2 size, Vector2 screen, out Vector2 at)
        {
            at = default;
            string[] p = (place ?? "").Split(',');
            if (p.Length != 3 || p[0].Length != 2) return false;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (!float.TryParse(p[1], System.Globalization.NumberStyles.Float, inv, out float dx)
                || !float.TryParse(p[2], System.Globalization.NumberStyles.Float, inv, out float dy)) return false;
            at = new Vector2(p[0][1] == 'r' ? screen.X - size.X - dx : dx, p[0][0] == 'b' ? screen.Y - size.Y - dy : dy);
            return at.X >= -2 && at.Y >= -2 && at.X + size.X <= screen.X + 2 && at.Y + size.Y <= screen.Y + 2;
        }

        /// <summary>How far toward the background floors and walls I haven't been to this visit are drawn (0 = as lit).</summary>
        private const float Unseen = 0.55f;

        private readonly List<(float, float, bool)> _runs = new List<(float, float, bool)>();

        /// <summary>A wall edge (at <paramref name="i"/> in <paramref name="W"/>) in runs (0..1 along it) where I have or
        /// haven't been this visit, judged a metre at a time.</summary>
        private List<(float, float, bool)> Runs(DungeonMesh m, float[] W, int i)
        {
            _runs.Clear();
            float dx = W[i + 2] - W[i], dy = W[i + 3] - W[i + 1];
            int n = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(dx * dx + dy * dy)));
            float start = 0; bool cur = false;
            for (int k = 0; k < n; k++)
            {
                float t = (k + 0.5f) / n;
                bool s = MapWorld.WasSeen(m, W[i] + dx * t, W[i + 1] + dy * t, _meZ);
                if (k == 0) cur = s;
                else if (s != cur) { _runs.Add((start, (float)k / n, cur)); start = (float)k / n; cur = s; }
            }
            _runs.Add((start, 1, cur));
            return _runs;
        }

        /// <summary>The 10 m lines (x = 10k or y = 10k) across one floor triangle.</summary>
        private void GridOn(float[] T, int o, bool alongX)
        {
            int ax = alongX ? 0 : 1;   // the coordinate that is constant on the line
            float lo = Math.Min(T[o + ax], Math.Min(T[o + 3 + ax], T[o + 6 + ax])), hi = Math.Max(T[o + ax], Math.Max(T[o + 3 + ax], T[o + 6 + ax]));
            for (float g = (float)Math.Ceiling(lo / 10) * 10; g <= hi; g += 10)
            {
                Vector2 got0 = default; int n = 0;
                for (int e = 0; e < 3 && n < 2; e++)
                {
                    int a = o + e * 3, b = o + ((e + 1) % 3) * 3;
                    float va = T[a + ax], vb = T[b + ax];
                    if ((va - g) * (vb - g) > 0 || va == vb) continue;
                    float f = (g - va) / (vb - va);
                    var pt = new Vector2(T[a] + (T[b] - T[a]) * f, T[a + 1] + (T[b + 1] - T[a + 1]) * f);
                    if (n == 0) { got0 = pt; n = 1; }
                    else if (Vector2.DistanceSquared(pt, got0) > 1e-4f) { Line(V(got0.X, got0.Y), V(pt.X, pt.Y), _pal.Grid, 1f); n = 2; }
                }
            }
        }

        /// <summary>A door's doorway: the shortest wall-to-wall line through it (tried every 15 degrees), once a door and level.</summary>
        private float[] DoorSpan(uint id, float x, float y)
        {
            if (_walls == null) return null;
            if (_doorSpans.TryGetValue(id, out float[] got)) return got;
            float[] W = _walls, best = null; float bestLen = 6f;
            for (int k = 0; k < 12; k++)
            {
                double a = k * Math.PI / 12; float dx = (float)Math.Cos(a), dy = (float)Math.Sin(a);
                float tp = Ray(W, x, y, dx, dy), tm = Ray(W, x, y, -dx, -dy);
                if (tp > 3.5f || tm > 3.5f) continue;
                if (tp + tm < bestLen) { bestLen = tp + tm; best = new[] { x + dx * tp, y + dy * tp, x - dx * tm, y - dy * tm }; }
            }
            _doorSpans[id] = best;
            return best;
        }

        private static float Ray(float[] W, float x, float y, float dx, float dy)
        {
            float best = float.MaxValue;
            for (int i = 0; i + 6 < W.Length; i += 7)
            {
                float ax = W[i], ay = W[i + 1], bx = W[i + 2], by = W[i + 3];
                if (Math.Abs(ax - x) > 6 && Math.Abs(bx - x) > 6) continue;
                if (Math.Abs(ay - y) > 6 && Math.Abs(by - y) > 6) continue;
                float ex = bx - ax, ey = by - ay, den = dx * ey - dy * ex;
                if (Math.Abs(den) < 1e-6f) continue;
                float t = ((ax - x) * ey - (ay - y) * ex) / den, u = ((ax - x) * dy - (ay - y) * dx) / den;
                if (t > 0.05f && u >= 0 && u <= 1 && t < best) best = t;
            }
            return best;
        }

        // ------------------------------------------------------------------ rings, marks, me

        private float Rad() => Math.Max(2.6f, Math.Min(5.5f, _s * 0.75f)) * (_set?.DotSize ?? 1f);

        /// <summary>The rings: round steps inside the bow shot (up to three, 16 px apart at least), the thrown ring
        /// (40 m) and the bow ring (78 m), 100 m steps past it; labels north-east of me where they fit.</summary>
        private void Rings()
        {
            const float Bow = 85f / 1.094f, Thrown = 20f * 20f * 0.10204f;
            float metres = _r / _s;
            var rings = new List<float>();
            float[] steps = { 5, 10, 20, 25, 50 };
            float inside = Math.Min(metres, Bow);
            foreach (float st in steps)
                if (inside / st <= 3 && st * _s >= 16)
                {
                    for (float d = st; d < Bow - st * 0.4f && d < metres; d += st)
                        if (Math.Abs(d - Thrown) > st * 0.4f) rings.Add(d);
                    break;
                }
            float far = 100;
            while (far * _s < 22 && far < 100000) far = far switch { 100 => 200, 200 => 500, 500 => 1000, 1000 => 2000, 2000 => 5000, 5000 => 10000, _ => far * 2 };
            for (float d = far; d < metres; d += far) if (d > Bow + 10) rings.Add(d);
            var taken = new List<(Vector2, Vector2)>();
            bool Spot(string t, float rr, uint ink)
            {
                Vector2 sz = ImGui.CalcTextSize(t);
                Vector2 at = _c + new Vector2(rr * 0.7071f + 1, -rr * 0.7071f - sz.Y + 2);
                foreach (var q in taken) if (at.X < q.Item2.X && at.X + sz.X > q.Item1.X && at.Y < q.Item2.Y && at.Y + sz.Y > q.Item1.Y) return false;
                if (!Inside(at + new Vector2(sz.X, 0), 2)) return false;
                taken.Add((at, at + sz));
                _dl.AddText(at, ink, t);
                return true;
            }
            if (Thrown < metres * 1.05f && Thrown * _s >= 14)
            {
                float rr = Thrown * _s;
                if (rr < _r) _dl.AddCircle(_c, rr, _pal.Thrown, 72, 1.3f);
                Spot(Dist(Thrown), rr, _pal.ThrownInk);
            }
            if (Bow < metres * 1.05f && Bow * _s < _r)
            {
                float rr = Bow * _s;
                _dl.AddCircle(_c, rr, _pal.Bow, 72, 1.3f);
                Spot(Dist(Bow), rr, _pal.BowInk);
            }
            foreach (float d in rings)
            {
                float rr = d * _s;
                if (rr > _r - 2) continue;
                _dl.AddCircle(_c, rr, _pal.Ring, 72, 1f);
                Spot(Dist(d, false), rr, _pal.RingInk);
            }
        }

        private void DrawThings(Things things, MapWorld world)
        {
            uint sel = _h.GetSelectedItemId();
            float r = Rad();
            Kind[] order = { Kind.Lifestone, Kind.Door, Kind.Corpse, Kind.Npc, Kind.Vendor, Kind.Player, Kind.Portal, Kind.Monster };
            Vector2 selAt = new Vector2(-999);
            var portalNames = new List<(float D, string Name, Vector2 At, float R)>();
            var playerNames = new List<(Vector2 At, string Name)>();
            foreach (Kind pass in order)
                foreach (Thing t in things.Shown)
                {
                    if (t.Kind != pass || !_set.Shows(t.Kind)) continue;
                    float x, y;
                    if (_out) { x = ((t.Lb >> 8) & 0xFF) * 192f + t.X; y = (t.Lb & 0xFF) * 192f + t.Y; }
                    else
                    {
                        if (t.Lb != _lb || t.Z < _meZ - 4f || t.Z > _meZ + 4f) continue;
                        x = t.X; y = t.Y;
                    }
                    Vector2 p = V(x, y);
                    _hits.Add((p, t.Id, t.Name, t.Kind, t.Kind == Kind.Player ? PlayerColor(t) : 0));   // the rim marks come from these too
                    if (!Inside(p, 2)) continue;
                    Mark(t, p, r, x, y);
                    if (t.Id == sel) selAt = p;
                    if (t.Kind == Kind.Player && _set.PlayerNames && !string.IsNullOrEmpty(t.Name)) playerNames.Add((p, t.Name));
                    if (_set.PortalLabels && t.Kind == Kind.Portal && Things.PortalName(t.Name) is string pn)
                        portalNames.Add(((x - _meX) * (x - _meX) + (y - _meY) * (y - _meY), pn, p, r * 1.3f));
                }
            if (selAt.X > -999 && _set.SelectionRing) _dl.AddCircle(selAt, r + 4, _pal.Gold, 24, 2f);
            foreach (var n in playerNames) Label(n.Name, n.At, r);   // players first: theirs matter most
            // names: live portals, then the catalog's (outdoors); nearest first, each name once
            portalNames.Sort((a, b) => a.D.CompareTo(b.D));
            foreach (var n in portalNames) if (_labelled.Add(n.Name)) Label(n.Name, n.At, n.R);
            if (_pendingPlaceLabels != null && _set.PlaceLabels)
            {
                _pendingPlaceLabels.Sort((a, b) => a.D.CompareTo(b.D));
                foreach (var n in _pendingPlaceLabels) if (_labelled.Add(n.Name)) Label(n.Name, n.At, n.R);
            }
        }

        /// <summary>A player's colour: a player killer red, or green when of my allegiance; anyone else white.</summary>
        private uint PlayerColor(Thing t) => !t.Pk ? _pal.Player : t.Ally ? _pal.PkAlly : _pal.PkEnemy;

        private void Mark(Thing t, Vector2 p, float r, float x, float y)
        {
            Palette P = _pal;
            switch (t.Kind)
            {
                case Kind.Monster: Dot(p, r, P.Monster); break;
                case Kind.Player: Dot(p, r, PlayerColor(t)); break;
                case Kind.Npc: Dot(p, r * 0.9f, P.Npc); break;
                case Kind.Vendor: Dot(p, r * 0.9f, P.Vendor); break;
                case Kind.Lifestone: Dot(p, Math.Max(2.5f, r * 0.7f), P.Life); break;
                case Kind.Corpse:
                    float q = r * 0.7f;
                    _dl.AddLine(p - new Vector2(q, q), p + new Vector2(q, q), P.Corpse, 1.6f);
                    _dl.AddLine(p + new Vector2(-q, q), p + new Vector2(q, -q), P.Corpse, 1.6f);
                    break;
                case Kind.Door:
                    bool open = _h.HasGetObjectState && _h.TryGetObjectState(t.Id, out uint st) && (st & 0x4) != 0;
                    float[] span = !_out ? DoorSpan(t.Id, x, y) : null;
                    if (span != null)
                    {
                        Vector2 a = V(span[0], span[1]), b = V(span[2], span[3]);
                        float bw = Math.Max(2.5f, Math.Min(6f, r * 0.9f));
                        if (open) Dashed(a, b, P.DoorOpen, Math.Max(1.5f, bw * 0.5f), 3f);
                        else { Line(a, b, P.DoorDark, bw + 2); Line(a, b, P.Door, bw); }
                        break;
                    }
                    _dl.AddRectFilled(p - new Vector2(r * 0.8f), p + new Vector2(r * 0.8f), open ? P.DoorOpen : P.Door);
                    _dl.AddRect(p - new Vector2(r * 0.8f), p + new Vector2(r * 0.8f), P.Edge);
                    break;
                case Kind.Portal:
                    float pr = r * 1.3f;
                    _dl.AddCircleFilled(p, pr * 1.7f, P.PortalGlow, 20);
                    _dl.AddCircle(p, pr, P.Portal, 20, 2f);
                    _dl.AddCircleFilled(p, 1.5f, P.PortalCore, 8);
                    break;
            }
        }

        private void Dot(Vector2 p, float r, uint c)
        {
            _dl.AddCircleFilled(p, r, c, 14);
            _dl.AddCircle(p, r, _pal.Edge, 14, 1.2f);
        }

        private bool Panned => _panX * _panX + _panY * _panY > 1;

        private void DrawMe()
        {
            float s = Math.Max(6f, Math.Min(10f, _s * 1.6f));
            Vector2 me = V(_pX, _pY);
            if (!Inside(me, s * 1.5f)) return;   // panned away from me
            double a = (_rot ? 0 : _hd) * Math.PI / 180;
            float sin = (float)Math.Sin(a), cos = (float)Math.Cos(a);
            Vector2 At(float fx, float fy) => new Vector2(me.X + fx * cos - fy * sin, me.Y + fx * sin + fy * cos);
            Vector2 tip = At(0, -s * 1.25f), right = At(s * 0.8f, s * 0.85f), notch = At(0, s * 0.35f), left = At(-s * 0.8f, s * 0.85f);
            _dl.AddCircleFilled(me, s * 1.5f, _pal.MeHalo, 24);
            _dl.AddTriangleFilled(tip, right, notch, _pal.Me);
            _dl.AddTriangleFilled(tip, notch, left, _pal.Me);
            _dl.AddLine(tip, right, _pal.MeEdge, 1.4f); _dl.AddLine(right, notch, _pal.MeEdge, 1.4f);
            _dl.AddLine(notch, left, _pal.MeEdge, 1.4f); _dl.AddLine(left, tip, _pal.MeEdge, 1.4f);
        }

        /// <summary>The scale bar: a round number of metres at least 40 px long, low on the left inside the ring.</summary>
        private void ScaleBar()
        {
            float[] steps = { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000 };
            float m = steps[steps.Length - 1];
            foreach (float st in steps) if (st * _s >= 40) { m = st; break; }
            float len = m * _s;
            if (len > _r * 0.7f) return;
            Vector2 at = _c + new Vector2(-_r * 0.62f, _r * 0.52f);
            uint col = _pal.RingInk;
            _dl.AddLine(at, at + new Vector2(len, 0), col, 1.5f);
            _dl.AddLine(at - new Vector2(0, 4), at, col, 1.5f);
            _dl.AddLine(at + new Vector2(len, -4), at + new Vector2(len, 0), col, 1.5f);
            string t = Dist(m, false);
            _dl.AddText(at + new Vector2(len + 3, -ImGui.GetTextLineHeight() + 2), col, t);
        }

        private bool Taken(Vector2 min, Vector2 max)
        {
            foreach (var l in _labels)
                if (min.X < l.Max.X && max.X > l.Min.X && min.Y < l.Max.Y && max.Y > l.Min.Y) return true;
            return false;
        }

        /// <summary>A name by a mark: below, above, right or left of it, wherever nothing is drawn yet.</summary>
        private void Label(string text, Vector2 p, float r)
        {
            Vector2 sz = ImGui.CalcTextSize(text);
            Vector2[] tries =
            {
                new Vector2(p.X - sz.X / 2, p.Y + r * 1.6f), new Vector2(p.X - sz.X / 2, p.Y - r * 1.6f - sz.Y),
                new Vector2(p.X + r * 1.8f, p.Y - sz.Y / 2), new Vector2(p.X - r * 1.8f - sz.X, p.Y - sz.Y / 2),
            };
            foreach (Vector2 tl in tries)
            {
                Vector2 br = tl + sz;
                if (!Inside(tl, 2) || !Inside(br, 2) || !Inside(new Vector2(br.X, tl.Y), 2) || !Inside(new Vector2(tl.X, br.Y), 2)) continue;
                if (Taken(tl, br)) continue;
                _labels.Add((tl, br));
                _dl.AddRectFilled(tl - new Vector2(1, 0), br + new Vector2(1, 0), _pal.Plate);
                _dl.AddText(tl, _pal.Label, text);
                return;
            }
        }

        // ------------------------------------------------------------------ the frame round it

        /// <summary>The bezel: a bronze band (light top-left, dark bottom-right), a dark inner line and a highlight,
        /// ticks every 30 degrees, N/E/S/W on discs (they turn in heading-up; N red north-up, accent heading-up).</summary>
        private void Bezel()
        {
            Palette P = _pal;
            float r0 = _r, r1 = _r + _b;
            int n = 72;
            Vector2 lightDir = Vector2.Normalize(new Vector2(-1, -1));
            for (int i = 0; i < n; i++)
            {
                Vector2 u0 = Unit[i], u1 = Unit[(i + 1) % n];
                uint c0 = Palette.Mix(P.BezelDark, P.BezelLight, (Vector2.Dot(u0, lightDir) + 1) / 2);
                uint c1 = Palette.Mix(P.BezelDark, P.BezelLight, (Vector2.Dot(u1, lightDir) + 1) / 2);
                Vector2 a = _c + u0 * r0, b = _c + u1 * r0, c = _c + u1 * r1, d = _c + u0 * r1;
                _dl.PrimReserve(6, 6);
                _dl.PrimVtx(a, _uv, c0); _dl.PrimVtx(b, _uv, c1); _dl.PrimVtx(c, _uv, c1);
                _dl.PrimVtx(a, _uv, c0); _dl.PrimVtx(c, _uv, c1); _dl.PrimVtx(d, _uv, c0);
            }
            _dl.AddCircle(_c, r0, P.BezelLine, 96, 1.5f);
            _dl.AddCircle(_c, r0 + 1.5f, P.BezelHi, 96, 1f);
            _dl.AddCircle(_c, r1, P.BezelLine, 96, 1f);
            double turn = _rot ? -_hd : 0;
            for (int i = 0; i < 12; i++)
            {
                if (i % 3 == 0) continue;
                double a = (i * 30 + turn) * Math.PI / 180; float sn = (float)Math.Sin(a), cs = (float)Math.Cos(a);
                _dl.AddLine(_c + new Vector2(sn, -cs) * (r0 + _b * 0.25f), _c + new Vector2(sn, -cs) * (r0 + _b * 0.8f), P.Tick, 1.2f);
            }
            string[] names = { "N", "E", "S", "W" };
            for (int i = 0; i < 4; i++)
            {
                double a = (i * 90 + turn) * Math.PI / 180;
                Vector2 at = _c + new Vector2((float)Math.Sin(a), -(float)Math.Cos(a)) * (r0 + _b / 2);
                if (i == 0) _nAt = at;
                float dr = _b / 2 + 3;
                _dl.AddCircleFilled(at, dr, P.Disc, 20);
                _dl.AddCircle(at, dr, Palette.A(P.BezelLight, 200), 20, 1f);
                // 12-15: bigger letters with a dark outline so they read on any bezel colour
                var font = ImGui.GetFont();
                float fs = Math.Max(ImGui.GetFontSize(), _b * 0.95f);
                Vector2 sz = ImGui.CalcTextSize(names[i]) * (fs / ImGui.GetFontSize());
                Vector2 tp = at - sz / 2 + new Vector2(0.5f, 0.5f);
                uint ink = i == 0 ? (_rot ? P.NorthHead : P.NorthUp) : P.Letter;
                uint outline = Palette.A(Palette.Rgb(8, 6, 4), 230);
                foreach (var o in new[] { new Vector2(-1, 0), new Vector2(1, 0), new Vector2(0, -1), new Vector2(0, 1) })
                    _dl.AddText(font, fs, tp + o, outline, names[i]);
                _dl.AddText(font, fs, tp, ink, names[i]);
                _dl.AddText(font, fs, tp + new Vector2(0.6f, 0), ink, names[i]);   // a touch bolder
            }
        }

        /// <summary>The gold arrow off the ring: a swept gold dart sitting on the bezel and reaching out past it,
        /// pointing at the goal; it slides round the ring as you turn. The distance sits just inside the map under it.
        /// Outdoors only; gone within 5 m (the goal is cleared).</summary>
        private void GoalArrow()
        {
            if (!GoalOn || !_out) return;
            float dx = GoalX - _pX, dy = GoalY - _pY;
            double m = Math.Sqrt(dx * dx + dy * dy);
            if (m < 5) { GoalOn = false; return; }
            double bearing = Math.Atan2(dx, dy) * 180 / Math.PI;
            double a = (_rot ? bearing - _hd : bearing) * Math.PI / 180, half = 32 * Math.PI / 180;   // 12-15: long wings wrapped round the ring, rising in a curve to a sharp point
            float r0 = _r + 1.5f, r1 = _r + _b + 13f;   // a longer reach for a sharper point
            Vector2 At(double an, float rad) => _c + new Vector2((float)Math.Sin(an), -(float)Math.Cos(an)) * rad;
            var pts = new List<Vector2>();
            const int N = 24;
            for (int i = 0; i <= N; i++) pts.Add(At(a - half + half * 2 * i / N, r0));
            for (int i = 1; i < N; i++) { double f = (double)i / N; pts.Add(At(a + half * (1 - f), r0 + (r1 - r0) * (float)Math.Pow(f, 3.2))); }
            pts.Add(At(a, r1));
            for (int i = N - 1; i >= 1; i--) { double f = (double)i / N; pts.Add(At(a - half * (1 - f), r0 + (r1 - r0) * (float)Math.Pow(f, 3.2))); }
            // fill as a fan from the base's middle (the shape is star-shaped from there)
            Vector2 hub = At(a, r0 + 1);
            uint gold = Palette.Rgb(240, 176, 30), light = Palette.Rgb(255, 214, 96), edge = Palette.Rgb(60, 38, 8);
            for (int i = 0; i < pts.Count; i++) _dl.AddTriangleFilled(hub, pts[i], pts[(i + 1) % pts.Count], gold);
            var hi = new List<Vector2>();
            for (int i = 0; i <= N / 2; i++) hi.Add(At(a - half * 0.7 + half * 0.7 * i / (N / 2), r0 + 2));
            hi.Add(At(a, r1 - 6));
            Vector2 hh = At(a - half * 0.4, r0 + 3);
            for (int i = 0; i < hi.Count - 1; i++) _dl.AddTriangleFilled(hh, hi[i], hi[i + 1], light);
            for (int i = 0; i < pts.Count; i++) _dl.AddLine(pts[i], pts[(i + 1) % pts.Count], edge, 1.2f);
            // 12-15 ("really hard to read"): bigger, outlined, on a solid plate, in the radar's units
            string txt = Dist(m);
            var font = ImGui.GetFont();
            float fs = ImGui.GetFontSize() * 1.2f;
            Vector2 sz = ImGui.CalcTextSize(txt) * 1.2f, at = At(a, _r - 13) - sz / 2;
            _dl.AddRectFilled(at - new Vector2(4, 2), at + sz + new Vector2(4, 2), Palette.A(Palette.Rgb(12, 9, 4), 225), 4f);
            _dl.AddRect(at - new Vector2(4, 2), at + sz + new Vector2(4, 2), Palette.A(gold, 200), 4f, ImDrawFlags.None, 1f);
            foreach (var o in new[] { new Vector2(-1, 0), new Vector2(1, 0), new Vector2(0, -1), new Vector2(0, 1) })
                _dl.AddText(font, fs, at + o, Palette.Rgb(8, 6, 2), txt);
            _dl.AddText(font, fs, at, Palette.Rgb(255, 228, 150), txt);
        }

        /// <summary>Day or night (2026-12-15): a medallion in the top-right corner off the ring, a gold
        /// sun by day, a pale moon by night, and the real minutes until it turns (orange at 5, red at 1). The server's game
        /// clock (host time sync) is the clock the retail client keeps: 476.25 s an hour, 16 hours a day, day from hour 4
        /// (Dawnsong) to 11; 0 on the clock is hour 8 plus 210 s (UtilityBelt's DerethTime, RynthSuite's DerethClock).</summary>
        private void DayNight()
        {
            if (!(_srvTime > 0)) return;
            const double Hour = 476.25, Day = Hour * 16;
            double t = _srvTime - 210 + Hour * 8, inDay = ((t % Day) + Day) % Day, hr = inDay / Hour;
            bool day = hr >= 4 && hr < 12;
            double until = day ? 12 * Hour - inDay : (hr >= 12 ? 20 * Hour - inDay : 4 * Hour - inDay);
            int left = (int)Math.Ceiling(until / 60);
            // 12-15: top right, touching the compass rim from outside, the minutes to its right. Tilted toward north
            // just enough that the minutes still fit inside the window.
            // 12-15 ("a little larger and the text more readable", "we all gen x players now"): the medallion 1.6x, the minutes 1.45x,
            // outlined on a solid plate as the gold arrow's distance is. A small window gets as big a medallion as still fits.
            string txt = left + "m";
            var font = ImGui.GetFont();
            float fs = ImGui.GetFontSize() * 1.45f;
            Vector2 sz = ImGui.CalcTextSize(txt) * 1.45f;
            float small = _b / 2 + 5, mr = small, d = 0;
            double sinA = 0;
            for (float k = 1.6f; k >= 1f; k -= 0.05f)
            {
                mr = small * k; d = _r + _b + mr - 2;   // -2: overlaps the rim's dark edge a touch, so it reads as touching
                sinA = Math.Clamp((_half - 3 - mr - 6 - sz.X) / d, Math.Sin(Math.PI / 9), Math.Sin(Math.PI / 4));
                if (d * Math.Sqrt(1 - sinA * sinA) + mr <= _half - 2) break;   // its top inside the window
            }
            Vector2 m = _c + new Vector2((float)(d * sinA), -(float)(d * Math.Sqrt(1 - sinA * sinA)));
            if (day)
            {
                _dl.AddCircleFilled(m, mr, Palette.A(Palette.Rgb(70, 120, 190), 250), 32);
                float sr = mr * 0.48f;
                uint ray = Palette.Rgb(255, 214, 90);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4; var u = new Vector2((float)Math.Sin(a), -(float)Math.Cos(a));
                    _dl.AddLine(m + u * (sr + 1.5f), m + u * (mr - 2f), ray, Math.Max(1.3f, mr / 10f));
                }
                _dl.AddCircleFilled(m, sr, Palette.Rgb(255, 222, 110), 20);
            }
            else
            {
                uint sky = Palette.A(Palette.Rgb(16, 20, 48), 250);
                _dl.AddCircleFilled(m, mr, sky, 32);
                float lr = mr * 0.62f;
                _dl.AddCircleFilled(m, lr, Palette.Rgb(222, 230, 250), 20);
                _dl.AddCircleFilled(m + new Vector2(lr * 0.6f, -lr * 0.3f), lr, sky, 20);   // the bite that makes the crescent
                _dl.AddCircleFilled(m + new Vector2(mr * 0.35f, mr * 0.25f), 0.9f, Palette.A(Palette.Rgb(255, 255, 255), 230), 6);
            }
            _dl.AddCircle(m, mr, Palette.A(Palette.Rgb(30, 20, 10), 240), 32, 1.6f);
            Vector2 at = new Vector2(m.X + mr + 6, m.Y - sz.Y / 2);
            uint ink = left <= 1 ? Palette.Rgb(255, 90, 80) : left <= 5 ? Palette.Rgb(255, 170, 60)
                     : day ? Palette.Rgb(255, 226, 140) : Palette.Rgb(200, 212, 245);
            _dl.AddRectFilled(at - new Vector2(3, 1), at + sz + new Vector2(3, 1), Palette.A(Palette.Rgb(10, 8, 20), 225), 3f);
            _dl.AddRect(at - new Vector2(3, 1), at + sz + new Vector2(3, 1), Palette.A(ink, 170), 3f, ImDrawFlags.None, 1f);
            foreach (var o in new[] { new Vector2(-1, 0), new Vector2(1, 0), new Vector2(0, -1), new Vector2(0, 1) })
                _dl.AddText(font, fs, at + o, Palette.Rgb(8, 6, 2), txt);
            _dl.AddText(font, fs, at, ink, txt);
        }

        /// <summary>While the map is panned: a head-and-shoulders figure on a plate in the top-left corner (12-16:
        /// in place of the word "Me"), gold outlined in black as the minutes are; a click puts me back in the middle.</summary>
        private void MeButton()
        {
            _meBtn = Panned;
            if (!_meBtn) return;
            float side = Math.Max(26f, ImGui.GetFontSize() * 2.3f);
            Vector2 at = _c + new Vector2(-_half + 6, -_half + 4);
            _meBtnMin = at; _meBtnMax = at + new Vector2(side, side);
            bool over = ImGui.IsMouseHoveringRect(_meBtnMin, _meBtnMax);
            uint ink = Palette.Rgb(255, 226, 140), dark = Palette.Rgb(8, 6, 2);
            _dl.AddRectFilled(_meBtnMin, _meBtnMax, Palette.A(over ? Palette.Rgb(60, 44, 16) : Palette.Rgb(10, 8, 20), 235), 4f);
            _dl.AddRect(_meBtnMin, _meBtnMax, Palette.A(ink, over ? 255 : 190), 4f, ImDrawFlags.None, 1.5f);
            Vector2 head = at + new Vector2(side * 0.5f, side * 0.36f), body = at + new Vector2(side * 0.5f, side * 0.92f);
            float hr = side * 0.17f, br = side * 0.34f;
            foreach (var (grow, col) in new[] { (1.6f, dark), (0f, ink) })
            {
                _dl.AddCircleFilled(head, hr + grow, col, 20);
                _dl.PathArcTo(body, br + grow, (float)Math.PI, (float)(2 * Math.PI), 20);
                _dl.PathFillConvex(col);
            }
        }

        /// <summary>12-29: a gear at the bottom-left corner; a click opens or closes Radar Settings.</summary>
        private void GearButton()
        {
            float side = Math.Max(20f, ImGui.GetFontSize() * 1.6f);
            Vector2 at = _c + new Vector2(-_half + 6, _half - side - 4);
            _gearMin = at; _gearMax = at + new Vector2(side, side);
            bool over = ImGui.IsMouseHoveringRect(_gearMin, _gearMax);
            uint ink = Palette.Rgb(255, 226, 140);
            _dl.AddRectFilled(_gearMin, _gearMax, Palette.A(over ? Palette.Rgb(60, 44, 16) : Palette.Rgb(10, 8, 20), 235), 4f);
            _dl.AddRect(_gearMin, _gearMax, Palette.A(ink, over ? 255 : 190), 4f, ImDrawFlags.None, 1.5f);
            Vector2 m = at + new Vector2(side / 2, side / 2);
            float ro = side * 0.36f, ri = side * 0.24f;
            for (int i = 0; i < 8; i++)   // eight teeth
            {
                double a = i * Math.PI / 4;
                var d = new Vector2((float)Math.Cos(a), (float)Math.Sin(a));
                _dl.AddLine(m + d * ri, m + d * ro, ink, Math.Max(2f, side * 0.14f));
            }
            _dl.AddCircle(m, ri, ink, 20, Math.Max(2f, side * 0.12f));
            if (over) RynthCore.Plugin.Shared.SafeImGui.SetTooltip("Radar settings (or right-click the radar)");
        }

        /// <summary>12-16 (the window's resize grip is hard to see; the corner "up against the radar"): a gold
        /// triangle against the bezel at the bottom-right, its long side along the rim, outlined in black, brighter
        /// under the mouse. Dragging it sizes the radar (the window kept square, at least 150). The window itself has
        /// no grip: the manifest's fitHeight, with the height asked for = the width (RadarPlugin.RenderEmbed).</summary>
        private void ResizeMark()
        {
            float s = Math.Max(18f, ImGui.GetFontSize() * 1.5f);
            var d = new Vector2(0.70710678f, 0.70710678f);
            Vector2 m = _c + d * (_r + _b - 1);   // the middle of its long side, on the bezel's outer edge
            _rmA = m + new Vector2(s / 2, -s / 2); _rmB = m + new Vector2(-s / 2, s / 2); _rmC = m + new Vector2(s / 2, s / 2);
            bool over = _resizing || InTri(ImGui.GetMousePos(), _rmA, _rmB, _rmC);
            uint gold = over ? Palette.Rgb(255, 226, 140) : Palette.Rgb(214, 180, 92), dark = Palette.Rgb(8, 6, 2);
            _dl.AddTriangleFilled(_rmA, _rmC, _rmB, gold);
            _dl.AddTriangle(_rmA, _rmC, _rmB, dark, 1.6f);
            // two grooves across it, as a grip
            for (int k = 1; k <= 2; k++)
            {
                float f = 0.33f * k;
                _dl.AddLine(_rmC + new Vector2(-1, -s * f - 1), _rmC + new Vector2(-s * f - 1, -1), Palette.A(dark, 200), 1.4f);
            }
        }

        private static bool InTri(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = (p.X - b.X) * (a.Y - b.Y) - (a.X - b.X) * (p.Y - b.Y);
            float d2 = (p.X - c.X) * (b.Y - c.Y) - (b.X - c.X) * (p.Y - c.Y);
            float d3 = (p.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (p.Y - a.Y);
            return !((d1 < 0 || d2 < 0 || d3 < 0) && (d1 > 0 || d2 > 0 || d3 > 0));
        }

        /// <summary>Live things past the ring as small triangles on its rim, pointing their way.</summary>
        private void RimMarks()
        {
            float lim = 300 * _s;   // no farther than 300 m
            foreach (Kind kd in new[] { Kind.Portal, Kind.Npc, Kind.Vendor, Kind.Player, Kind.Monster })
            {
                uint col = kd switch { Kind.Monster => _pal.Monster, Kind.Player => _pal.Player, Kind.Portal => _pal.Portal, Kind.Vendor => _pal.Vendor, _ => _pal.Npc };
                foreach (var h in _hits)
                {
                    if (h.Kind != kd) continue;
                    float dx = h.At.X - _c.X, dy = h.At.Y - _c.Y, d2 = dx * dx + dy * dy;
                    if (d2 <= _r * _r || d2 > lim * lim) continue;
                    double ang = Math.Atan2(dx, -dy), w2 = 6.5 / (_r + 2);
                    Vector2 On(double an, float rad) => _c + new Vector2((float)Math.Sin(an), -(float)Math.Cos(an)) * rad;
                    Vector2 a = On(ang - w2, _r + _b + 1.5f), tip = On(ang, _r + _b + 9.5f), b = On(ang + w2, _r + _b + 1.5f);
                    _dl.AddTriangleFilled(a, tip, b, kd == Kind.Player ? h.Color : col);
                    _dl.AddTriangle(a, tip, b, _pal.BezelLine, 1f);
                }
            }
        }

        /// <summary>Room under the ring for the plate's two lines: RadarPlugin.RenderEmbed asks for a window this much
        /// taller than wide.</summary>
        public static float PlateRoom => (float)Math.Ceiling(ImGui.GetFontSize() * PlateText * 2 + 12);
        private const float PlateText = 1.5f;   // the plate's letters, times the panel's font

        /// <summary>The plate under the ring (12-19: the small lines inside the map were hard to read): outdoors the town
        /// I'm in or near and my coordinates, in a dungeon its name. Bold, gold on black, rounded as the minutes' plate by
        /// the sun, edged as the bezel is. A click on it outdoors copies the coordinates.</summary>
        private void Captions()
        {
            string[] lines;
            if (_out)
            {
                double ew = (_pX / 24.0 - 1019.5) / 10, ns = (_pY / 24.0 - 1019.5) / 10;
                _coordsCopy = Math.Abs(ns).ToString("0.0") + (ns >= 0 ? "N" : "S") + ", " + Math.Abs(ew).ToString("0.0") + (ew >= 0 ? "E" : "W");
                lines = _plateTown == null ? new[] { _coordsCopy } : new[] { _plateTown, _coordsCopy };
            }
            else lines = new[] { Catalog.DungeonName(_lb) ?? "Dungeon" };

            float fs0 = ImGui.GetFontSize(), pad = fs0 * 0.7f, room = 2 * _half - 2 * pad - 4, wide = 0, k = PlateText;
            for (int i = 0; i < lines.Length; i++)   // a long name: smaller letters first, then cut
            {
                string t = lines[i];
                float tw = ImGui.CalcTextSize(t).X;
                k = Math.Min(k, Math.Max(1f, room / Math.Max(1f, tw)));
                while (tw * k > room && t.Length > 4) { t = t.Substring(0, t.Length - 1); tw = ImGui.CalcTextSize(t + "...").X; }
                if (t != lines[i]) lines[i] = t + "...";
                wide = Math.Max(wide, tw);
            }
            wide *= k;

            float line = fs0 * k, h = line * lines.Length + 8;
            Vector2 m = new Vector2(_c.X, _c.Y + _half + 1 + h / 2);
            float x = wide / 2 + pad, y = h / 2, round = fs0 * 0.6f;
            _coordsMin = m - new Vector2(x, y); _coordsMax = m + new Vector2(x, y);
            bool over = _coordsCopy != null && ImGui.IsMouseHoveringRect(_coordsMin, _coordsMax);
            _dl.AddRectFilled(_coordsMin, _coordsMax, Palette.A(over ? Palette.Rgb(44, 32, 12) : Palette.Rgb(10, 8, 20), 235), round);
            _dl.AddRect(_coordsMin, _coordsMax, Palette.Rgb(8, 6, 2), round, ImDrawFlags.None, 4f);
            _dl.AddRect(_coordsMin, _coordsMax, over ? Palette.Rgb(255, 226, 140) : _pal.BezelLight, round, ImDrawFlags.None, 2f);

            var font = ImGui.GetFont();
            uint ink = Palette.Rgb(255, 226, 140), dark = Palette.Rgb(8, 6, 2);
            for (int i = 0; i < lines.Length; i++)
            {
                Vector2 at = new Vector2(m.X - ImGui.CalcTextSize(lines[i]).X * k / 2, m.Y - y + 4 + line * i);
                foreach (var o in new[] { new Vector2(-1, 0), new Vector2(2, 0), new Vector2(0, -1), new Vector2(0, 1) })
                    _dl.AddText(font, line, at + o, dark, lines[i]);
                _dl.AddText(font, line, at, ink, lines[i]);
                _dl.AddText(font, line, at + new Vector2(0.8f, 0), ink, lines[i]);   // drawn twice, a hair apart: bold
            }
        }

        private void Note(string text)
        {
            Vector2 sz = ImGui.CalcTextSize(text);
            Vector2 tl = _c + new Vector2(-sz.X / 2, -_r * 0.35f);
            _dl.AddRectFilled(tl - new Vector2(4, 1), tl + sz + new Vector2(4, 1), _pal.Plate);
            _dl.AddText(tl, _pal.Note, text);
        }
    }

    /// <summary>The Windows clipboard (Wine passes it on to the desktop's).</summary>
    internal static class Clip
    {
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr mem);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr mem);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr mem);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr mem);

        public static bool Copy(string text)
        {
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return false;
                try
                {
                    EmptyClipboard();
                    byte[] b = System.Text.Encoding.Unicode.GetBytes(text + "\0");
                    IntPtr mem = GlobalAlloc(0x0002, (UIntPtr)b.Length);
                    if (mem == IntPtr.Zero) return false;
                    IntPtr p = GlobalLock(mem);
                    Marshal.Copy(b, 0, p, b.Length);
                    GlobalUnlock(mem);
                    if (SetClipboardData(13, mem) == IntPtr.Zero) { GlobalFree(mem); return false; }
                    return true;
                }
                finally { CloseClipboard(); }
            }
            catch { return false; }
        }
    }
}
