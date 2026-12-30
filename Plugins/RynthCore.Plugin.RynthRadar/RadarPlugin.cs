// RynthRadar - RadarPlugin.cs
// The plugin: one window, "Radar", that rynth-host (or RynthCore) hosts through the sections manifest and draws
// through RynthPluginRenderEmbed. Round and frameless, on the bar, open to begin with. /radar opens and closes it;
// /radar north switches north-up / heading-up. Settings (zoom in and out of doors, north-up) are kept in
// <suite dir>\RynthRadar\settings.txt.
using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RynthCore.Plugin.Shared;
using RynthCore.Plugin.Shared.RynthUi;
using RynthCore.PluginCore;
using RynthCore.PluginSdk;

namespace RynthRadar
{
    public sealed class RadarPlugin : RynthPluginBase
    {
        internal static readonly IntPtr NamePointer = Marshal.StringToHGlobalAnsi("RynthRadar");
        internal static readonly IntPtr VersionPointer = Marshal.StringToHGlobalAnsi("0.3.0");
        internal const string WindowTitle = "Radar";
        internal const string SettingsTitle = "Radar Settings", SettingsSurface = "window:radarsettings";
        internal static readonly byte[] SectionsJson = Encoding.UTF8.GetBytes(
            "{\"version\":1,\"windows\":[{\"id\":\"radar\",\"title\":\"" + WindowTitle + "\",\"surface\":\"window:radar\"," +
            "\"icon\":\"\",\"width\":300,\"height\":300,\"minWidth\":150,\"minHeight\":150,\"bar\":true,\"edgeToEdge\":true," +
            "\"takeOver\":true,\"chrome\":\"none\",\"fitHeight\":true,\"corner\":\"topRight\",\"server\":\"\"}," +
            "{\"id\":\"radar-settings\",\"title\":\"" + SettingsTitle + "\",\"surface\":\"" + SettingsSurface + "\"," +
            "\"icon\":\"\",\"width\":330,\"height\":520,\"minWidth\":260,\"minHeight\":240,\"bar\":false,\"edgeToEdge\":false," +
            "\"takeOver\":false,\"chrome\":\"\",\"fitHeight\":false,\"server\":\"\"}]}\0");

        // windows (sections manifest, render embed) and the live object list are newer than the SDK baseline
        public override uint MinimumApiVersion => 90;

        internal Things Things { get; } = new Things();
        private MapWorld _world;
        private RadarView _view;
        private readonly SettingsView _settingsView = new SettingsView();
        private Settings _set;
        private bool _toldNoDats;
        private CommandReply _reply;

        public override int Initialize()
        {
            ImGuiNativeBinding.Ensure(m => Log("[RynthRadar] " + m));
            RynthUi.Init(Host);
            _reply = new CommandReply("[Radar]", (t, c) => Host.WriteToChat(t, c), t => Log(t));
            string suite = Environment.GetEnvironmentVariable("RYNTHSUITE_DIR");
            if (string.IsNullOrEmpty(suite)) suite = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RynthCore", "link");
            CarryOver(Path.Combine(suite, "EhRadar"), Path.Combine(suite, "RynthRadar"));
            _set = new Settings(Path.Combine(suite, "RynthRadar", "settings.txt"));
            Catalog.FilePath = Path.Combine(suite, "RynthRadar", "places.tsv");
            _world = MapWorld.Open(RynthCore.Plugin.Shared.ClientDataFolder.Find(Host), out string tried);
            Log(_world != null ? "[RynthRadar] map files: " + _world.Folder : "[RynthRadar] no client_cell_1.dat / client_portal.dat in " + tried);
            _view = new RadarView();
            return 0;
        }

        public override void Shutdown()
        {
            _set?.SaveIfDue(true);
            _world?.Dispose();
            _world = null;
        }

        public override void OnLogout() { Things.Clear(); }

        public override void OnLoginComplete()
        {
            if (_world == null && !_toldNoDats)
            {
                _toldNoDats = true;
                _reply.Fail("No map files found (client_cell_1.dat). Dots only.");
            }
        }

