// RynthRadar - Settings.cs: zoom in and out of doors, north-up; <suite dir>\RynthRadar\settings.txt.
using System;
using System.Globalization;
using System.IO;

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
        private long _dirtyAt = -1;
        private readonly string _file;

        public Settings(string file) { _file = file; Load(); }

        public void Changed() { if (_dirtyAt < 0) _dirtyAt = Environment.TickCount64; }

        public void SaveIfDue(bool now = false)
        {
            if (_dirtyAt < 0 || (!now && Environment.TickCount64 - _dirtyAt < 2000)) return;
            _dirtyAt = -1;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                File.WriteAllText(_file, string.Format(CultureInfo.InvariantCulture, "scaleIn={0}\nscaleOut={1}\nnorthUp={2}\nimperial={3}\nlevels={4}\nplace={5}\n", ScaleIn, ScaleOut, NorthUp ? 1 : 0, Imperial ? 1 : 0, AllLevels ? "all" : "mine", Place));
            }
            catch { }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_file)) return;
                foreach (string line in File.ReadAllLines(_file))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    if (k == "scaleIn" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float a)) ScaleIn = Math.Max(0.5f, Math.Min(12f, a));
                    if (k == "scaleOut" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float b)) ScaleOut = Math.Max(0.03f, Math.Min(12f, b));
                    if (k == "northUp") NorthUp = v != "0";
                    if (k == "imperial") Imperial = v == "1";
                    if (k == "levels") AllLevels = v == "all";
                    if (k == "place") Place = v;
                }
            }
            catch { }
        }
    }
}
