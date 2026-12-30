// RynthRadar - Things.cs
// What the radar marks: the objects the client knows (plugin API v69 GetLiveObjectIds), sorted into kinds once per
// object and name (the weenie bitfield and item type, as RynthAi's radar does), with their places refreshed five
// times a second on the plugin thread. And a places catalog when the player supplies one (places.tsv beside the radar's
// settings: towns, lifestones, outdoor portals, and the dungeon each portal leads to, which names the dungeons). None
// ships with the radar: the list it started with came from a server's world database.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using RynthCore.PluginSdk;

namespace RynthRadar
{
    internal enum Kind : byte { None, Monster, Player, Npc, Vendor, Portal, Door, Corpse, Lifestone, Town, Place }

    internal sealed class Thing
    {
        public uint Id;
        public Kind Kind;
        public string Name;
        public int Lb;          // 0xXXYY
        public bool Indoors;    // cell low 16 bits >= 0x100
        public float X, Y, Z;   // landblock metres
        public bool Settled;    // kind known for good
        public bool Pk, Ally;   // a player: a player killer (or PK Lite); of my allegiance. Asked each refresh.
    }

    internal sealed class Things
    {
        // PublicWeenieDesc bitfield (BF_*) and ItemType bits
        private const uint BfPlayer = 0x8, BfAttackable = 0x10, BfVendor = 0x200, BfDoor = 0x1000, BfCorpse = 0x2000,
            BfLifestone = 0x4000, BfPortal = 0x40000;
        private const uint TypeCreature = 0x10, TypePortal = 0x10000, TypeLifeStone = 0x10000000;

        private readonly Dictionary<uint, Thing> _all = new Dictionary<uint, Thing>();
        // Refresh runs on the plugin thread while the radar draws from this list on the render thread, so a list is
        // never changed once it is here: Refresh builds the next one and swaps it in.
        private volatile List<Thing> _shown = new List<Thing>();
        public List<Thing> Shown => _shown;
        private long _next;

        // Logout arrives on the render thread too: _all is Refresh's alone, so it is only asked to empty it.
        private volatile bool _forget;
        public void Clear() { _forget = true; _shown = new List<Thing>(); }

        /// <summary>At most five times a second: the live objects' kinds and places.</summary>
        public void Refresh(RynthCoreHost h)
        {
            long now = Environment.TickCount64;
            if (now < _next) return;
            _next = now + 200;
            if (_forget) { _forget = false; _all.Clear(); }
            uint me = h.GetPlayerId();
            uint myMonarch = 0;
            if (h.HasGetObjectInstanceIdProperty) h.TryGetObjectInstanceIdProperty(me, PropIidMonarch, out myMonarch);
            if (myMonarch == 0) myMonarch = me;   // a monarch has no monarch of their own
            uint[] ids = h.GetLiveObjectIds();
            var live = new HashSet<uint>();
            var shown = new List<Thing>(_shown.Count);
            foreach (uint id in ids)
            {
                if (id == 0 || id == me) continue;
                if (!h.TryGetObjectPosition(id, out uint cell, out float x, out float y, out float z) || cell == 0) continue;
                live.Add(id);
                if (!_all.TryGetValue(id, out Thing t)) { t = new Thing { Id = id }; _all[id] = t; }
                h.TryGetObjectName(id, out string name);
                name ??= "";
                if (!t.Settled || t.Name != name) { t.Name = name; Classify(h, t); }
                if (t.Kind == Kind.None) continue;
                if (t.Kind == Kind.Player)
                {
                    // both change while they stand there (a death, a swear or a break): asked each time
                    t.Pk = IsPk(h, id);
                    uint monarch = 0;
                    if (h.HasGetObjectInstanceIdProperty) h.TryGetObjectInstanceIdProperty(id, PropIidMonarch, out monarch);
                    t.Ally = (monarch != 0 ? monarch : id) == myMonarch;
                }
                t.Lb = (int)(cell >> 16); t.Indoors = (cell & 0xFFFF) >= 0x100; t.X = x; t.Y = y; t.Z = z;
                shown.Add(t);
            }
            _shown = shown;
            if (_all.Count > live.Count + 512)
            {
                var gone = new List<uint>();
                foreach (uint id in _all.Keys) if (!live.Contains(id)) gone.Add(id);
                foreach (uint id in gone) _all.Remove(id);
            }
        }

        private const uint PropIntPkStatus = 134, PropIidMonarch = 26;
        private const int PkStatusPk = 0x4, PkStatusPkLite = 0x40;
        private const uint BfPlayerKiller = 0x20, BfPkLite = 0x2000000;

        /// <summary>A player killer or PK Lite: the PK status the server sends where there is one, the description bitfield otherwise.</summary>
        private static bool IsPk(RynthCoreHost h, uint id)
        {
            if (h.HasGetObjectIntProperty && h.TryGetObjectIntProperty(id, PropIntPkStatus, out int status) && status != 0)
                return (status & (PkStatusPk | PkStatusPkLite)) != 0;
            return h.HasGetObjectBitfield && h.TryGetObjectBitfield(id, out uint bf) && (bf & (BfPlayerKiller | BfPkLite)) != 0;
        }

