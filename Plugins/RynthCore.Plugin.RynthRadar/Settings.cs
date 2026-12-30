// RynthRadar - Settings.cs: zoom in and out of doors, north-up, what is shown and in which colours;
// <suite dir>\RynthRadar\settings.txt. Changed from the Radar Settings window (SettingsView) and the /radar commands.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace RynthRadar
{
    internal sealed class Settings
    {
        public float ScaleIn = 3f, ScaleOut = 1f;
        public bool NorthUp = true;
        /// <summary>Distances in yards and miles instead of metres (2026-12-15: follow the client; Rynth can't read
        /// Mattekar's choice yet, so it's /radar units metric|imperial).</summary>
        public bool Imperial;
        /// <summary>Dungeons: also draw the levels above mine, faintly (/radar levels all|mine).</summary>
        public bool AllLevels;
        /// <summary>12-16 (a player: "keeps moving from where I set it when it restores the 3d world"): where the window sits,
        /// as the nearest screen corner and the gap to it ("tr,12,40"); empty until it is placed. RadarView.KeepPlace.</summary>
        public string Place = "";

        // What is drawn (12-29: the Radar Settings window). Everything on but the player names, as it always was.
        public bool ShowMonsters = true, ShowPlayers = true, ShowNpcs = true, ShowVendors = true, ShowPortals = true,
            ShowDoors = true, ShowCorpses = true, ShowLifestones = true;
        public bool PortalLabels = true, PlaceLabels = true, PlayerNames, HoverNames = true;
        public bool RangeRings = true, RimMarks = true, Clock = true, Plate = true, SelectionRing = true;
        /// <summary>The dots' size, times the usual (0.5 to 3).</summary>
        public float DotSize = 1f;

        /// <summary>The colours that can be set, by their settings-file key, with the name the window shows.</summary>
        public static readonly (string Key, string Label)[] ColorKeys =
        {
            ("pkEnemy", "Enemy player killers"), ("pkAlly", "Allegiance player killers"), ("player", "Other players"),
            ("monster", "Monsters"), ("npc", "NPCs"), ("vendor", "Vendors"), ("portal", "Portals"), ("door", "Doors"),
            ("corpse", "Corpses"), ("lifestone", "Lifestones"), ("selection", "Selection ring"),
        };
        // key -> 0xRRGGBB; a key that isn't here keeps the radar's own colour
        private readonly Dictionary<string, uint> _colors = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Goes up when a colour changes, so the palette is worked out again.</summary>
        public int ColorVersion { get; private set; }

        public bool TryColor(string key, out uint rgb) { lock (_colors) return _colors.TryGetValue(key, out rgb); }
        public void SetColor(string key, uint rgb) { lock (_colors) _colors[key] = rgb & 0xFFFFFF; ColorVersion++; Changed(); }
        public void ResetColors() { lock (_colors) _colors.Clear(); ColorVersion++; Changed(); }

        private long _dirtyAt = -1;
        private readonly string _file;

        public Settings(string file) { _file = file; Load(); }

        public void Changed() { if (_dirtyAt < 0) _dirtyAt = Environment.TickCount64; }

        private static string B(bool v) => v ? "1" : "0";

        /// <summary>The file's text: one key=value a line.</summary>
        internal string Text()
        {
            var sb = new StringBuilder();
            void L(string k, string v) => sb.Append(k).Append('=').Append(v).Append('\n');
            L("scaleIn", ScaleIn.ToString(CultureInfo.InvariantCulture));
            L("scaleOut", ScaleOut.ToString(CultureInfo.InvariantCulture));
            L("northUp", B(NorthUp)); L("imperial", B(Imperial)); L("levels", AllLevels ? "all" : "mine"); L("place", Place);
            L("showMonsters", B(ShowMonsters)); L("showPlayers", B(ShowPlayers)); L("showNpcs", B(ShowNpcs)); L("showVendors", B(ShowVendors));
            L("showPortals", B(ShowPortals)); L("showDoors", B(ShowDoors)); L("showCorpses", B(ShowCorpses)); L("showLifestones", B(ShowLifestones));
            L("portalLabels", B(PortalLabels)); L("placeLabels", B(PlaceLabels)); L("playerNames", B(PlayerNames)); L("hoverNames", B(HoverNames));
            L("rangeRings", B(RangeRings)); L("rimMarks", B(RimMarks)); L("clock", B(Clock)); L("plate", B(Plate)); L("selectionRing", B(SelectionRing));
            L("dotSize", DotSize.ToString(CultureInfo.InvariantCulture));
            lock (_colors)
                foreach ((string key, _) in ColorKeys)
                    if (_colors.TryGetValue(key, out uint rgb)) L("color." + key, rgb.ToString("X6", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public void SaveIfDue(bool now = false)
        {
            if (_dirtyAt < 0 || (!now && Environment.TickCount64 - _dirtyAt < 2000)) return;
            _dirtyAt = -1;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                File.WriteAllText(_file, Text());
            }
            catch { }
        }

        private void Load()
        {
            try
            {
                if (_file.Length > 0 && File.Exists(_file)) Read(File.ReadAllLines(_file));
            }
            catch { }
        }

        /// <summary>Takes the settings from the file's lines; a line that doesn't read is skipped, a key that is missing keeps its value.</summary>
        internal void Read(IEnumerable<string> lines)
        {
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                bool on = v != "0";
                switch (k)
                {
                    case "scaleIn": if (F(v, out float a)) ScaleIn = Math.Max(0.5f, Math.Min(12f, a)); break;
                    case "scaleOut": if (F(v, out float b)) ScaleOut = Math.Max(0.03f, Math.Min(12f, b)); break;
                    case "northUp": NorthUp = on; break;
                    case "imperial": Imperial = v == "1"; break;
                    case "levels": AllLevels = v == "all"; break;
                    case "place": Place = v; break;
                    case "showMonsters": ShowMonsters = on; break;
                    case "showPlayers": ShowPlayers = on; break;
                    case "showNpcs": ShowNpcs = on; break;
                    case "showVendors": ShowVendors = on; break;
                    case "showPortals": ShowPortals = on; break;
                    case "showDoors": ShowDoors = on; break;
                    case "showCorpses": ShowCorpses = on; break;
                    case "showLifestones": ShowLifestones = on; break;
                    case "portalLabels": PortalLabels = on; break;
                    case "placeLabels": PlaceLabels = on; break;
                    case "playerNames": PlayerNames = v == "1"; break;
                    case "hoverNames": HoverNames = on; break;
                    case "rangeRings": RangeRings = on; break;
                    case "rimMarks": RimMarks = on; break;
                    case "clock": Clock = on; break;
                    case "plate": Plate = on; break;
                    case "selectionRing": SelectionRing = on; break;
                    case "dotSize": if (F(v, out float d)) DotSize = Math.Max(0.5f, Math.Min(3f, d)); break;
                    default:
                        if (k.StartsWith("color.", StringComparison.OrdinalIgnoreCase)
                            && uint.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb) && rgb <= 0xFFFFFF)
                        {
                            string key = k.Substring(6);
                            foreach ((string known, _) in ColorKeys)
                                if (known.Equals(key, StringComparison.OrdinalIgnoreCase)) { lock (_colors) _colors[known] = rgb; ColorVersion++; }
                        }
                        break;
                }
            }
        }

        private static bool F(string v, out float f) => float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f) && float.IsFinite(f);

        /// <summary>Whether that kind of thing is drawn.</summary>
        public bool Shows(Kind kind) => kind switch
        {
            Kind.Monster => ShowMonsters, Kind.Player => ShowPlayers, Kind.Npc => ShowNpcs, Kind.Vendor => ShowVendors,
            Kind.Portal => ShowPortals, Kind.Door => ShowDoors, Kind.Corpse => ShowCorpses, Kind.Lifestone => ShowLifestones,
            _ => true,
        };
    }
}