        public override void OnTick()
        {
            Things.Refresh(Host);
            if (_view != null && _view.WantSettings) { _view.WantSettings = false; Host.SetPanelOpen(SettingsTitle, RynthPanelOpen.Toggle); }
            FollowRynthNavArrow();
            _set.SaveIfDue();
            _reply?.Flush();
        }

        // Coordinates as people write them: "61.4S, 82.5E", "61.4s 82.5e", "61S 82E"
        private static readonly System.Text.RegularExpressions.Regex Coords = new(
            @"(?<![\w.])(\d{1,3}(?:\.\d+)?)\s*([NnSs])(?![A-Za-z])[\s,;/]*(\d{1,3}(?:\.\d+)?)\s*([EeWw])(?![A-Za-z])");

        /// <summary>The gold arrow's goal from coordinates (2026-12-15: only coordinates the player types, not other
        /// people's: "people post coordinates all the time"). Map metres as RadarView keeps them.</summary>
        private bool SetGoal(string text, bool say)
        {
            var m = Coords.Match(text ?? "");
            if (!m.Success) return false;
            double ns = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * (char.ToUpperInvariant(m.Groups[2].Value[0]) == 'S' ? -1 : 1);
            double ew = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) * (char.ToUpperInvariant(m.Groups[4].Value[0]) == 'W' ? -1 : 1);
            if (Math.Abs(ns) > 102 || Math.Abs(ew) > 102) return false;
            _view.GoalX = (float)((ew * 10 + 1019.5) * 24); _view.GoalY = (float)((ns * 10 + 1019.5) * 24);
            _view.GoalText = m.Value; _view.GoalOn = true;
            _goalFromNav = false;
            if (say) _reply.Ok("Arrow to " + m.Value + ".");
            return true;
        }

        // RynthNav's arrow (2026-12-23): while RynthNav points somewhere on the
        // map (its status JSON's "arrow": the current step, a place or the portal a route takes next), the gold arrow points
        // there too, and goes when RynthNav's arrow does. A goal set here (/radar arrow, my own coordinates) stays until
        // RynthNav's arrow changes. Read twice a second, through the host (GetPluginExportJson, API 66).
        private long _navPolledMs;
        private string _navArrowKey = "";
        private bool _goalFromNav;