        private static void Classify(RynthCoreHost h, Thing t)
        {
            uint bf = 0, type = 0;
            bool bfRead = h.HasGetObjectBitfield && h.TryGetObjectBitfield(t.Id, out bf) && bf != 0;
            bool typeRead = h.HasGetItemType && h.TryGetItemType(t.Id, out type) && type != 0;
            t.Settled = bfRead || typeRead;
            string n = t.Name ?? "";
            if ((bf & BfPlayer) != 0) t.Kind = Kind.Player;
            else if ((type & TypeCreature) != 0)
                t.Kind = (bf & BfVendor) != 0 ? Kind.Vendor : (bf & BfAttackable) != 0 ? Kind.Monster : bfRead ? Kind.Npc
                    : (h.HasObjectIsAttackable && h.ObjectIsAttackable(t.Id)) ? Kind.Monster : Kind.Npc;
            else if ((bf & BfPortal) != 0 || (type & TypePortal) != 0) t.Kind = Kind.Portal;
            else if ((bf & BfLifestone) != 0 || (type & TypeLifeStone) != 0) t.Kind = Kind.Lifestone;
            else if ((bf & BfCorpse) != 0 || n.StartsWith("Corpse of ", StringComparison.OrdinalIgnoreCase)) t.Kind = Kind.Corpse;
            else if ((bf & BfDoor) != 0) t.Kind = Kind.Door;
            else if (!typeRead && !bfRead && (bf & BfAttackable) != 0) t.Kind = Kind.Monster;
            else t.Kind = Kind.None;
        }

        /// <summary>"Portal to Facility Hub" -> "Facility Hub"; null for a bare "Portal".</summary>
        public static string PortalName(string n)
        {
            if (string.IsNullOrEmpty(n)) return null;
            n = n.Trim();
            if (n.StartsWith("Portal to ", StringComparison.OrdinalIgnoreCase)) n = n.Substring(10);
            if (n.EndsWith(" Portal", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 7);
            return n.Length == 0 || n.Equals("Portal", StringComparison.OrdinalIgnoreCase) ? null : n;
        }
    }

    /// <summary>The player's places (their own places.tsv; none ships): towns, lifestones and outdoor portals in world metres.</summary>
    internal static class Catalog
    {
        internal sealed class Place { public Kind Kind; public string Name; public float X, Y; public bool Acx; }

        private static List<Place> _places;
        private static Dictionary<int, string> _names;

        public static List<Place> Places { get { Load(); return _places; } }

        /// <summary>The player's own catalog (the places.tsv format); none = no towns, lifestones or portal names beyond what the client knows.</summary>
        internal static string FilePath;

        private static void Load()
        {
            if (_places != null) return;
            var list = new List<Place>();
            var votes = new Dictionary<int, Dictionary<string, int>>();
            try
            {
                string text = FilePath != null && File.Exists(FilePath) ? File.ReadAllText(FilePath) : "";
                foreach (string line in text.Split('\n'))
                {
                    string[] f = line.TrimEnd('\r').Split('\t');
                    if (f.Length < 4 || f[0].Length != 1) continue;
                    if (f[0] == "P" && f.Length > 7 && f[7].Length > 0 && int.TryParse(f[7], NumberStyles.HexNumber, null, out int to))
                    {
                        string pn = Things.PortalName(f[1]);
                        if (pn != null)
                        {
                            if (!votes.TryGetValue(to, out var v)) votes[to] = v = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            v.TryGetValue(pn, out int c); v[pn] = c + 1;
                        }
                    }
                    if (!double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double ns)) continue;
                    if (!double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double ew)) continue;
                    var p = new Place { Name = f[1], X = (float)((ew * 10 + 1019.5) * 24), Y = (float)((ns * 10 + 1019.5) * 24) };
                    if (f[0] == "T") p.Kind = Kind.Town;
                    else if (f[0] == "L") { p.Kind = Kind.Lifestone; p.Name = null; }
                    else if (f[0] == "P")
                    {
                        if (f.Length > 9 && f[9].Length > 0) continue;   // stands inside a dungeon
                        p.Kind = Kind.Place; p.Name = Things.PortalName(f[1]); p.Acx = f.Length > 8 && f[8] == "1";
                    }
                    else continue;
                    list.Add(p);
                }
            }
            catch { }
            var names = new Dictionary<int, string>();
            foreach (var kv in votes)
            {
                string best = null; int bc = 0;
                foreach (var nv in kv.Value)
                    if (nv.Value > bc || (nv.Value == bc && best != null && nv.Key.Length < best.Length)) { best = nv.Key; bc = nv.Value; }
                names[kv.Key] = best;
            }
            _names = names;
            _places = list;
        }

        public static string DungeonName(int lb) { Load(); return _names.TryGetValue(lb, out string s) ? s : null; }

        public static string NearestTown(float x, float y, float within)
        {
            Load();
            string best = null; float bd = within * within;
            foreach (Place p in _places)
            {
                if (p.Kind != Kind.Town) continue;
                float d = (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y);
                if (d < bd) { bd = d; best = p.Name; }
            }
            return best;
        }
    }
}