        private void FollowRynthNavArrow()
        {
            long now = Environment.TickCount64;
            if (now - _navPolledMs < 500 || !Host.HasGetPluginExportJson) return;
            _navPolledMs = now;
            string? json = Host.GetPluginExportJson("RynthNav", "RynthNavGetStatusJson");
            string key = "", name = "";
            double ns = 0, ew = 0;
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("arrow", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Object
                        && a.TryGetProperty("onMap", out var onMap) && onMap.GetInt32() != 0
                        && a.TryGetProperty("ns", out var n) && a.TryGetProperty("ew", out var e))
                    {
                        ns = n.GetDouble();
                        ew = e.GetDouble();
                        name = a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                        key = name + "|" + ns.ToString("F3", CultureInfo.InvariantCulture) + "|" + ew.ToString("F3", CultureInfo.InvariantCulture);
                    }
                }
                catch { return; }   // a bad read: the arrow stays as it is
            }
            if (key == _navArrowKey) return;
            _navArrowKey = key;
            if (key.Length == 0)
            {
                if (_goalFromNav) { _view.GoalOn = false; _goalFromNav = false; }   // RynthNav's arrow went: so does ours
                return;
            }
            _view.GoalX = (float)((ew * 10 + 1019.5) * 24); _view.GoalY = (float)((ns * 10 + 1019.5) * 24);
            _view.GoalText = name; _view.GoalOn = true;
            _goalFromNav = true;
        }

        /// <summary>On Mattekar only /commands reach the plugin from the chat bar, so my own line is caught as the server
        /// shows it back: "You say, ...", or a line carrying my name as the speaker ("[Mira]: 61.4S, 82.5E",
        /// "Mira says, ..."). Other people's coordinates never move the arrow.</summary>
        public override void OnChatWindowText(string? text, int chatType, ref int eat)
        {
            if (string.IsNullOrEmpty(text) || text.StartsWith("[Radar]") || !Coords.IsMatch(text)) return;
            string t = text.TrimStart();
            bool mine = t.StartsWith("You ", StringComparison.Ordinal);
            if (!mine && Host.TryGetObjectName(Host.GetPlayerId(), out string me) && !string.IsNullOrEmpty(me))
            {
                int at = t.IndexOf(me, StringComparison.Ordinal);
                // the name before the message itself, as its speaker (not merely mentioned after the coordinates)
                mine = at >= 0 && at < Coords.Match(t).Index && (t.IndexOf(me + "]", at, StringComparison.Ordinal) == at
                    || t.IndexOf(me + " says", at, StringComparison.Ordinal) == at || t.IndexOf(me + " tells", at, StringComparison.Ordinal) == at
                    || t.IndexOf(me + ":", at, StringComparison.Ordinal) == at);
            }
            if (mine) SetGoal(t, false);
        }

        public override void OnChatBarEnter(string text, ref int eat)
        {
            if (text == null) return;
            string t = text.Trim();
            if (t.StartsWith("/radar arrow", StringComparison.OrdinalIgnoreCase))
            {
                eat = 1;
                string rest = t.Substring(12).Trim();
                if (rest.Equals("off", StringComparison.OrdinalIgnoreCase) || rest.Equals("clear", StringComparison.OrdinalIgnoreCase))
                { _view.GoalOn = false; _reply.Ok("Arrow off."); }
                else if (!SetGoal(rest, true)) _reply.Fail("/radar arrow 61.4S 82.5E, or /radar arrow off");
                return;
            }
            // anything else I type with coordinates in it (a /f, a tell, plain chat) points the arrow there, and goes out as typed
            if (!t.StartsWith("/radar", StringComparison.OrdinalIgnoreCase)) { SetGoal(t, false); return; }
            if (!t.Equals("/radar", StringComparison.OrdinalIgnoreCase) && !t.StartsWith("/radar ", StringComparison.OrdinalIgnoreCase)) return;
            eat = 1;
            string arg = t.Length > 6 ? t.Substring(6).Trim().ToLowerInvariant() : "";
            switch (arg)
            {
                case "units metric": case "metric":
                    _set.Imperial = false; _set.Changed(); _reply.Ok("Metres."); break;
                case "levels all":
                    _set.AllLevels = true; _set.Changed(); _reply.Ok("Dungeons: levels above shown faintly."); break;
                case "levels mine":
                    _set.AllLevels = false; _set.Changed(); _reply.Ok("Dungeons: my level and below."); break;
                case "units imperial": case "imperial":
                    _set.Imperial = true; _set.Changed(); _reply.Ok("Yards and miles."); break;
                case "north":
                    _set.NorthUp = !_set.NorthUp; _set.Changed();
                    _reply.Ok(_set.NorthUp ? "North up." : "Heading up.");
                    break;
                case "settings": Host.SetPanelOpen(SettingsTitle, RynthPanelOpen.Toggle); break;
                case "labels on": case "labels off":
                    _set.PortalLabels = _set.PlaceLabels = arg.EndsWith("on"); _set.Changed();
                    _reply.Ok(_set.PortalLabels ? "Labels on." : "Labels off."); break;
                case "on": case "open": Host.SetPanelOpen(WindowTitle, RynthPanelOpen.Open); break;
                case "off": case "close": Host.SetPanelOpen(WindowTitle, RynthPanelOpen.Close); break;
                case "":
                    Host.SetPanelOpen(WindowTitle, RynthPanelOpen.Toggle); break;
                default:
                    _reply.Fail("/radar [on|off|settings|labels on|labels off|north|units metric|units imperial|levels all|levels mine|arrow <coords>|arrow off]"); break;
            }
        }

        private int _errors;
        internal void LogError(Exception ex)
        {
            if (++_errors <= 20) Log("[RynthRadar] draw failed: " + ex.GetType().Name + ": " + ex.Message + " " + ex.StackTrace?.Split('\n')[0]);
        }

        /// <summary>12-17: the radar was called EhRadar until this release. Its settings and the player's places list
        /// move to the new folder once, the first time it starts (the old folder is left as it was).</summary>
        private static void CarryOver(string oldDir, string newDir)
        {
            try
            {
                if (Directory.Exists(newDir) || !Directory.Exists(oldDir)) return;
                Directory.CreateDirectory(newDir);
                foreach (string f in Directory.GetFiles(oldDir))
                    File.Copy(f, Path.Combine(newDir, Path.GetFileName(f)));
            }
            catch { }   // a fresh start then: default settings, no places list
        }

        /// <summary>RynthPluginRenderEmbed for "window:radar".</summary>
        internal int RenderEmbed(string surface, float width, float height, out float wantWidth, out float wantHeight)
        {
            // fitHeight (12-16): the height asked for is the width and the plate's strip under the ring, so the ring stays
            // round and the host draws no resize grip of its own (the radar's gold corner sizes it)
            wantWidth = width; wantHeight = width + (surface == "window:radar" ? RadarView.PlateRoom : 0);
            if (surface == SettingsSurface) { wantHeight = height; _settingsView.Draw(_set, _view.Pal); return 1; }
            if (surface != "window:radar") return 0;
            _view.Imperial = _set.Imperial;
            _view.AllLevels = _set.AllLevels;
            _view.Draw(Host, _world, Things, _set, width, height);
            if (_view.WantSide > 0) { wantWidth = _view.WantSide; wantHeight = _view.WantSide + RadarView.PlateRoom; }
            return 1;
        }
    }

    public static unsafe class PluginExports
    {
        private static readonly RynthPluginRuntime<RadarPlugin> Runtime = new RynthPluginRuntime<RadarPlugin>();
        private static IntPtr _sections;

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginInit", CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int Init(RynthCoreApiNative* api) => Runtime.Init(api);

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginShutdown", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void Shutdown() { try { Runtime.Shutdown(); } catch { } }

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginName", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static IntPtr GetName() => RadarPlugin.NamePointer;

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginVersion", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static IntPtr GetVersion() => RadarPlugin.VersionPointer;

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginTick", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void Tick() => Runtime.OnTick();

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginOnLoginComplete", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void OnLoginComplete() => Runtime.OnLoginComplete();

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginOnLogout", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void OnLogout() => Runtime.OnLogout();

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginOnChatBarEnter", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void OnChatBarEnter(IntPtr textUtf16, IntPtr eatFlag) => Runtime.OnChatBarEnter(textUtf16, eatFlag);

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginOnChatWindowText", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void OnChatWindowText(IntPtr textUtf16, int chatType, IntPtr eatFlag) => Runtime.OnChatWindowText(textUtf16, chatType, eatFlag);

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginGetSectionsJson", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static IntPtr GetSectionsJson()
        {
            try
            {
                if (_sections == IntPtr.Zero)
                {
                    IntPtr p = Marshal.AllocHGlobal(RadarPlugin.SectionsJson.Length);
                    Marshal.Copy(RadarPlugin.SectionsJson, 0, p, RadarPlugin.SectionsJson.Length);
                    _sections = p;
                }
                return _sections;
            }
            catch { return IntPtr.Zero; }
        }

        [UnmanagedCallersOnly(EntryPoint = "RynthPluginRenderEmbed", CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int RenderEmbed(byte* surface, float width, float height, float* wantWidth, float* wantHeight)
        {
            try
            {
                RadarPlugin p = Runtime.Plugin;
                if (p == null || surface == null) return 0;
                string name = Marshal.PtrToStringUTF8((IntPtr)surface) ?? "";
                int r = p.RenderEmbed(name, width, height, out float ww, out float wh);
                if (wantWidth != null) *wantWidth = ww;
                if (wantHeight != null) *wantHeight = wh;
                return r;
            }
            catch (Exception ex)
            {
                try { Runtime.Plugin?.LogError(ex); } catch { }
                return -2;
            }
        }
    }
}
