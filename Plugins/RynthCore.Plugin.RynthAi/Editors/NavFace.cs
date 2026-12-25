// ============================================================================
//  RynthAi - Editors/NavFace.cs (from RynthCore's Engine/ImGui/Panels/NavFace.cs, 2026-12-10)
//  ImGui face of the Nav panel (UI/Panels/NavPanel.cs), redrawn 2026-11-29 from the owner's
//  Claude Design canvas ("re-invent the Nav screen": it was cluttered, hard to use, and had no
//  Follow). Four tabs, Route | Follow | Patrol | Hunt, each under one status card that says what
//  nav is doing and holds the one Start / Stop button for that tab.
//
//  Route: the nav file (a menu with a filter, New route, Save, Save as and stray VirindiTank navs),
//  what happens at the end (Run once, Loop, There and back), the step list (▲▼ on the left of each
//  step, ✕ on the right; click selects, Ctrl/Shift-click selects more, double-click goes there next,
//  right-click has the row menu, Delete deletes), the bar a selected step gets (a chat step's
//  command with ✓ / ✗, a jump's facing and power, move, duplicate, delete, Go here next, Move to
//  me), Route tools (nearest, restart, reverse, tidy up, trail to route, the world overlays, the
//  waypoint reach, clear) and the add bar: Add waypoint here, Record, and one button each for
//  Portal, Recall, Wait, Chat, Jump, Vendor, NPC and More. A new chat step is added only on ✓.
//  Follow: who (the fellowship leader, someone by name with the players nearby, or whoever is
//  selected) and how close. Patrol: the dungeon patrol and its options. Hunt: the hunt and its
//  options; only when RynthAi says the build has it in its panels (HuntAvailable: not in the
//  public releases).
//
//  Data: UiSources.Nav (hub) and NavCommands. Button actions change a private copy at once; the
//  plugin applies commands immediately, so the next snapshot (requested right after) replaces the
//  copy. Edits send indices into the route this face shows, so the selection is remapped locally as
//  the copy changes. The reach, patrol and hunt options read UiSources.NavSettings and save through
//  SettingsCommands, like the Settings face. Sizes come from the font, so the panel's text size
//  scales the whole layout.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using RynthCore.Plugin.Shared;
using RynthCore.Plugin.Shared.RynthUi;
using static RynthCore.Plugin.RynthAi.Editors.FaceKit;
using Gui = ImGuiNET.ImGui;

namespace RynthCore.Plugin.RynthAi.Editors;

internal sealed class NavFace : IImGuiPanel
{
    public const string Title = "Nav";

    private enum Tab { Route, Follow, Patrol, Hunt }
    private enum Menu { None, File, Tools, Wait, Chat, More }
    private enum Place { After, Before, End }
    private enum Who { Leader, Name, Target }

    // ── Palette (ABGR via RynthTheme.Argb); the theme's own colours where it has them ──
    private static uint C(uint argb) => RynthTheme.Argb(argb);
    /// <summary>A border colour with no alpha: the frame draws none (0 would mean "the theme's border").</summary>
    private const uint NoLine = 0x00000001u;
    private static uint Alpha(uint abgr, float a) => (abgr & 0x00FFFFFF) | ((uint)Math.Clamp(a * 255f, 0, 255) << 24);
    private static readonly uint CardBg = C(0xFF101822), CardLine = C(0xFF1E3044), WarnLine = C(0xFF6B5420),
        StartLine = C(0xFF2E8A2E), StopLine = C(0xFFA83434), RecRed = C(0xFFE04848), IdleChipBg = C(0xFF16283A),
        IdleChipFg = C(0xFFB8C8D8), TileBg = C(0xFF16283A), TileLine = C(0xFF24384D), PickBg = C(0xFF264C59);
    private static readonly uint IcoPoint = C(0xFF26D9E6), IcoRecall = C(0xFFB48CF0), IcoWait = C(0xFFE8B333),
        IcoChat = C(0xFF7DB8F0), IcoVendor = C(0xFF8CD96B), IcoPortal = C(0xFFC88CF0), IcoNpc = C(0xFFF0A860),
        IcoJump = C(0xFF5CE0C0), IcoCheck = C(0xFF33CC66);

    // ── State ──
    private NavPayload _data = new();
    private long _seenVersion = -1;
    private Tab _tab = Tab.Route;
    private bool _tabPicked;            // the player picked a tab (else it follows what is running once)
    private bool _typing;

    // Selection: _selected is the focus row; _multi every selected row (contains _selected).
    private int _selected = -1, _anchor = -1;
    private readonly HashSet<int> _multi = new();
    private Place _place = Place.After;
    private bool _pendingBump;          // an add after/before the selection: select past it once it lands
    private int _countBeforeAdd;
    private int _lastActive = -1;
    private bool _scrollToActive;
    private long _editVersion;           // the shared selection last taken (NavPayload.EditSelectionVersion)
    private long _pickSent = Environment.TickCount64 << 8, _pickUntil;   // our last selectEditPoint, and how long to wait for it
    private bool _scrollToSelected;

    // Rows, rebuilt with each snapshot or local edit (no per-frame strings).
    private sealed class Row
    {
        public string Num = "", Label = "", Detail = "", Dist = "", Icon = "";
        public uint IconColor;
    }
    private readonly List<Row> _rows = new();

    private string _fileLabel = "New route (unsaved)", _stepCount = "";
    private string[] _navFiles = Array.Empty<string>();

    // Text boxes
    private readonly byte[] _chat = new byte[256];       // the selected chat step's command
    private int _chatLoadedFor = -1;
    private string _chatOriginal = string.Empty;
    private readonly byte[] _newChat = new byte[256];    // the new chat step being typed
    private readonly byte[] _fileFilter = new byte[64];
    // Keyboard picking in "Find a nav" (Up / Down / Enter / Escape, SearchPick; a 2026-12 Discord request):
    // the highlighted nav file, the search it was last kept for, and "scroll it into view" after a key.
    private int _fileHighlight = -1;
    private string _fileHighlightFor = string.Empty;
    private bool _fileScroll;
    private readonly List<int> _fileMatches = new();
    private readonly byte[] _saveName = new byte[128];
    private bool _saveAsOpen;
    private readonly byte[] _jumpDeg = new byte[16];
    private readonly byte[] _jumpPct = new byte[16];
    private int _jumpLoadedFor = -1;
    private readonly byte[] _followName = new byte[64];
    private readonly byte[] _reach = new byte[16];
    private bool _reachTyping;

    // Menus (popups drawn at the end of Draw, outside the list child)
    private Menu _menu = Menu.None, _menuRequest = Menu.None;
    private Vector2 _menuAt, _menuPivot;
    private float _menuW;
    private bool _menuFocus;
    private bool _clearAsk;
    private readonly Picker _picker = new("##nav_pick");

    // Follow
    private Who _who = Who.Leader;
    private bool _whoPicked;

    // Settings snapshot (reach, patrol and hunt options)
    private NavSettings? _settings;
    private long _settingsVersion = -1;

    // Card (rebuilt when its inputs change)
    private string _cardChip = "", _cardMeta = "", _cardTitle = "", _cardSub = "", _cardBtn = "";
    private uint _cardChipFg, _cardChipBg, _cardBorder;
    private bool _cardStop, _cardEnabled = true, _cardProgress;
    private float _cardPct;
    private int _cardKey;

    // "Insert point above / below": a waypoint where you stand, before / after the clicked step (the old panel's
    // "Insert: Above / Below", which the 2026-11-29 redesign left only under More; a 2026-12 Discord request).
    private static readonly string[] RowMenu = { "Go here next", "Insert point above", "Insert point below", "Move to me", "Move up", "Move down", "Duplicate", "Delete" };
    private static readonly double[] WaitSeconds = { 1, 3, 5, 10, 15, 30, 60 };
    private static readonly string[] WaitLabels = Array.ConvertAll(WaitSeconds, s => $"{s:0} s");
    private static readonly double[] TidyYards = { 0.5, 1, 2, 3, 5 };
    private static readonly string[] TidyLabels = Array.ConvertAll(TidyYards, y => $"{y:0.#} yd");
    private static readonly string[] Coverages = { "Whole dungeon", "Loops only", "Everything", "Sweep" };
    private static readonly string[] CoverageSubs =
    {
        "Every room and corridor, small dead ends skipped", "Just the corridors that loop or join junctions",
        "Every reachable spot, dead ends too", "Walks only close enough to see every spot",
    };
    private static readonly string[] HuntPicks = { "Nearest", "Biggest pack", "Most XP" };
    private static readonly string[] HuntPickSubs =
        { "The shortest walk", "Where the most monsters stand together", "The pack worth the most experience" };

    // Sizes from the font (the panel's text size scales the layout)
    private float _fh, _btnH, _rowH, _gap;

    public void OnShown()
    {
        UiSources.Nav.Subscribe();
        UiSources.Nav.RequestRefresh();
        UiSources.NavSettings.Subscribe();
        UiSources.NavSettings.RequestRefresh();
    }

    public void OnHidden()
    {
        UiSources.Nav.Unsubscribe();
        UiSources.NavSettings.Unsubscribe();
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Frame
    // ═══════════════════════════════════════════════════════════════════════

    public void Draw()
    {
        TakeSnapshot();
        TakeSettings();
        _reachTyping = false;   // set again by a reach box being typed in this frame (it may not be drawn at all)
        float w = Begin(out Vector2 origin, out Vector2 size);
        _fh = Gui.GetFontSize();
        _btnH = MathF.Round(_fh + 9);
        _rowH = MathF.Round(_fh + 13);
        _gap = MathF.Round(Math.Max(4, _fh * 0.35f));
        bool typing = false;

        if (!_data.HuntAvailable && _tab == Tab.Hunt) _tab = Tab.Route;
        Tabs(w);
        BuildCardIfChanged();
        Card(w);

        if (_tab == Tab.Route) typing |= RouteTab(w, origin, size);
        else
        {
            // Follow, Patrol and Hunt scroll when the panel is short.
            Gui.PushStyleColor(ImGuiCol.ChildBg, 0u);
            Gui.BeginChild("##nav_body", new Vector2(w, Math.Max(_rowH * 2, Remaining(origin, size))));
            float bw = Gui.GetContentRegionAvail().X;
            switch (_tab)
            {
                case Tab.Follow: typing |= FollowTab(bw); break;
                case Tab.Patrol: PatrolTab(bw); break;
                case Tab.Hunt: HuntTab(bw); break;
            }
            Gui.Dummy(new Vector2(0, 2));
            Gui.EndChild();
            Gui.PopStyleColor();
        }

        End(origin, size);
        typing |= DrawMenus(w);
        _picker.Draw();
        _typing = typing || _reachTyping;
    }

    // ── Tabs ─────────────────────────────────────────────────────────────

    private void Tabs(float w)
    {
        Vector2 p = Gui.GetCursorScreenPos();
        int n = _data.HuntAvailable ? 4 : 3;
        float tw = (w - (n - 1) * 2) / n, h = _rowH;
        var dl = Gui.GetWindowDrawList();
        for (int i = 0; i < n; i++)
        {
            var t = (Tab)i;
            Vector2 tp = new(p.X + i * (tw + 2), p.Y);
            bool on = _tab == t;
            Gui.SetCursorScreenPos(tp);
            Gui.PushID(i);
            if (Gui.InvisibleButton("##tab", new Vector2(tw, h)))
            {
                _tab = t;
                _tabPicked = true;
                CloseMenus();
            }
            bool hot = Gui.IsItemHovered();
            Gui.PopID();
            dl.AddRectFilled(tp, tp + new Vector2(tw, h), on ? PanelBg : hot ? Lighten(ShellBg) : ShellBg, 3);
            if (on) dl.AddRectFilled(new Vector2(tp.X + 4, tp.Y + h - 2), new Vector2(tp.X + tw - 4, tp.Y + h), Teal);
            string label = TabLabel(t);
            float lw = Gui.CalcTextSize(label).X, iw = _fh + 2;
            float x = tp.X + (tw - lw - iw - 3) * 0.5f;
            PhosphorIcons.DrawCentered(dl, ImGuiFonts.Get(UiFont.Ui14), _fh, TabIcon(t), new Vector2(x, tp.Y), new Vector2(iw, h), on ? Teal : Mute);
            dl.AddText(new Vector2(x + iw + 3, tp.Y + (h - _fh) * 0.5f), on ? Text : Mute, label);
            if (ModeTab() == t) dl.AddCircleFilled(new Vector2(tp.X + tw - 7, tp.Y + 7), 3, Green);
        }
        Next(p, h + _gap);
    }

    private static string TabLabel(Tab t) => t switch { Tab.Follow => "Follow", Tab.Patrol => "Patrol", Tab.Hunt => "Hunt", _ => "Route" };
    private static string TabIcon(Tab t) => t switch
    {
        Tab.Follow => RynthIcons.UsersThree, Tab.Patrol => RynthIcons.Footprints, Tab.Hunt => RynthIcons.Crosshair, _ => RynthIcons.Path,
    };

    /// <summary>The tab of whatever moves the character now (null: nothing).</summary>
    private Tab? ModeTab() => _data.Mode switch
    {
        "route" => Tab.Route, "follow" => Tab.Follow, "patrol" => Tab.Patrol, "hunt" => _data.HuntAvailable ? Tab.Hunt : null, _ => null,
    };

    // ── Status card ──────────────────────────────────────────────────────

    private void Card(float w)
    {
        var dl = Gui.GetWindowDrawList();
        Vector2 p = Gui.GetCursorScreenPos();
        var bold = ImGuiFonts.Get(UiFont.UiBold14);
        var chipFont = ImGuiFonts.Get(UiFont.NarrowBold11);
        float pad = MathF.Round(_fh * 0.7f), chipH = MathF.Round(chipFont.FontSize + 6), titleH = bold.FontSize;
        float bh = MathF.Round(_btnH + 6);
        float h = pad + chipH + 4 + titleH + 3 + _fh + (_cardProgress ? 8 : 0) + 8 + bh + pad;
        dl.AddRectFilled(p, p + new Vector2(w, h), CardBg, 6);
        dl.AddRect(p, p + new Vector2(w, h), _cardBorder, 6);
        float x = p.X + pad, y = p.Y + pad, iw = w - pad * 2;

        // Chip + meta
        Vector2 cs = chipFont.CalcTextSizeA(chipFont.FontSize, float.MaxValue, 0, _cardChip);
        float cw = cs.X + 22;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + cw, y + chipH), _cardChipBg, chipH * 0.5f);
        dl.AddCircleFilled(new Vector2(x + 9, y + chipH * 0.5f), 3, _cardChipFg);
        dl.AddText(chipFont, chipFont.FontSize, new Vector2(x + 16, y + (chipH - cs.Y) * 0.5f), _cardChipFg, _cardChip);
        if (_cardMeta.Length > 0)
        {
            dl.PushClipRect(new Vector2(x + cw + 8, y), new Vector2(x + iw, y + chipH), true);
            dl.AddText(new Vector2(x + cw + 8, y + (chipH - _fh) * 0.5f), Mute, _cardMeta);
            dl.PopClipRect();
        }
        y += chipH + 4;

        // Title + sub
        dl.PushClipRect(new Vector2(x, y), new Vector2(x + iw, y + titleH + 3 + _fh), true);
        dl.AddText(bold, bold.FontSize, new Vector2(x, y), Text, _cardTitle);
        y += titleH + 3;
        dl.AddText(new Vector2(x, y), Mute, _cardSub);
        dl.PopClipRect();
        y += _fh;

        if (_cardProgress)
        {
            y += 4;
            dl.AddRectFilled(new Vector2(x, y), new Vector2(x + iw, y + 4), TileBg, 2);
            dl.AddRectFilled(new Vector2(x, y), new Vector2(x + iw * Math.Clamp(_cardPct, 0, 1), y + 4), Teal, 2);
            y += 4;
        }
        y += 8;

        // The one button
        Vector2 bp = new(x, y), bs = new(iw, bh);
        if (Button("##card_btn", "", bp, bs, Text, _cardStop ? StopBg : StartBg, _cardEnabled, border: _cardStop ? StopLine : StartLine))
            CardAction();
        float lw = Gui.CalcTextSize(_cardBtn).X, icw = _fh;
        float lx = bp.X + (bs.X - lw - icw - 6) * 0.5f;
        uint fg = _cardEnabled ? Text : Faded(Text);
        PhosphorIcons.DrawCentered(dl, ImGuiFonts.Get(UiFont.Ui14), _fh, _cardStop ? RynthIcons.Stop : RynthIcons.Play,
            new Vector2(lx, bp.Y), new Vector2(icw, bs.Y), fg);
        dl.AddText(new Vector2(lx + icw + 6, bp.Y + (bs.Y - _fh) * 0.5f), fg, _cardBtn);

        Next(p, h + _gap);
    }

    private void BuildCardIfChanged()
    {
        int key = HashCode.Combine(_seenVersion, _tab, _who, _settingsVersion, Utf8Hash(_followName));
        if (key == _cardKey) return;
        _cardKey = key;
        BuildCard();
    }

    private static int Utf8Hash(byte[] b)
    {
        int h = 17;
        for (int i = 0; i < b.Length && b[i] != 0; i++) h = h * 31 + b[i];
        return h;
    }

    private void Chip(string kind, string text)
    {
        _cardChip = text;
        (_cardChipFg, _cardChipBg) = kind switch
        {
            "run" => (Green, Alpha(Green, 0.16f)),
            "warn" => (Amber, Alpha(Amber, 0.16f)),
            "other" => (Teal, Alpha(Teal, 0.14f)),
            _ => (IdleChipFg, IdleChipBg),
        };
    }

    private void StartBtn(string label, bool enabled = true) { _cardStop = false; _cardBtn = label; _cardEnabled = enabled; }
    private void StopBtn() { _cardStop = true; _cardBtn = "Stop"; _cardEnabled = true; }

    private void BuildCard()
    {
        var d = _data;
        int n = d.Points.Count, active = Math.Clamp(d.ActiveNavIndex, 0, Math.Max(0, n - 1));
        Tab? running = ModeTab();
        bool other = running != null && running != _tab;
        string runName = running switch { Tab.Route => "The route", Tab.Follow => "Follow", Tab.Patrol => "The patrol", Tab.Hunt => "The hunt", _ => "Nav" };
        string runChip = running switch { Tab.Route => "ROUTE RUNNING", Tab.Follow => "FOLLOWING", Tab.Patrol => "PATROLLING", Tab.Hunt => "HUNTING", _ => "RUNNING" };
        _cardBorder = CardLine;
        _cardProgress = false;
        _cardPct = n > 1 ? (float)active / (n - 1) : 0;
        _cardMeta = string.Empty;
        _cardSub = string.Empty;

        switch (_tab)
        {
            case Tab.Route:
                _cardMeta = $"{EndWord(d.RouteType)} · {n} {(n == 1 ? "step" : "steps")}";
                if (other)
                {
                    Chip("other", runChip);
                    _cardTitle = runName + " is running";
                    _cardSub = "Starting the route stops it.";
                    StartBtn("Start the route instead", n > 0);
                }
                else if (running == Tab.Route && d.NavIsStuck)
                {
                    Chip("warn", "STUCK");
                    _cardBorder = WarnLine;
                    _cardTitle = $"Stuck on the way to step {active}";
                    _cardSub = StatusText(d.NavStatusLine);
                    _cardProgress = true;
                    StopBtn();
                }
                else if (running == Tab.Route)
                {
                    Chip("run", "RUNNING");
                    _cardTitle = n > 0 ? Doing(d.Points[active], active) : "Running";
                    _cardSub = d.NavStatusLine.Length > 0 ? StatusText(d.NavStatusLine)
                        : d.ActiveDist >= 0 ? $"{d.ActiveDist:0} yd away" : string.Empty;
                    _cardProgress = true;
                    StopBtn();
                }
                else if (n == 0)
                {
                    Chip("idle", "STOPPED");
                    _cardTitle = "No steps yet";
                    _cardSub = "Add a waypoint, or press Record and walk the route.";
                    StartBtn("Start route", false);
                }
                else
                {
                    Chip("idle", "STOPPED");
                    _cardTitle = $"Stopped at step {active}";
                    _cardSub = $"Start carries on from step {active}." + (d.ActiveDist >= 0 ? $" It is {d.ActiveDist:0} yd away." : "");
                    _cardProgress = true;
                    StartBtn("Start route");
                }
                break;

            case Tab.Follow:
            {
                string target = FollowTargetName();
                _cardMeta = _settings != null ? $"Stay within {_settings.FollowNavMin:0.0} yd" : string.Empty;
                if (other)
                {
                    Chip("other", runChip);
                    _cardTitle = runName + " is running";
                    _cardSub = $"Following {(target.Length > 0 ? target : "someone")} stops it.";
                    StartBtn(target.Length > 0 ? $"Follow {target} instead" : "Pick who to follow", target.Length > 0);
                }
                else if (running == Tab.Follow)
                {
                    string name = d.FollowName.Length > 0 ? d.FollowName : target;
                    if (d.FollowDist < 0)
                    {
                        Chip("warn", "WAITING");
                        _cardBorder = WarnLine;
                        _cardTitle = name.Length > 0 ? $"{name} is out of range" : "No one to follow here";
                        _cardSub = name.Length > 0 ? $"Holding here until {name} is back in view." : "Join a fellowship, or pick someone by name.";
                    }
                    else
                    {
                        Chip("run", "FOLLOWING");
                        _cardTitle = "Following " + name;
                        _cardSub = $"{(d.FollowWho == 2 ? "By name" : "Fellowship leader")} · {d.FollowDist:0} yd away";
                    }
                    StopBtn();
                }
                else if (target.Length == 0)
                {
                    Chip("idle", "STOPPED");
                    _cardTitle = "Pick who to follow";
                    _cardSub = _who == Who.Target ? "Select a player in the game first." : "Type a name or pick someone nearby.";
                    StartBtn("Start following", false);
                }
                else
                {
                    Chip("idle", "STOPPED");
                    _cardTitle = "Ready to follow " + target;
                    double dist = _who switch { Who.Leader => d.LeaderDist, Who.Target => d.SelectedDist, _ => NearbyDist(target) };
                    string whoWord = _who switch { Who.Leader => "Your fellowship leader", Who.Target => "Your selected target", _ => "By name" };
                    _cardSub = dist >= 0 ? $"{whoWord} · {dist:0} yd away" : whoWord;
                    StartBtn("Follow " + target);
                }
                break;
            }

            case Tab.Patrol:
            {
                string place = d.PlaceName.Length > 0 ? Capital(d.PlaceName) : "This dungeon";
                string cov = _settings != null ? Coverages[Math.Clamp(_settings.DunPatrolCoverage, 0, 3)] : "Whole dungeon";
                _cardMeta = d.InDungeon ? place : "Outdoors";
                if (other)
                {
                    Chip("other", runChip);
                    _cardTitle = runName + " is running";
                    _cardSub = "Starting the patrol stops it.";
                    StartBtn("Patrol instead", d.InDungeon);
                }
                else if (running == Tab.Patrol)
                {
                    Chip(d.NavIsStuck ? "warn" : "run", d.NavIsStuck ? "STUCK" : "PATROLLING");
                    if (d.NavIsStuck) _cardBorder = WarnLine;
                    _cardTitle = "Patrolling " + (d.PlaceName.Length > 0 ? d.PlaceName : "the dungeon");
                    _cardSub = d.NavIsStuck ? StatusText(d.NavStatusLine) : $"Step {active} of {n} · {cov}";
                    _cardProgress = true;
                    StopBtn();
                }
                else if (!d.InDungeon)
                {
                    Chip("idle", "STOPPED");
                    _cardTitle = "Go into a dungeon to patrol it";
                    _cardSub = "Outdoors, the Hunt tab walks from monster to monster.";
                    StartBtn("Patrol this dungeon", false);
                }
                else
                {
                    Chip("idle", "STOPPED");
                    _cardTitle = d.PatrolOn ? "Patrol paused" : "Ready to patrol";
                    _cardSub = d.PatrolOn ? $"Stopped at step {active} of {n}. Start lays it again from here." : cov;
                    StartBtn("Patrol this dungeon");
                }
                break;
            }

            case Tab.Hunt:
            {
                string pick = _settings?.OutdoorHuntPick is int hp ? HuntPicks[Math.Clamp(hp, 0, 2)] : "Nearest";
                float radius = _settings?.OutdoorHuntRadius ?? 0, range = _settings?.OutdoorHuntRange ?? 0;
                _cardMeta = d.InDungeon ? "In this dungeon" : radius > 0 ? $"Within {radius:0} yd of the start" : "Anywhere outdoors";
                if (other)
                {
                    Chip("other", runChip);
                    _cardTitle = runName + " is running";
                    _cardSub = "Starting the hunt stops it.";
                    StartBtn("Hunt instead");
                }
                else if (running == Tab.Hunt)
                {
                    Chip("run", "HUNTING");
                    _cardTitle = d.HuntTarget.Length > 0 ? "Walking to " + d.HuntTarget : "Hunting";
                    _cardSub = d.HuntTargetDist >= 0 ? $"{pick} · {d.HuntTargetDist:0} yd away" : d.HuntNote;
                    StopBtn();
                }
                else
                {
                    Chip("idle", "STOPPED");
                    _cardTitle = "Ready to hunt";
                    _cardSub = d.InDungeon ? "In a dungeon it hunts room by room." : range > 0 ? $"{pick} · looks out to {range:0} yd" : pick;
                    StartBtn("Start hunting");
                }
                break;
            }
        }
    }

    private void CardAction()
    {
        var d = _data;
        if (_cardStop)
        {
            switch (_tab)
            {
                case Tab.Follow: NavCommands.Send(new NavCmd { Cmd = "followOff" }); break;
                case Tab.Hunt: NavCommands.Send(new NavCmd { Cmd = "hunt", On = false }); break;
                default: NavCommands.Send(new NavCmd { Cmd = "stopNav" }); break;
            }
            _data.NavigationEnabled = false;
            _data.Mode = string.Empty;
        }
        else
        {
            switch (_tab)
            {
                case Tab.Route:
                    NavCommands.Send(new NavCmd { Cmd = "startRoute" });
                    _data.Mode = "route";
                    break;
                case Tab.Follow:
                {
                    string who = _who switch { Who.Leader => "leader", Who.Target => "target", _ => FollowTargetName() };
                    if (who.Length == 0) return;
                    NavCommands.Send(new NavCmd { Cmd = "follow", Text = who });
                    _data.Mode = "follow";
                    break;
                }
                case Tab.Patrol:
                    if (d.FollowOn) NavCommands.Send(new NavCmd { Cmd = "followOff" });
                    if (d.HuntOn) NavCommands.Send(new NavCmd { Cmd = "hunt", On = false });
                    NavCommands.Send(new NavCmd { Cmd = "dunPatrol" });
                    break;
                case Tab.Hunt:
                    NavCommands.Send(new NavCmd { Cmd = "hunt", On = true });
                    _data.Mode = "hunt";
                    break;
            }
        }
        _cardKey = 0;
        UiSources.Nav.RequestRefresh();
    }

    private static string EndWord(int routeType) => routeType switch { 1 => "Loop", 2 => "There and back", 3 => "Follow", _ => "Run once" };

    /// <summary>RynthAi's status line without its "Nav: " prefix.</summary>
    private static string StatusText(string line) => line.StartsWith("Nav: ", StringComparison.Ordinal) ? line[5..] : line;

    private static string Capital(string s) => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;

    /// <summary>The status card's title while the route walks to <paramref name="pt"/>.</summary>
    private static string Doing(NavPoint pt, int i) => pt.Type switch
    {
        "Recall" => $"Casting {(pt.Name.Length > 0 ? pt.Name : "a recall")} (step {i})",
        "Pause" => $"Waiting {pt.Seconds:0.#} s (step {i})",
        "Chat" => $"Typing step {i}'s chat command",
        "OpenVendor" => $"Opening {(pt.Name.Length > 0 ? pt.Name : "the vendor")} (step {i})",
        "PortalNPC" => $"Using {(pt.Name.Length > 0 ? pt.Name : "the portal")} (step {i})",
        "Npc" => $"Talking to {(pt.Name.Length > 0 ? pt.Name : "the NPC")} (step {i})",
        "Jump" => $"Jumping at step {i}",
        _ => $"Walking to step {i}",
    };

    // ═══════════════════════════════════════════════════════════════════════
    //  Route
    // ═══════════════════════════════════════════════════════════════════════

    private bool RouteTab(float w, Vector2 origin, Vector2 size)
    {
        bool typing = false;
        var dl = Gui.GetWindowDrawList();
        var d = _data;

        // Route file
        Vector2 p = Gui.GetCursorScreenPos();
        float fh = _rowH;
        if (Button("##navfile", "", p, new Vector2(w, fh), Text, BtnFill))
            RequestMenu(Menu.File, new Vector2(p.X, p.Y + fh + 2), new Vector2(0, 0), w);
        PhosphorIcons.DrawCentered(dl, ImGuiFonts.Get(UiFont.Ui14), _fh, RynthIcons.FolderOpen, new Vector2(p.X + 4, p.Y), new Vector2(_fh + 4, fh), Teal);
        float cw = Gui.CalcTextSize(_stepCount).X;
        dl.AddText(new Vector2(p.X + w - cw - _fh - 10, p.Y + (fh - _fh) * 0.5f), Mute, _stepCount);
        PhosphorIcons.DrawCentered(dl, ImGuiFonts.Get(UiFont.Ui11), RynthIcons.CaretDown, new Vector2(p.X + w - _fh - 6, p.Y), new Vector2(_fh, fh), Mute);
        dl.PushClipRect(new Vector2(p.X + _fh + 10, p.Y), new Vector2(p.X + w - cw - _fh - 16, p.Y + fh), true);
        dl.AddText(new Vector2(p.X + _fh + 12, p.Y + (fh - _fh) * 0.5f), Text, _fileLabel);
        dl.PopClipRect();
        Next(p, fh + _gap);

        // VirindiTank navs outside NavProfiles (RynthAi's StrayNavs): also in the file menu, but said here too.
        if (d.StrayNavCount > 0 && !string.IsNullOrEmpty(d.StrayNavText))
        {
            p = Gui.GetCursorScreenPos();
            string copyLabel = d.StrayNavCount == 1 ? "Copy it in" : $"Copy them in ({d.StrayNavCount})";
            float bw = ButtonWidth(copyLabel);
            dl.PushClipRect(p, new Vector2(p.X + w - bw - 6, p.Y + _btnH), true);
            dl.AddText(new Vector2(p.X, p.Y + (_btnH - _fh) * 0.5f), Amber, d.StrayNavText);
            dl.PopClipRect();
            Gui.SetCursorScreenPos(p);
            Gui.InvisibleButton("##straytip", new Vector2(w - bw - 6, _btnH));
            if (Gui.IsItemHovered()) SafeImGui.SetTooltip(d.StrayNavText);
            if (Button("##straynavs", copyLabel, new Vector2(p.X + w - bw, p.Y), new Vector2(bw, _btnH), Text, BtnFill))
                NavCommands.Send(new NavCmd { Cmd = "copyStrayNavs" });
            Next(p, _btnH + _gap);
        }

        // At the end of the route
        p = Gui.GetCursorScreenPos();
        string endLbl = "At the end";
        float ew = Gui.CalcTextSize(endLbl).X + 8;
        dl.AddText(new Vector2(p.X, p.Y + (_btnH - _fh) * 0.5f), Mute, endLbl);
        float segW = (w - ew - 4) / 3;
        int cur = d.RouteType switch { 1 => 1, 2 => 2, 3 => 3, _ => 0 };
        if (cur == 3)
        {
            dl.AddText(new Vector2(p.X + ew, p.Y + (_btnH - _fh) * 0.5f), Teal, "Follows a player (a follow nav)");
        }
        else
        {
            for (int i = 0; i < 3; i++)
            {
                Vector2 sp = new(p.X + ew + i * (segW + 2), p.Y);
                bool on = cur == i;
                string lbl = i switch { 1 => "Loop", 2 => "There and back", _ => "Run once" };
                string ic = i switch { 1 => RynthIcons.ArrowsClockwise, 2 => RynthIcons.ArrowUUpLeft, _ => RynthIcons.ArrowRight };
                if (IconLabelButton("##end" + i, ic, lbl, sp, new Vector2(segW, _btnH), on ? Text : Mute, on ? PickBg : BtnFill, on ? Teal : 0, on ? Teal : Mute))
                {
                    int rt = i switch { 1 => 1, 2 => 2, _ => 4 };
                    NavCommands.Send(new NavCmd { Cmd = "setRouteType", RouteType = rt });
                    _data.RouteType = rt;
                    _cardKey = 0;
                }
                if (Gui.IsItemHovered())
                    SafeImGui.SetTooltip(i switch
                    {
                        1 => "After the last step, goes back to the first and keeps going.",
                        2 => "Walks to the end, then back to the start, and again.",
                        _ => "Walks to the last step and stops.",
                    });
            }
        }
        Next(p, _btnH + _gap);

        // Steps header + Route tools
        p = Gui.GetCursorScreenPos();
        var bold = ImGuiFonts.Get(UiFont.UiBold11);
        dl.AddText(bold, bold.FontSize, new Vector2(p.X, p.Y + (_btnH - bold.FontSize) * 0.5f), Text, "Steps");
        float sw = bold.CalcTextSizeA(bold.FontSize, float.MaxValue, 0, "Steps").X;
        dl.AddText(new Vector2(p.X + sw + 6, p.Y + (_btnH - _fh) * 0.5f), Mute, _rows.Count.ToString(CultureInfo.InvariantCulture));
        string toolsLbl = "Route tools";
        float tw = ButtonWidth(toolsLbl) + _fh + 4;
        Vector2 tp = new(p.X + w - tw, p.Y);
        if (IconLabelButton("##tools", RynthIcons.DotsThree, toolsLbl, tp, new Vector2(tw, _btnH), Text, _menu == Menu.Tools ? PickBg : BtnFill,
                _menu == Menu.Tools ? Teal : 0, Text))
            ToggleMenu(Menu.Tools, new Vector2(p.X, p.Y + _btnH + 2), new Vector2(0, 0), w);
        Next(p, _btnH + 4);

        // Heights of what goes under the list
        float selH = SelectionBarHeight(w);
        float addH = AddBarHeight();
        float listH = Math.Max(_rowH * 2, Remaining(origin, size) - selH - addH - 4);
        Vector2 listTop = Gui.GetCursorScreenPos();

        Gui.PushStyleColor(ImGuiCol.ChildBg, PanelBg);
        Gui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 1));
        Gui.BeginChild("##nav_steps", new Vector2(w, listH));
        StepList(Gui.GetContentRegionAvail().X);
        if (!_typing && _multi.Count > 0 && Gui.IsKeyPressed(ImGuiKey.Delete, false)
            && (Gui.IsWindowHovered() || Gui.IsWindowFocused()))
            DeleteSelected();
        Gui.EndChild();
        Gui.PopStyleVar();
        Gui.PopStyleColor();
        Gui.SetCursorScreenPos(new Vector2(listTop.X, listTop.Y + listH + 4));

        if (selH > 0) typing |= SelectionBar(w);
        AddBar(w);
        return typing;
    }

    // ── Step list ────────────────────────────────────────────────────────

    private void StepList(float w)
    {
        var dl = Gui.GetWindowDrawList();
        int n = _data.Points.Count;
        if (n == 0)
        {
            Gui.Dummy(new Vector2(0, 6));
            Gui.Indent(8);
            Gui.PushTextWrapPos(Gui.GetCursorPosX() + w - 16);
            Label("No steps yet. Add a waypoint where you stand, or press Record and walk the route.", Mute);
            Gui.PopTextWrapPos();
            Gui.Unindent(8);
            return;
        }
        Vector2 clipMin = Gui.GetWindowPos(), clipMax = clipMin + Gui.GetWindowSize();
        float h = _rowH, aw = MathF.Round(_fh + 5), xw = MathF.Round(_fh + 7);
        var iconFont = ImGuiFonts.Get(UiFont.Ui14);
        var badgeFont = ImGuiFonts.Get(UiFont.NarrowBold11);
        float numW = Gui.CalcTextSize("000").X;
        for (int i = 0; i < n && i < _rows.Count; i++)
        {
            Vector2 p = Gui.GetCursorScreenPos();
            bool active = i == _data.ActiveNavIndex;
            if (active && _scrollToActive)
            {
                Gui.SetScrollHereY(0.35f);
                _scrollToActive = false;
            }
            if (i == _selected && _scrollToSelected)
            {
                if (p.Y < clipMin.Y || p.Y + h > clipMax.Y) Gui.SetScrollHereY(0.35f);
                _scrollToSelected = false;
            }
            if (p.Y + h < clipMin.Y || p.Y > clipMax.Y) { Gui.Dummy(new Vector2(w, h)); continue; }
            bool selected = _multi.Contains(i);
            Row r = _rows[i];
            Gui.PushID(i);
            dl.AddRectFilled(p, p + new Vector2(w, h), selected ? Selected : i % 2 == 0 ? PanelBg : RowAlt);
            if (active) dl.AddRectFilled(p, p + new Vector2(3, h), Teal);

            // ▲ ▼
            if (IconButton("##up", RynthIcons.CaretUp, new Vector2(p.X + 4, p.Y + 2), new Vector2(aw, h - 4), Mute, 0, i > 0, NoLine, UiFont.Ui11))
            { MoveOne(i, -1); Gui.PopID(); return; }
            if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Move up");
            if (IconButton("##dn", RynthIcons.CaretDown, new Vector2(p.X + 4 + aw, p.Y + 2), new Vector2(aw, h - 4), Mute, 0, i < n - 1, NoLine, UiFont.Ui11))
            { MoveOne(i, +1); Gui.PopID(); return; }
            if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Move down");

            // The step (click selects, double-click: go here next, right-click: the row menu)
            float mx = p.X + 6 + aw * 2, mw = w - (mx - p.X) - xw - 6;
            Gui.SetCursorScreenPos(new Vector2(mx, p.Y));
            if (Gui.InvisibleButton("##row", new Vector2(mw, h))) ClickRow(i);
            if (Gui.IsItemHovered() && Gui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) SetActive(i);
            if (Gui.IsItemClicked(ImGuiMouseButton.Right))
            {
                if (!selected) { SelectOnly(i); Pick(); }
                _picker.Open(Gui.GetIO().MousePos, RowMenu, -1, RowMenuPick, width: 150);
            }
            float ty = p.Y + (h - _fh) * 0.5f;
            float nx = mx + numW - Gui.CalcTextSize(r.Num).X;
            dl.AddText(new Vector2(nx, ty), active ? Teal : Mute, r.Num);
            float ix = mx + numW + 4;
            PhosphorIcons.DrawCentered(dl, iconFont, _fh, r.Icon, new Vector2(ix, p.Y), new Vector2(_fh + 2, h), r.IconColor);
            float lx = ix + _fh + 6;
            float right = mx + mw - 4;
            if (active)
            {
                Vector2 bs = badgeFont.CalcTextSizeA(badgeFont.FontSize, float.MaxValue, 0, "NEXT");
                float bx = right - bs.X - 8, bh = bs.Y + 3;
                dl.AddRectFilled(new Vector2(bx, p.Y + (h - bh) * 0.5f), new Vector2(right, p.Y + (h + bh) * 0.5f), Alpha(Teal, 0.18f), 3);
                dl.AddText(badgeFont, badgeFont.FontSize, new Vector2(bx + 4, p.Y + (h - bs.Y) * 0.5f), Teal, "NEXT");
                right = bx - 6;
            }
            if (r.Dist.Length > 0)
            {
                float dw = Gui.CalcTextSize(r.Dist).X;
                dl.AddText(new Vector2(right - dw, ty), Mute, r.Dist);
                right -= dw + 8;
            }
            dl.PushClipRect(new Vector2(lx, p.Y), new Vector2(Math.Max(lx, right), p.Y + h), true);
            dl.AddText(new Vector2(lx, ty), active ? Teal : Text, r.Label);
            if (r.Detail.Length > 0)
                dl.AddText(new Vector2(lx + Gui.CalcTextSize(r.Label).X + 6, ty), Mute, r.Detail);
            dl.PopClipRect();

            // ✕
            if (IconButton("##del", RynthIcons.X, new Vector2(p.X + w - xw - 3, p.Y + 3), new Vector2(xw, h - 6), Mute, 0, true, NoLine, UiFont.Ui11))
            {
                NavCommands.Send(new NavCmd { Cmd = "deletePoint", Index = i });
                RemoveLocal(new HashSet<int> { i });
                Gui.PopID();
                return;
            }
            if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Delete this step (Undo puts it back)");
            Gui.PopID();
            Gui.SetCursorScreenPos(new Vector2(p.X, p.Y + h));
            Gui.Dummy(new Vector2(w, 0));
        }
    }

    // ── The bar a selected step gets ─────────────────────────────────────

    private bool HasSelection => _selected >= 0 && _selected < _data.Points.Count;

    private float SelectionBarHeight(float w)
    {
        if (!HasSelection) return 0;
        float h = 8 + _btnH + 6 + _btnH + 8;   // header + actions
        if (_multi.Count <= 1)
        {
            string t = _data.Points[_selected].Type;
            if (t == "Chat") h += _fh + 4 + _btnH + 6;
            else if (t == "Jump") h += (_btnH + 4) * 3 + 2;
        }
        return h + _gap;
    }

    private bool SelectionBar(float w)
    {
        // The list above may have just deleted the selected step (its ✕): no bar this frame.
        if (!HasSelection || _selected >= _rows.Count) return false;
        bool typing = false;
        var dl = Gui.GetWindowDrawList();
        Vector2 top = Gui.GetCursorScreenPos();
        float h = SelectionBarHeight(w) - _gap;
        dl.AddRectFilled(top, top + new Vector2(w, h), BoxOr(CardBg), 5);
        dl.AddRect(top, top + new Vector2(w, h), Alpha(Teal, 0.45f), 5);
        float x = top.X + 8, iw = w - 16;
        Gui.SetCursorScreenPos(new Vector2(x, top.Y + 8));
        bool many = _multi.Count > 1;
        NavPoint pt = _data.Points[_selected];
        Row r = _rows[_selected];

        // Header: Step N · label  detail          ✕ (clear the selection)
        Vector2 p = Gui.GetCursorScreenPos();
        var bold = ImGuiFonts.Get(UiFont.UiBold11);
        string head = many ? $"{_multi.Count} steps selected" : $"Step {_selected} · {r.Label}";
        float hx = p.X;
        dl.PushClipRect(p, new Vector2(p.X + iw - _btnH - 4, p.Y + _btnH), true);
        dl.AddText(bold, bold.FontSize, new Vector2(hx, p.Y + (_btnH - bold.FontSize) * 0.5f), Text, head);
        if (!many && r.Detail.Length > 0)
            dl.AddText(new Vector2(hx + bold.CalcTextSizeA(bold.FontSize, float.MaxValue, 0, head).X + 8, p.Y + (_btnH - _fh) * 0.5f), Mute, r.Detail);
        dl.PopClipRect();
        if (IconButton("##selx", RynthIcons.X, new Vector2(p.X + iw - _btnH, p.Y), new Vector2(_btnH, _btnH), Mute, BtnFill, font: UiFont.Ui11))
            ClearSelection();
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Clear the selection");
        Next(p, _btnH + 6);

        if (!many && pt.Type == "Chat") typing |= ChatEditor(x, iw, pt);
        else if (!many && pt.Type == "Jump") typing |= JumpEditor(x, iw, pt);

        // Actions: ↑ ↓ ⧉ 🗑          Go here next   Move to me
        p = At(x);
        float b = _btnH + 4;
        int lo = _multi.Count > 0 ? _multi.Min() : _selected, hi = _multi.Count > 0 ? _multi.Max() : _selected;
        if (IconButton("##sup", RynthIcons.ArrowUp, p, new Vector2(b, _btnH), Text, BtnFill, lo > 0)) MoveSelected(-1);
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Move up");
        if (IconButton("##sdn", RynthIcons.ArrowDown, new Vector2(p.X + b + 3, p.Y), new Vector2(b, _btnH), Text, BtnFill, hi < _data.Points.Count - 1)) MoveSelected(+1);
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Move down");
        if (IconButton("##sdup", RynthIcons.Copy, new Vector2(p.X + (b + 3) * 2, p.Y), new Vector2(b, _btnH), Text, BtnFill)) DuplicateSelected();
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Duplicate");
        if (IconButton("##sdel", RynthIcons.Trash, new Vector2(p.X + (b + 3) * 3, p.Y), new Vector2(b, _btnH), Text, BtnFill)) DeleteSelected();
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Delete (Del)");
        string meLbl = "Move to me", nextLbl = "Go here next";
        float meW = ButtonWidth(meLbl) + _fh + 4, nextW = ButtonWidth(nextLbl) + _fh + 4;
        float rx = p.X + iw - meW;
        if (IconLabelButton("##tome", RynthIcons.Crosshair, meLbl, new Vector2(rx, p.Y), new Vector2(meW, _btnH), Text, BtnFill, 0, Teal, !many))
            NavCommands.Send(new NavCmd { Cmd = "movePointHere", Index = _selected });
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) SafeImGui.SetTooltip("Moves this step to where you stand");
        if (IconLabelButton("##gonext", RynthIcons.Target, nextLbl, new Vector2(rx - nextW - 3, p.Y), new Vector2(nextW, _btnH), Text, BtnFill, 0, Teal, !many))
            SetActive(_selected);
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) SafeImGui.SetTooltip("Nav walks to this step next");
        Next(new Vector2(top.X, top.Y), h + _gap);
        return typing;
    }

    private static uint BoxOr(uint fallback) => RynthTheme.BoxBg != 0 ? RynthTheme.BoxBg : fallback;

    /// <summary>A chat step's command: ✓ saves it, ✗ puts it back as it was.</summary>
    private bool ChatEditor(float x, float iw, NavPoint pt)
    {
        if (_chatLoadedFor != _selected)
        {
            SetText(_chat, pt.Text);
            _chatOriginal = pt.Text;
            _chatLoadedFor = _selected;
        }
        Vector2 p = At(x);
        Gui.GetWindowDrawList().AddText(p, Mute, "Chat command, typed when the route gets here");
        Next(p, _fh + 4);
        p = At(x);
        float bw = _btnH + 4;
        bool enter = TextBox("##chat_edit", _chat, p, iw - bw * 2 - 6, "/ub usei Healing Kit", out bool active, ImGuiInputTextFlags.EnterReturnsTrue, _btnH);
        string text = Utf8(_chat).Trim();
        bool changed = text.Length > 0 && text != _chatOriginal;
        if (IconButton("##chat_ok", RynthIcons.Check, new Vector2(p.X + iw - bw * 2 - 3, p.Y), new Vector2(bw, _btnH), Green, BtnFill, changed) || (enter && changed))
        {
            NavCommands.Send(new NavCmd { Cmd = "editChat", Index = _selected, Text = text });
            pt.Text = text;
            pt.Desc = "[Chat] " + text;
            _chatOriginal = text;
            RebuildRows();
        }
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) SafeImGui.SetTooltip("Save the command (Enter)");
        if (IconButton("##chat_undo", RynthIcons.X, new Vector2(p.X + iw - bw, p.Y), new Vector2(bw, _btnH), Text, BtnFill, Utf8(_chat) != _chatOriginal))
            SetText(_chat, _chatOriginal);
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) SafeImGui.SetTooltip("Keep the command as it was");
        Next(p, _btnH + 6);
        return active;
    }

    /// <summary>A jump step's facing (a box and N / E / S / W / Mine) and power (a box and Hop / Long / Full).</summary>
    private bool JumpEditor(float x, float iw, NavPoint pt)
    {
        bool typing = false;
        var dl = Gui.GetWindowDrawList();
        // The boxes take the step's values when it is selected, and when they change while not being typed in.
        if (_jumpLoadedFor != _selected || (!_jumpTyping && (_jumpShownHeading != pt.Heading || _jumpShownMs != pt.Ms)))
        {
            WriteUtf8(_jumpDeg, pt.Heading.ToString("0", CultureInfo.InvariantCulture));
            WriteUtf8(_jumpPct, (pt.Ms / 10.0).ToString("0", CultureInfo.InvariantCulture));
            _jumpShownHeading = pt.Heading;
            _jumpShownMs = pt.Ms;
            _jumpLoadedFor = _selected;
        }
        float lw = Math.Max(Gui.CalcTextSize("Facing").X, Gui.CalcTextSize("Power").X) + 8;
        float boxW = Gui.CalcTextSize("0000").X + 10;
        float small = MathF.Round(_fh * 2.2f);

        // Facing
        Vector2 p = At(x);
        dl.AddText(new Vector2(p.X, p.Y + (_btnH - _fh) * 0.5f), Mute, "Facing");
        bool enter = TextBox("##jump_deg", _jumpDeg, new Vector2(p.X + lw, p.Y), boxW, "", out bool degActive,
            ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.EnterReturnsTrue, _btnH);
        if (enter || Gui.IsItemDeactivatedAfterEdit())
        {
            if (double.TryParse(Utf8(_jumpDeg), NumberStyles.Float, CultureInfo.InvariantCulture, out double deg)) SetJump(pt, heading: deg);
            else WriteUtf8(_jumpDeg, pt.Heading.ToString("0", CultureInfo.InvariantCulture));
        }
        string compass = "° " + Compass(pt.Heading);
        dl.AddText(new Vector2(p.X + lw + boxW + 4, p.Y + (_btnH - _fh) * 0.5f), Mute, compass);
        float bx = p.X + lw + boxW + 4 + Gui.CalcTextSize("° NW").X + 8;
        (string L, double D)[] faces = { ("N", 0), ("E", 90), ("S", 180), ("W", 270) };
        float fw = Math.Max(small * 0.75f, (p.X + iw - bx - small * 1.6f - 3 * 4) / 4);
        for (int i = 0; i < faces.Length; i++)
        {
            bool on = Math.Abs(((pt.Heading - faces[i].D) % 360 + 360) % 360) < 0.5;
            if (Button("##face" + i, faces[i].L, new Vector2(bx + i * (fw + 3), p.Y), new Vector2(fw, _btnH), on ? Text : Mute, on ? PickBg : BtnFill, border: on ? Teal : 0))
                SetJump(pt, heading: faces[i].D);
        }
        float mineX = bx + 4 * (fw + 3);
        if (Button("##face_me", "Mine", new Vector2(mineX, p.Y), new Vector2(p.X + iw - mineX, _btnH), Mute, BtnFill))
        {
            NavCommands.Send(new NavCmd { Cmd = "setJump", Index = _selected, Text = "face", Shift = pt.Shift });
            UiSources.Nav.RequestRefresh();
        }
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("The way you face now");
        Next(p, _btnH + 4);

        // Power
        p = At(x);
        dl.AddText(new Vector2(p.X, p.Y + (_btnH - _fh) * 0.5f), Mute, "Power");
        bool enter2 = TextBox("##jump_pct", _jumpPct, new Vector2(p.X + lw, p.Y), boxW, "", out bool pctActive,
            ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.EnterReturnsTrue, _btnH);
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("How hard it jumps, 0 to 100%. More jumps higher and farther.");
        if (enter2 || Gui.IsItemDeactivatedAfterEdit())
        {
            if (double.TryParse(Utf8(_jumpPct), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct)) SetJump(pt, ms: Math.Clamp(pct, 0, 100) * 10);
            else WriteUtf8(_jumpPct, (pt.Ms / 10.0).ToString("0", CultureInfo.InvariantCulture));
        }
        dl.AddText(new Vector2(p.X + lw + boxW + 4, p.Y + (_btnH - _fh) * 0.5f), Mute, "%");
        float px = p.X + lw + boxW + 4 + Gui.CalcTextSize("%").X + 8;
        (string L, double Ms, string Tip)[] powers = { ("Hop", 300, "30%: a hop"), ("Long", 600, "60%: over a gap"), ("Full", 1000, "100%: as far as it goes") };
        float pw = (p.X + iw - px - 2 * 3) / 3;
        for (int i = 0; i < powers.Length; i++)
        {
            bool on = Math.Abs(pt.Ms - powers[i].Ms) < 0.5;
            if (Button("##pow" + i, powers[i].L, new Vector2(px + i * (pw + 3), p.Y), new Vector2(pw, _btnH), on ? Text : Mute, on ? PickBg : BtnFill, border: on ? Teal : 0))
                SetJump(pt, ms: powers[i].Ms);
            if (Gui.IsItemHovered()) SafeImGui.SetTooltip(powers[i].Tip);
        }
        Next(p, _btnH + 4);

        // Walking jump | Try it
        p = At(x);
        if (Toggle("##jump_walk", "Walking jump (Shift)", pt.Shift, p, iw * 0.62f,
                "A walking jump, with Shift held: shorter and lower"))
        {
            pt.Shift = !pt.Shift;
            SetJump(pt);
        }
        string tryLbl = "Try it";
        float tryW = ButtonWidth(tryLbl) + 8;
        if (Button("##jump_try", tryLbl, new Vector2(p.X + iw - tryW, p.Y), new Vector2(tryW, _btnH), Text, BtnFill))
            NavCommands.Send(new NavCmd { Cmd = "tryJump", Heading = pt.Heading, Ms = pt.Ms, Shift = pt.Shift });
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Jumps where you stand now with these values, so you can test them");
        Next(p, _btnH + 6);

        _jumpTyping = degActive || pctActive;
        typing |= _jumpTyping;
        return typing;
    }

    private bool _jumpTyping;
    private double _jumpShownHeading = double.NaN, _jumpShownMs = double.NaN;

    private void SetJump(NavPoint pt, double heading = -1, double ms = -1)
    {
        if (heading >= 0) pt.Heading = ((heading % 360) + 360) % 360;
        if (ms >= 0) pt.Ms = Math.Clamp(Math.Round(ms), 0, 1000);
        NavCommands.Send(new NavCmd { Cmd = "setJump", Index = _selected, Heading = heading >= 0 ? pt.Heading : -1, Ms = ms >= 0 ? pt.Ms : -1, Shift = pt.Shift });
        RebuildRows();
    }

    private static string Compass(double deg)
    {
        string[] names = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
        int i = (int)Math.Round((((deg % 360) + 360) % 360) / 45.0) % 8;
        return names[i];
    }

    // ── Add bar ──────────────────────────────────────────────────────────

    private float TileH => MathF.Round(_fh * 2 + 12);

    private float AddBarHeight() => _btnH + 6 + 4 + TileH + 4 + _fh + 4;

    private void AddBar(float w)
    {
        var dl = Gui.GetWindowDrawList();
        var d = _data;
        Vector2 p = Gui.GetCursorScreenPos();
        float anchorY = p.Y - 2;

        // Add waypoint here | Record
        string recLbl = d.IsRecording ? "Recording" : "Record";
        float recW = ButtonWidth("Recording") + _fh + 4;
        float bh = _btnH + 6;
        if (IconLabelButton("##addhere", RynthIcons.Plus, "Add waypoint here", p, new Vector2(w - recW - 4, bh), Text, AccentFillOr(PickBg), Teal, Text))
            Add(new NavCmd { Cmd = "addWaypoint" });
        if (Button("##rec", "", new Vector2(p.X + w - recW, p.Y), new Vector2(recW, bh), Text, d.IsRecording ? Alpha(RecRed, 0.25f) : BtnFill, border: d.IsRecording ? RecRed : 0))
        {
            bool on = !d.IsRecording;
            NavCommands.Send(new NavCmd { Cmd = "setRecording", On = on });
            _data.IsRecording = on;
        }
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Adds a step every few yards as you walk, and one at each portal (/ra navrec on|off)");
        {
            float lw = Gui.CalcTextSize(recLbl).X;
            float lx = p.X + w - recW + (recW - lw - 12) * 0.5f;
            dl.AddCircleFilled(new Vector2(lx + 4, p.Y + bh * 0.5f), 4, d.IsRecording ? RecRed : Mute);
            dl.AddText(new Vector2(lx + 12, p.Y + (bh - _fh) * 0.5f), d.IsRecording ? Text : Text, recLbl);
        }
        Next(p, bh + 4);

        // Portal  Recall  Wait  Chat  Jump  Vendor  NPC  More
        p = Gui.GetCursorScreenPos();
        float th = TileH;
        (string Label, string Icon, string Tip)[] tiles =
        {
            ("Portal", RynthIcons.Spiral, "Use a portal. Select the portal in the game first."),
            ("Recall", RynthIcons.MagicWand, "Cast a recall: pick the spell."),
            ("Wait", RynthIcons.Hourglass, "Wait a few seconds: pick how long."),
            ("Chat", RynthIcons.ChatCircleText, "A chat command, typed when the route gets here."),
            ("Jump", RynthIcons.ArrowCircleUp, "Jump from here, facing the way you face now (30% power; select the step to change it)."),
            ("Vendor", RynthIcons.Storefront, "Open a vendor. Select the vendor in the game first."),
            ("NPC", RynthIcons.User, "Talk to an NPC. Select the NPC in the game first."),
            ("More", RynthIcons.DotsThree, "A waypoint at your target, one fitted into the route, and where new steps go."),
        };
        float tw = (w - (tiles.Length - 1) * 3) / tiles.Length;
        var iconFont = ImGuiFonts.Get(UiFont.Ui14);
        Vector2 menuAt = new(p.X, anchorY);
        for (int i = 0; i < tiles.Length; i++)
        {
            Vector2 tp = new(p.X + i * (tw + 3), p.Y);
            Menu tileMenu = i switch { 2 => Menu.Wait, 3 => Menu.Chat, 7 => Menu.More, _ => Menu.None };
            bool open = tileMenu != Menu.None && _menu == tileMenu;
            if (Button("##tile" + i, "", tp, new Vector2(tw, th), Text, open ? PickBg : TileBg, border: open ? Teal : TileLine))
            {
                switch (i)
                {
                    case 0: Add(new NavCmd { Cmd = "addPortal" }); break;
                    case 1:
                        _picker.Open(new Vector2(tp.X, tp.Y - Math.Min(NavCommands.RecallIds.Length * 21 + 32, 372)), NavCommands.RecallLabels, -1, k =>
                            Add(new NavCmd { Cmd = "addRecall", SpellId = NavCommands.RecallIds[k] }), width: Math.Min(w, 300));
                        break;
                    case 4: Add(new NavCmd { Cmd = "addJump" }); break;
                    case 5: Add(new NavCmd { Cmd = "addVendor" }); break;
                    case 6: Add(new NavCmd { Cmd = "addNpc" }); break;
                    default: ToggleMenu(tileMenu, menuAt, new Vector2(0, 1), w); break;
                }
            }
            if (Gui.IsItemHovered()) SafeImGui.SetTooltip(tiles[i].Tip);
            PhosphorIcons.DrawCentered(dl, iconFont, _fh + 2, tiles[i].Icon, new Vector2(tp.X, tp.Y + 4), new Vector2(tw, _fh + 2), Teal);
            float lw = Gui.CalcTextSize(tiles[i].Label).X;
            dl.PushClipRect(tp, tp + new Vector2(tw, th), true);
            dl.AddText(new Vector2(tp.X + (tw - lw) * 0.5f, tp.Y + th - _fh - 5), Text, tiles[i].Label);
            dl.PopClipRect();
        }
        Next(p, th + 4);

        // Hint / last edit, and Undo after a delete
        p = Gui.GetCursorScreenPos();
        string hint = d.EditStatus.Length > 0 ? d.EditStatus : PlaceHint();
        bool undo = d.UndoCount > 0 && d.EditStatus.Length > 0 && (d.EditStatus.StartsWith("Deleted", StringComparison.Ordinal) || d.EditStatus.StartsWith("Cleared", StringComparison.Ordinal));
        float uw = undo ? ButtonWidth("Undo") : 0;
        dl.PushClipRect(p, new Vector2(p.X + w - uw - 4, p.Y + _fh + 2), true);
        dl.AddText(p, d.EditStatus.Length > 0 ? Amber : Mute, hint);
        dl.PopClipRect();
        if (undo)
        {
            Gui.SetCursorScreenPos(new Vector2(p.X + w - uw, p.Y - 2));
            if (Gui.InvisibleButton("##undo", new Vector2(uw, _fh + 4)))
            {
                NavCommands.Send(new NavCmd { Cmd = "undoDelete" });
                UiSources.Nav.RequestRefresh();
            }
            bool hot = Gui.IsItemHovered();
            dl.AddText(new Vector2(p.X + w - uw + 8, p.Y), hot ? Lighten(Teal) : Teal, "Undo");
        }
        Next(p, _fh + 4);
    }

    private static uint AccentFillOr(uint fallback) => RynthTheme.AccentFill != 0 ? RynthTheme.AccentFill : fallback;

    private string PlaceHint()
    {
        if (!HasSelection || _multi.Count > 1) return "New steps go at the end. Click a step to add after it, right-click it to insert above / below.";
        return _place switch
        {
            Place.Before => $"New steps go before step {_selected}.",
            Place.End => "New steps go at the end.",
            _ => $"New steps go after step {_selected}.",
        };
    }

    /// <summary>(AddMode, InsertAt) for where new steps go: after (2) or before (1) the selected step, else at the end (0).</summary>
    private (int Mode, int At) Where()
    {
        if (!HasSelection || _multi.Count > 1 || _place == Place.End) return (0, -1);
        return (_place == Place.Before ? 1 : 2, _selected);
    }

    private void Add(NavCmd cmd)
    {
        var (mode, at) = Where();
        cmd.AddMode = mode;
        cmd.InsertAt = at;
        cmd.UseEditSelection = true;   // the map may have added a step since the last snapshot
        NavCommands.Send(cmd);
        if (mode != 0)
        {
            _pendingBump = true;
            _countBeforeAdd = _data.Points.Count;
        }
        UiSources.Nav.RequestRefresh();
    }

    /// <summary>
    /// A waypoint where the player stands, just above (before) or below (after) step <paramref name="row"/>: the
    /// plugin's addWaypoint with AddMode 1 / 2, saved like every other add. The row stays selected after "above"
    /// (it moves down one); after "below" the new point is selected, so the next insert goes after it.
    /// </summary>
    private void InsertPointAt(int row, bool above)
    {
        if (row < 0 || row >= _data.Points.Count) return;
        SelectOnly(row);
        Pick();
        NavCommands.Send(new NavCmd { Cmd = "addWaypoint", AddMode = above ? 1 : 2, InsertAt = row });
        _pendingBump = true;
        _countBeforeAdd = _data.Points.Count;
        UiSources.Nav.RequestRefresh();
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Follow
    // ═══════════════════════════════════════════════════════════════════════

    private bool FollowTab(float w)
    {
        bool typing = false;
        var d = _data;
        Section("Who to follow");
        float rh = MathF.Round(_fh * 2 + 14);

        string leaderSub = d.LeaderName.Length > 0
            ? $"{d.LeaderName} leads your fellowship" + (d.LeaderDist >= 0 ? $" · {d.LeaderDist:0} yd" : "")
            : "You're not in a fellowship, or you lead it";
        if (Radio("##who_leader", "My fellowship leader", leaderSub, _who == Who.Leader, w, rh)) PickWho(Who.Leader);

        string nameSub = d.FollowOn && d.FollowWho == 2 && d.FollowName.Length > 0
            ? "Following by name: " + d.FollowName : "Type a name, or pick from who is around";
        if (Radio("##who_name", "Someone nearby, by name", nameSub, _who == Who.Name, w, rh)) PickWho(Who.Name);
        if (_who == Who.Name) typing |= NamePicker(w);

        string selSub = d.SelectedName.Length > 0
            ? $"Selected in the game now: {d.SelectedName}" + (d.SelectedDist >= 0 ? $" · {d.SelectedDist:0} yd" : "")
            : "Select a player in the game first";
        if (Radio("##who_target", "Whoever I have selected", selSub, _who == Who.Target, w, rh)) PickWho(Who.Target);

        Gui.Dummy(new Vector2(0, _gap));
        Section("How close");
        typing |= ReachRow(w, "Stay within");
        Gui.PushTextWrapPos(Gui.GetCursorPosX() + w);
        Label("Follow stops this close to who it follows. The same distance is the waypoint reach for routes.", Mute);
        Gui.PopTextWrapPos();
        return typing;
    }

    private void PickWho(Who who)
    {
        _who = who;
        _whoPicked = true;
        _cardKey = 0;
    }

    private bool NamePicker(float w)
    {
        var dl = Gui.GetWindowDrawList();
        Vector2 p = Gui.GetCursorScreenPos();
        float ix = p.X + 14, iw = w - 14;
        TextBox("##follow_name", _followName, new Vector2(ix, p.Y), iw, "Type a name, or pick below", out bool active, ImGuiInputTextFlags.None, _btnH);
        Next(p, _btnH + 3);
        string typed = Utf8(_followName).Trim();
        var near = _data.Nearby;
        if (near.Count == 0)
        {
            p = Gui.GetCursorScreenPos();
            dl.AddText(new Vector2(ix, p.Y), Mute, "No one else is near you.");
            Next(p, _fh + 4);
            return active;
        }
        float h = _rowH - 2;
        for (int i = 0; i < near.Count; i++)
        {
            var n = near[i];
            if (typed.Length > 0 && n.Name.IndexOf(typed, StringComparison.OrdinalIgnoreCase) < 0 && !typed.Equals(n.Name, StringComparison.OrdinalIgnoreCase)) continue;
            p = Gui.GetCursorScreenPos();
            bool chosen = typed.Equals(n.Name, StringComparison.OrdinalIgnoreCase);
            Gui.PushID(i);
            if (Button("##near", "", new Vector2(ix, p.Y), new Vector2(iw, h), Text, chosen ? PickBg : BtnFill, border: chosen ? Teal : 0))
            {
                WriteUtf8(_followName, n.Name);
                _cardKey = 0;
            }
            Gui.PopID();
            if (chosen) PhosphorIcons.DrawCentered(dl, ImGuiFonts.Get(UiFont.Ui11), RynthIcons.Check, new Vector2(ix + 4, p.Y), new Vector2(_fh, h), Teal);
            dl.AddText(new Vector2(ix + _fh + 8, p.Y + (h - _fh) * 0.5f), Text, n.Name);
            string dist = n.Dist >= 0 ? $"{n.Dist:0} yd" : "";
            float dw = Gui.CalcTextSize(dist).X;
            dl.AddText(new Vector2(ix + iw - dw - 8, p.Y + (h - _fh) * 0.5f), Mute, dist);
            if (n.Tag.Length > 0)
            {
                float tgw = Gui.CalcTextSize(n.Tag).X;
                dl.AddText(new Vector2(ix + iw - dw - tgw - 20, p.Y + (h - _fh) * 0.5f), Teal, n.Tag);
            }
            Next(p, h + 2);
        }
        Gui.Dummy(new Vector2(0, 2));
        return active;
    }

    /// <summary>Who the Follow tab's Start would follow ("" when no one yet).</summary>
    private string FollowTargetName() => _who switch
    {
        Who.Leader => _data.LeaderName,
        Who.Target => _data.SelectedName,
        _ => Utf8(_followName).Trim(),
    };

    private double NearbyDist(string name)
    {
        foreach (var n in _data.Nearby)
            if (n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return n.Dist;
        return -1;
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Patrol / Hunt
    // ═══════════════════════════════════════════════════════════════════════

    private void PatrolTab(float w)
    {
        Wrapped("Builds a route through this dungeon and walks it, fighting on the way. No nav file needed.", w);
        if (_settings == null) return;
        var s = _settings;
        Gui.Dummy(new Vector2(0, 2));
        Section("What to cover");
        int cov = Math.Clamp(s.DunPatrolCoverage, 0, 3);
        int pick = CardGrid("cov", Coverages, CoverageSubs, cov, w, 1);
        if (pick >= 0 && pick != cov) { s.DunPatrolCoverage = pick; SaveSettings(); }

        Gui.Dummy(new Vector2(0, _gap));
        Section("Options");
        int dd = Stepper("##dead", "Skip dead ends up to", $"{s.DunPatrolSkipDeadEnds} cells", w);
        if (dd != 0) { s.DunPatrolSkipDeadEnds = Math.Clamp(s.DunPatrolSkipDeadEnds + dd, 0, 40); SaveSettings(); }
        int dw = Stepper("##walls", "Keep away from walls", $"{s.DunPatrolWallDistance:0.0} m", w);
        if (dw != 0) { s.DunPatrolWallDistance = MathF.Round(Math.Clamp(s.DunPatrolWallDistance + dw * 0.1f, 0, 4) * 10) / 10; SaveSettings(); }
        Vector2 p = Gui.GetCursorScreenPos();
        if (Toggle("##floors", "Keep off lava and acid floors", s.DunPatrolAvoidFloors, p, w, "Lava and acid floor cells stay out of the patrol"))
        { s.DunPatrolAvoidFloors = !s.DunPatrolAvoidFloors; SaveSettings(); }
        Next(p, _btnH + 4);
        p = Gui.GetCursorScreenPos();
        if (Toggle("##patlogin", "Patrol when I log in here", s.PatrolOnLogin, p, w, "Starts the dungeon patrol when RynthAi loads. One or the other with Hunt On Login."))
        {
            s.PatrolOnLogin = !s.PatrolOnLogin;
            if (s.PatrolOnLogin && s.HuntOnLogin == true) s.HuntOnLogin = false;
            SaveSettings();
        }
        Next(p, _btnH + 4);
        Gui.PushTextWrapPos(Gui.GetCursorPosX() + w);
        Label("The rest is in Settings > Navigation.", Mute);
        Gui.PopTextWrapPos();
    }

    private void HuntTab(float w)
    {
        Wrapped("Walks from one monster to the next outdoors, around buildings, trees and rocks, and fights each one. No route needed. In a dungeon it hunts room by room.", w);
        if (_settings == null) return;
        var s = _settings;
        Gui.Dummy(new Vector2(0, 2));
        if (s.OutdoorHuntPick is int hp)
        {
            Section("Which monster next");
            int pick = CardGrid("hpick", HuntPicks, HuntPickSubs, Math.Clamp(hp, 0, 2), w, 1);
            if (pick >= 0 && pick != hp) { s.OutdoorHuntPick = pick; SaveSettings(); }
            Gui.Dummy(new Vector2(0, _gap));
        }
        if (s.OutdoorHuntRange is float range && s.OutdoorHuntRadius is float radius)
        {
            Section("How far");
            int dr = Stepper("##hrange", "Look for monsters within", $"{range:0} yd", w);
            if (dr != 0) { s.OutdoorHuntRange = Math.Clamp(range + dr * 10, 10, 2000); SaveSettings(); }
            int dz = Stepper("##hradius", "Stay near where I started", radius > 0 ? $"{radius:0} yd" : "Anywhere", w);
            if (dz != 0) { s.OutdoorHuntRadius = Math.Clamp(radius + dz * 10, 0, 2000); SaveSettings(); }
            Gui.PushTextWrapPos(Gui.GetCursorPosX() + w);
            Label("192 yd is about the radar's range. A script can also fence the hunt to a circle (/ra hunt fence).", Mute);
            Gui.PopTextWrapPos();
            Gui.Dummy(new Vector2(0, _gap));
        }
        Section("Options");
        Vector2 p = Gui.GetCursorScreenPos();
        if (Toggle("##hdeath", "Keep hunting after I die", _data.HuntKeepAfterDeath, p, w, "After a death and the walk back, the hunt starts again (/ra hunt death)"))
        {
            bool on = !_data.HuntKeepAfterDeath;
            NavCommands.Send(new NavCmd { Cmd = "huntDeath", On = on });
            _data.HuntKeepAfterDeath = on;
        }
        Next(p, _btnH + 4);
        if (s.HuntOnLogin.HasValue)
        {
            p = Gui.GetCursorScreenPos();
            if (Toggle("##hlogin", "Hunt when I log in here", s.HuntOnLogin == true, p, w, "Starts the hunt from where you are once you're in the world. One or the other with Patrol On Login."))
            {
                bool on = s.HuntOnLogin != true;
                s.HuntOnLogin = on;
                if (on) s.PatrolOnLogin = false;
                SaveSettings();
            }
            Next(p, _btnH + 4);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Menus
    // ═══════════════════════════════════════════════════════════════════════

    private static string MenuId(Menu m) => m switch
    {
        Menu.File => "##nav_m_file", Menu.Tools => "##nav_m_tools", Menu.Wait => "##nav_m_wait", Menu.Chat => "##nav_m_chat", _ => "##nav_m_more",
    };

    private void RequestMenu(Menu m, Vector2 at, Vector2 pivot, float w)
    {
        _menuRequest = m;
        _menuAt = at;
        _menuPivot = pivot;
        _menuW = w;
    }

    private Menu _lastClosed = Menu.None;
    private double _lastClosedAt;

    private void ToggleMenu(Menu m, Vector2 at, Vector2 pivot, float w)
    {
        if (_menu == m) { _menuRequest = Menu.None; _closeRequest = true; return; }
        if (_lastClosed == m && Gui.GetTime() - _lastClosedAt < 0.35) { _lastClosed = Menu.None; return; }
        RequestMenu(m, at, pivot, w);
    }

    private bool _closeRequest;

    private void CloseMenus()
    {
        _closeRequest = _menu != Menu.None;
        _menuRequest = Menu.None;
    }

    /// <summary>The open menu, drawn after the body (outside the step list). Returns true while typing in it.</summary>
    private bool DrawMenus(float w)
    {
        if (_menuRequest != Menu.None)
        {
            _menu = _menuRequest;
            _menuRequest = Menu.None;
            _menuFocus = true;
            _clearAsk = false;
            _saveAsOpen = false;
            if (_menu == Menu.Chat) Array.Clear(_newChat);
            if (_menu == Menu.File)
            {
                Array.Clear(_fileFilter);
                _fileHighlight = Array.IndexOf(_navFiles, _data.ActiveNavName);   // starts on the loaded nav
                _fileHighlightFor = string.Empty;
                _fileScroll = _fileHighlight >= 0;
            }
            Gui.OpenPopup(MenuId(_menu));
        }
        if (_menu == Menu.None) return false;
        string id = MenuId(_menu);
        Gui.SetNextWindowPos(_menuAt, ImGuiCond.Always, _menuPivot);
        Gui.SetNextWindowSizeConstraints(new Vector2(_menuW, 0), new Vector2(_menuW, 520));
        Gui.PushStyleColor(ImGuiCol.PopupBg, ShellBg);
        Gui.PushStyleColor(ImGuiCol.Border, Alpha(Teal, 0.6f));
        Gui.PushStyleVar(ImGuiStyleVar.PopupRounding, 6f);
        Gui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8, 8));
        Gui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4, 4));
        bool open = Gui.BeginPopup(id);
        Gui.PopStyleVar(3);
        Gui.PopStyleColor(2);
        if (!open)
        {
            // Closed by a click outside it: if that click was on the menu's own button, it stays closed.
            _lastClosed = _menu;
            _lastClosedAt = Gui.GetTime();
            _menu = Menu.None;
            _closeRequest = false;
            return false;
        }
        if (_closeRequest) { _closeRequest = false; Gui.CloseCurrentPopup(); Gui.EndPopup(); _menu = Menu.None; return false; }

        Gui.PushFont(ImGuiFonts.Get(UiFont.Ui10));
        float iw = _menuW - 16;
        bool typing = false;
        switch (_menu)
        {
            case Menu.File: typing = FileMenu(iw); break;
            case Menu.Tools: typing = ToolsMenu(iw); break;
            case Menu.Wait: WaitMenu(iw); break;
            case Menu.Chat: typing = ChatMenu(iw); break;
            case Menu.More: MoreMenu(iw); break;
        }
        Gui.PopFont();
        _menuFocus = false;
        Gui.EndPopup();
        return typing;
    }

    private void Close()
    {
        Gui.CloseCurrentPopup();
        _menu = Menu.None;
    }

    private bool FileMenu(float iw)
    {
        var dl = Gui.GetWindowDrawList();
        bool typing = false;
        Vector2 p = Gui.GetCursorScreenPos();
        if (_menuFocus) Gui.SetKeyboardFocusHere(0);
        TextBox("##nav_find", _fileFilter, p, iw, "Find a nav", out bool findActive, ImGuiInputTextFlags.None, _btnH);
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Type part of a nav's name. Up / Down move, Enter loads, Esc closes.");
        SearchKey key = ReadSearchKey();
        typing |= findActive;
        Next(p, _btnH + 4);
        string filter = Utf8(_fileFilter).Trim();

        SearchPick.Filter(_navFiles, filter, _fileMatches);
        if (filter != _fileHighlightFor)
        {
            _fileHighlightFor = filter;
            _fileHighlight = SearchPick.Keep(_fileMatches, _fileHighlight);
        }
        var (hl, pick, close) = SearchPick.Apply(key, _fileMatches, _fileHighlight);
        if (hl != _fileHighlight) { _fileHighlight = hl; _fileScroll = true; }
        if (pick >= 0)
        {
            NavCommands.Send(new NavCmd { Cmd = "loadNav", NavName = _navFiles[pick] });
            ClearSelection();
            Close();
            return typing;
        }
        if (close) { Close(); return typing; }

        int shown = _fileMatches.Count;
        float rh = _rowH - 4;
        float listH = Math.Min(Math.Max(1, shown) * (rh + 1) + 4, 240);
        Gui.PushStyleColor(ImGuiCol.ChildBg, PanelBg);
        Gui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 1));
        Gui.BeginChild("##nav_files", new Vector2(iw, listH));
        float cw = Gui.GetContentRegionAvail().X;
        var cdl = Gui.GetWindowDrawList();
        if (shown == 0) Label(_navFiles.Length == 0 ? "  No nav files in NavProfiles yet." : "  No nav matches.", Mute);
        for (int i = 0; i < _navFiles.Length; i++)
        {
            string f = _navFiles[i];
            if (!SearchPick.Matches(f, filter)) continue;
            Vector2 rp = Gui.GetCursorScreenPos();
            bool cur = f == _data.ActiveNavName;
            Gui.PushID(i);
            bool click = Gui.InvisibleButton("##f", new Vector2(cw, rh));
            bool hot = Gui.IsItemHovered();
            bool lit = i == _fileHighlight;
            if (lit && _fileScroll) { _fileScroll = false; ScrollHighlightIntoView(); }
            if (hot && Gui.GetIO().MouseDelta != Vector2.Zero) _fileHighlight = i;   // the mouse moves the highlight too
            Gui.PopID();
            cdl.AddRectFilled(rp, rp + new Vector2(cw, rh), cur ? Selected : hot || lit ? Lighten(PanelBg) : PanelBg);
            if (lit) cdl.AddRect(rp, rp + new Vector2(cw, rh), Teal);
            if (cur) PhosphorIcons.DrawCentered(cdl, ImGuiFonts.Get(UiFont.Ui11), RynthIcons.Check, new Vector2(rp.X + 2, rp.Y), new Vector2(_fh, rh), Teal);
            cdl.AddText(new Vector2(rp.X + _fh + 6, rp.Y + (rh - _fh) * 0.5f), cur ? Teal : Text, f);
            if (click)
            {
                NavCommands.Send(new NavCmd { Cmd = "loadNav", NavName = f });
                ClearSelection();
                Close();
                Gui.EndChild();
                Gui.PopStyleVar();
                Gui.PopStyleColor();
                return typing;
            }
        }
        Gui.EndChild();
        Gui.PopStyleVar();
        Gui.PopStyleColor();
        Gui.Dummy(new Vector2(0, 2));

        // New route | Save | Save as…
        p = Gui.GetCursorScreenPos();
        float bw = (iw - 6) / 3;
        bool unsaved = string.IsNullOrEmpty(_data.ActiveNavName) || _data.ActiveNavName.StartsWith("None", StringComparison.Ordinal);
        if (IconLabelButton("##newroute", RynthIcons.FilePlus, "New route", p, new Vector2(bw, _btnH), Text, BtnFill, 0, Teal))
        {
            NavCommands.Send(new NavCmd { Cmd = "newRoute" });
            _data.Points.Clear();
            ClearSelection();
            RebuildRows();
            Close();
            return typing;
        }
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Starts an empty, unsaved route. The loaded nav file isn't changed.");
        if (IconLabelButton("##save", RynthIcons.FloppyDisk, "Save", new Vector2(p.X + bw + 3, p.Y), new Vector2(bw, _btnH), Text, BtnFill, 0, Teal, !unsaved))
        {
            NavCommands.Send(new NavCmd { Cmd = "saveRoute" });
            Close();
            return typing;
        }
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) SafeImGui.SetTooltip(unsaved ? "An unsaved route: Save as gives it a name." : "Saves the route to its nav file");
        if (IconLabelButton("##saveas", RynthIcons.PencilSimple, "Save as…", new Vector2(p.X + (bw + 3) * 2, p.Y), new Vector2(bw, _btnH), Text, _saveAsOpen ? PickBg : BtnFill, _saveAsOpen ? Teal : 0, Teal))
        {
            _saveAsOpen = !_saveAsOpen;
            _saveAsFocus = _saveAsOpen;
            Array.Clear(_saveName);
        }
        Next(p, _btnH + 4);

        if (_saveAsOpen)
        {
            p = Gui.GetCursorScreenPos();
            float okW = _btnH + 4;
            if (_saveAsFocus) { Gui.SetKeyboardFocusHere(0); _saveAsFocus = false; }
            bool enter = TextBox("##saveas_name", _saveName, p, iw - okW - 3, "Nav name", out bool nameActive, ImGuiInputTextFlags.EnterReturnsTrue, _btnH);
            typing |= nameActive;
            string name = Utf8(_saveName).Trim();
            if (IconButton("##saveas_ok", RynthIcons.Check, new Vector2(p.X + iw - okW, p.Y), new Vector2(okW, _btnH), Green, BtnFill, name.Length > 0) || (enter && name.Length > 0))
            {
                NavCommands.Send(new NavCmd { Cmd = "saveRoute", NavName = name });
                _saveAsOpen = false;
                Close();
                return typing;
            }
            Next(p, _btnH + 4);
        }

        if (_data.StrayNavCount > 0 && !string.IsNullOrEmpty(_data.StrayNavText))
        {
            Gui.PushTextWrapPos(Gui.GetCursorPosX() + iw);
            Label(_data.StrayNavText, Amber);
            Gui.PopTextWrapPos();
            p = Gui.GetCursorScreenPos();
            string lbl = "Copy them into NavProfiles";
            if (Button("##strayin", lbl, p, new Vector2(ButtonWidth(lbl) + 8, _btnH), Text, BtnFill))
                NavCommands.Send(new NavCmd { Cmd = "copyStrayNavs" });
            Next(p, _btnH + 2);
        }
        return typing;
    }

    private bool _saveAsFocus;

    private bool ToolsMenu(float iw)
    {
        bool typing = false;
        var d = _data;
        Section("Walking");
        Vector2 p;
        (string Icon, string Label, Action Act)[] walk =
        {
            (RynthIcons.NavigationArrow, "Go to the nearest step", () => NavCommands.Send(new NavCmd { Cmd = "nearestActive" })),
            (RynthIcons.ArrowCounterClockwise, "Start again from step 0", () => EditorHost.RemoteCommand("sendchat", "/ra nav restart")),
            (RynthIcons.ArrowsClockwise, "Reverse the route", () =>
            {
                if (_data.Points.Count < 2) return;
                NavCommands.Send(new NavCmd { Cmd = "reverseRoute" });
                ReverseLocal();
            }),
        };
        for (int i = 0; i < walk.Length; i++)
        {
            p = Gui.GetCursorScreenPos();
            if (IconLabelButton("##walk" + i, walk[i].Icon, walk[i].Label, p, new Vector2(iw, _btnH), Text, BtnFill, 0, Teal, leftAlign: true))
            {
                walk[i].Act();
                Close();
                return false;
            }
            Next(p, _btnH + 3);
        }

        Gui.Dummy(new Vector2(0, 2));
        Section("Tidy up: drop points on a straight line");
        p = Gui.GetCursorScreenPos();
        float cw = (iw - (TidyLabels.Length - 1) * 3) / TidyLabels.Length;
        for (int i = 0; i < TidyLabels.Length; i++)
            if (Button("##tidy" + i, TidyLabels[i], new Vector2(p.X + i * (cw + 3), p.Y), new Vector2(cw, _btnH), Text, BtnFill))
            {
                NavCommands.Send(new NavCmd { Cmd = "simplifyRoute", Yards = TidyYards[i] });
                Close();
                return false;
            }
        Next(p, _btnH + 4);

        Section(d.TrailPoints >= 2 ? $"Breadcrumb trail · {d.TrailPoints} crumbs, {d.TrailYards:0} yd" : "Breadcrumb trail");
        p = Gui.GetCursorScreenPos();
        float tw = (iw - 6) / 3;
        bool trail = d.TrailPoints >= 2;
        if (Button("##trail_again", "Walk it again", p, new Vector2(tw, _btnH), Text, BtnFill, trail))
        { NavCommands.Send(new NavCmd { Cmd = "trailToRoute", Reverse = false }); Close(); return false; }
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            SafeImGui.SetTooltip(trail ? "Replaces the route with the trail. The new route is unsaved; the nav file isn't changed." : "Turn on Breadcrumbs and walk a while to build a trail.");
        if (Button("##trail_back", "Walk it back", new Vector2(p.X + tw + 3, p.Y), new Vector2(tw, _btnH), Text, BtnFill, trail))
        { NavCommands.Send(new NavCmd { Cmd = "trailToRoute", Reverse = true }); Close(); return false; }
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) SafeImGui.SetTooltip("Replaces the route with the trail walked backwards (a backtrack).");
        if (Button("##trail_clear", "Clear trail", new Vector2(p.X + (tw + 3) * 2, p.Y), new Vector2(tw, _btnH), Text, BtnFill, d.TrailPoints > 0))
        { EditorHost.RemoteCommand("sendchat", "/ra navtrail clear"); Close(); return false; }
        Next(p, _btnH + 4);

        Section("Show in the world");
        p = Gui.GetCursorScreenPos();
        float half = (iw - 3) / 2;
        if (Toggle("##crumbs", "Breadcrumbs", d.TrackBreadcrumbs, p, half, SettingsSchema.BreadcrumbsTip))
        {
            bool on = !d.TrackBreadcrumbs;
            NavCommands.Send(new NavCmd { Cmd = "setBreadcrumbs", On = on });
            _data.TrackBreadcrumbs = on;
            if (_settings?.TrackBreadcrumbs != null) _settings.TrackBreadcrumbs = on;
        }
        if (Toggle("##routeovl", "Route overlay", d.ShowRouteOverlay, new Vector2(p.X + half + 3, p.Y), half, SettingsSchema.RouteOverlayTip))
        {
            bool on = !d.ShowRouteOverlay;
            NavCommands.Send(new NavCmd { Cmd = "setRouteOverlay", On = on });
            _data.ShowRouteOverlay = on;
            if (_settings?.ShowRouteOverlay != null) _settings.ShowRouteOverlay = on;
        }
        Next(p, _btnH + 4);

        typing |= ReachRow(iw, "Waypoint reach");
        Gui.Dummy(new Vector2(0, 2));
        Separator(iw);

        p = Gui.GetCursorScreenPos();
        int n = d.Points.Count;
        if (_clearAsk)
        {
            string q = $"Clear all {n} steps?";
            Gui.GetWindowDrawList().AddText(new Vector2(p.X, p.Y + (_btnH - _fh) * 0.5f), Amber, q);
            float kw = ButtonWidth("Keep"), clw = ButtonWidth("Clear");
            if (Button("##clear_yes", "Clear", new Vector2(p.X + iw - kw - clw - 3, p.Y), new Vector2(clw, _btnH), Text, DeleteBg))
            {
                NavCommands.Send(new NavCmd { Cmd = "clearRoute" });
                _data.Points.Clear();
                ClearSelection();
                RebuildRows();
                _clearAsk = false;
                Close();
                return false;
            }
            if (Button("##clear_no", "Keep", new Vector2(p.X + iw - kw, p.Y), new Vector2(kw, _btnH), Text, BtnFill)) _clearAsk = false;
        }
        else if (IconLabelButton("##clear", RynthIcons.Trash, "Clear all steps…", p, new Vector2(iw, _btnH), Red, BtnFill, 0, Red, n > 0, leftAlign: true))
            _clearAsk = true;
        Next(p, _btnH + 2);
        return typing;
    }

    private void WaitMenu(float iw)
    {
        Section("Wait how long");
        Vector2 p = Gui.GetCursorScreenPos();
        float cw = (iw - (WaitLabels.Length - 1) * 3) / WaitLabels.Length;
        for (int i = 0; i < WaitLabels.Length; i++)
            if (Button("##wait" + i, WaitLabels[i], new Vector2(p.X + i * (cw + 3), p.Y), new Vector2(cw, _btnH), Text, BtnFill))
            {
                Add(new NavCmd { Cmd = "addPause", Seconds = WaitSeconds[i] });
                Close();
                return;
            }
        Next(p, _btnH + 2);
    }

    /// <summary>A new chat step: nothing is added until ✓ (or Enter); ✗ (or Esc) throws the text away.</summary>
    private bool ChatMenu(float iw)
    {
        var dl = Gui.GetWindowDrawList();
        Vector2 p = Gui.GetCursorScreenPos();
        dl.AddText(p, Text, "New chat command");
        string place = PlaceHint();
        float pw = Gui.CalcTextSize(place).X;
        if (pw < iw - 130) dl.AddText(new Vector2(p.X + iw - pw, p.Y), Mute, place);
        Next(p, _fh + 4);
        p = Gui.GetCursorScreenPos();
        float bw = _btnH + 4;
        if (_menuFocus) Gui.SetKeyboardFocusHere(0);
        bool enter = TextBox("##newchat", _newChat, p, iw - bw * 2 - 6, "/ub usei Healing Kit", out bool active, ImGuiInputTextFlags.EnterReturnsTrue, _btnH);
        string text = Utf8(_newChat).Trim();
        if (IconButton("##newchat_ok", RynthIcons.Check, new Vector2(p.X + iw - bw * 2 - 3, p.Y), new Vector2(bw, _btnH), Green, BtnFill, text.Length > 0)
            || (enter && text.Length > 0))
        {
            Add(new NavCmd { Cmd = "addChat", Text = text });
            Array.Clear(_newChat);
            Close();
            return false;
        }
        if (Gui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) SafeImGui.SetTooltip("Add this chat step (Enter)");
        if (IconButton("##newchat_x", RynthIcons.X, new Vector2(p.X + iw - bw, p.Y), new Vector2(bw, _btnH), Text, BtnFill)
            || Gui.IsKeyPressed(ImGuiKey.Escape, false))
        {
            Array.Clear(_newChat);
            Close();
            return false;
        }
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Cancel, add nothing (Esc)");
        Next(p, _btnH + 4);
        p = Gui.GetCursorScreenPos();
        dl.AddText(p, Mute, "Typed in chat when the route gets here.");
        Next(p, _fh + 2);
        return active;
    }

    private void MoreMenu(float iw)
    {
        Section("More ways to add");
        Vector2 p = Gui.GetCursorScreenPos();
        if (IconLabelButton("##attarget", RynthIcons.MapPin, "Waypoint at my target", p, new Vector2(iw, _btnH), Text, BtnFill, 0, Teal, leftAlign: true))
        { Add(new NavCmd { Cmd = "addPointAtSelected" }); Close(); return; }
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Where the object you have selected stands");
        Next(p, _btnH + 3);
        p = Gui.GetCursorScreenPos();
        if (IconLabelButton("##fitted", RynthIcons.MapPinPlus, "Waypoint fitted into the route", p, new Vector2(iw, _btnH), Text, BtnFill, 0, Teal, leftAlign: true))
        { NavCommands.Send(new NavCmd { Cmd = "snapToPath" }); Close(); return; }
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip("Where you stand, between the two steps it is closest to");
        Next(p, _btnH + 6);

        Section("New steps go");
        p = Gui.GetCursorScreenPos();
        bool sel = HasSelection && _multi.Count <= 1;
        string[] labels = sel ? new[] { $"After {_selected}", $"Before {_selected}", "At the end" } : new[] { "At the end" };
        float cw = (iw - (labels.Length - 1) * 3) / labels.Length;
        for (int i = 0; i < labels.Length; i++)
        {
            Place pl = sel ? (Place)i : Place.End;
            bool on = sel ? _place == pl : true;
            if (Button("##place" + i, labels[i], new Vector2(p.X + i * (cw + 3), p.Y), new Vector2(cw, _btnH), on ? Text : Mute, on ? PickBg : BtnFill, border: on ? Teal : 0))
            {
                _place = pl;
                if (sel) Pick();
            }
        }
        Next(p, _btnH + 2);
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Widgets
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Moves the layout cursor to <paramref name="h"/> below a row drawn at <paramref name="rowStart"/>: exactly
    /// there (FaceKit.NextLine adds the item spacing on top, which the panel's height sums would miss). The cursor
    /// goes back to the window's left column; rows inset from it pass their own x (<see cref="At"/>).
    /// </summary>
    private static void Next(Vector2 rowStart, float h)
    {
        float sp = Gui.GetStyle().ItemSpacing.Y;
        Gui.SetCursorScreenPos(new Vector2(rowStart.X, rowStart.Y + h - sp));
        Gui.Dummy(Vector2.Zero);
    }

    /// <summary>The cursor's line at column <paramref name="x"/>.</summary>
    private static Vector2 At(float x) => new(x, Gui.GetCursorScreenPos().Y);

    private void Section(string text)
    {
        var f = ImGuiFonts.Get(UiFont.NarrowBold11);
        Vector2 p = Gui.GetCursorScreenPos();
        Gui.GetWindowDrawList().AddText(f, f.FontSize, p, Mute, text);
        Next(p, f.FontSize + 4);
    }

    private void Wrapped(string text, float w)
    {
        Gui.PushTextWrapPos(Gui.GetCursorPosX() + w);
        Label(text, Mute);
        Gui.PopTextWrapPos();
    }

    /// <summary>A button with a Phosphor icon before its label.</summary>
    private bool IconLabelButton(string id, string icon, string label, Vector2 pos, Vector2 size, uint fg, uint bg, uint border,
        uint iconColor, bool enabled = true, bool leftAlign = false)
    {
        bool clicked = Button(id, "", pos, size, fg, bg, enabled, border: border);
        var dl = Gui.GetWindowDrawList();
        float lw = Gui.CalcTextSize(label).X, icw = _fh + 2;
        float x = leftAlign ? pos.X + 6 : pos.X + (size.X - lw - icw - 4) * 0.5f;
        x = Math.Max(pos.X + 3, x);
        dl.PushClipRect(pos, pos + size, true);
        PhosphorIcons.DrawCentered(dl, ImGuiFonts.Get(UiFont.Ui14), _fh, icon, new Vector2(x, pos.Y), new Vector2(icw, size.Y), enabled ? iconColor : Faded(iconColor));
        dl.AddText(new Vector2(x + icw + 4, pos.Y + (size.Y - _fh) * 0.5f), enabled ? fg : Faded(fg), label);
        dl.PopClipRect();
        return clicked;
    }

    /// <summary>A checkbox-style toggle: ticked box and bright text when on. Returns true when clicked (the caller flips it).</summary>
    private bool Toggle(string id, string label, bool on, Vector2 pos, float width, string tooltip)
    {
        bool clicked = IconLabelButton(id, on ? RynthIcons.CheckSquare : RynthIcons.Square, label, pos, new Vector2(width, _btnH),
            on ? Text : Mute, BtnFill, 0, on ? Teal : Mute, leftAlign: true);
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip(tooltip);
        return clicked;
    }

    /// <summary>Label on the left, [−] value [+] on the right. Returns -1, +1 or 0.</summary>
    private int Stepper(string id, string label, string value, float w)
    {
        var dl = Gui.GetWindowDrawList();
        Vector2 p = Gui.GetCursorScreenPos();
        dl.AddText(new Vector2(p.X, p.Y + (_btnH - _fh) * 0.5f), Text, label);
        float vw = Gui.CalcTextSize("Anywhere").X + 12, bw = _btnH + 2;
        float right = p.X + w;
        int delta = 0;
        if (Button(id + "_m", "-", new Vector2(right - bw * 2 - vw - 6, p.Y), new Vector2(bw, _btnH), Text, BtnFill)) delta = -1;
        float tw = Gui.CalcTextSize(value).X;
        dl.AddText(new Vector2(right - bw - 3 - vw + (vw - tw) * 0.5f, p.Y + (_btnH - _fh) * 0.5f), Teal, value);
        if (Button(id + "_p", "+", new Vector2(right - bw, p.Y), new Vector2(bw, _btnH), Text, BtnFill)) delta = +1;
        Next(p, _btnH + 4);
        return delta;
    }

    /// <summary>A grid of option cards (label + sub); the pressed one has the accent border. Returns the one clicked, or -1.</summary>
    private int CardGrid(string id, string[] labels, string[] subs, int pressed, float w, int cols)
    {
        var dl = Gui.GetWindowDrawList();
        var bold = ImGuiFonts.Get(UiFont.UiBold11);
        Vector2 start = Gui.GetCursorScreenPos();
        float cw = (w - (cols - 1) * 4) / cols, ch = MathF.Round(bold.FontSize + _fh + 14);
        int clicked = -1;
        for (int i = 0; i < labels.Length; i++)
        {
            Vector2 p = new(start.X + (i % cols) * (cw + 4), start.Y + (i / cols) * (ch + 4));
            bool on = i == pressed;
            if (Button("##" + id + i, "", p, new Vector2(cw, ch), Text, on ? PickBg : BtnFill, border: on ? Teal : 0)) clicked = i;
            if (Gui.IsItemHovered()) SafeImGui.SetTooltip(subs[i]);
            dl.PushClipRect(p, p + new Vector2(cw - 4, ch), true);
            dl.AddText(bold, bold.FontSize, new Vector2(p.X + 8, p.Y + 6), on ? Text : Text, labels[i]);
            dl.AddText(new Vector2(p.X + 8, p.Y + 8 + bold.FontSize), Mute, subs[i]);
            dl.PopClipRect();
        }
        int rows = (labels.Length + cols - 1) / cols;
        Next(start, rows * (ch + 4));
        return clicked;
    }

    /// <summary>A radio row: ring + label + sub. Returns true when clicked.</summary>
    private bool Radio(string id, string label, string sub, bool on, float w, float h)
    {
        var dl = Gui.GetWindowDrawList();
        var bold = ImGuiFonts.Get(UiFont.UiBold11);
        Vector2 p = Gui.GetCursorScreenPos();
        bool clicked = Button(id, "", p, new Vector2(w, h), Text, on ? PickBg : BtnFill, border: on ? Teal : 0);
        float cy = p.Y + h * 0.5f, cx = p.X + 14;
        dl.AddCircle(new Vector2(cx, cy), 6, on ? Teal : Mute, 16, 1.5f);
        if (on) dl.AddCircleFilled(new Vector2(cx, cy), 3, Teal);
        dl.PushClipRect(p, p + new Vector2(w - 4, h), true);
        float ty = p.Y + (h - bold.FontSize - _fh - 2) * 0.5f;
        dl.AddText(bold, bold.FontSize, new Vector2(p.X + 28, ty), Text, label);
        dl.AddText(new Vector2(p.X + 28, ty + bold.FontSize + 2), Mute, sub);
        dl.PopClipRect();
        Next(p, h + 4);
        return clicked;
    }

    /// <summary>
    /// The waypoint reach (RynthAi's FollowNavMin, Settings > Navigation): label, [−] value [+]; a typed value
    /// commits on Enter or when the box loses focus. Hidden until RynthAi's settings are in. True while typing.
    /// </summary>
    private bool ReachRow(float w, string label)
    {
        if (_settings == null) return false;
        Vector2 p = Gui.GetCursorScreenPos();
        var dl = Gui.GetWindowDrawList();
        dl.AddText(new Vector2(p.X, p.Y + (_btnH - _fh) * 0.5f), Text, label);
        Gui.SetCursorScreenPos(p);
        Gui.InvisibleButton("##reach_label", new Vector2(Math.Max(1, Gui.CalcTextSize(label).X), _btnH));
        if (Gui.IsItemHovered()) SafeImGui.SetTooltip(SettingsSchema.NavPointReachTip);
        float bw = _btnH + 2, boxW = Gui.CalcTextSize("00.00").X + 12;
        float right = p.X + w;
        float value = _settings.FollowNavMin;
        if (Button("##reach_minus", "-", new Vector2(right - bw * 2 - boxW - 6 - Gui.CalcTextSize(" yd").X, p.Y), new Vector2(bw, _btnH), Text, BtnFill))
            SaveReach(value - 0.1f);
        float boxX = right - bw - 3 - boxW - Gui.CalcTextSize(" yd").X;
        bool enter = TextBox("##reach", _reach, new Vector2(boxX, p.Y), boxW, "", out bool active,
            ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.EnterReturnsTrue, _btnH);
        bool commit = enter || Gui.IsItemDeactivatedAfterEdit();
        dl.AddText(new Vector2(boxX + boxW + 2, p.Y + (_btnH - _fh) * 0.5f), Mute, " yd");
        if (Button("##reach_plus", "+", new Vector2(right - bw, p.Y), new Vector2(bw, _btnH), Text, BtnFill))
            SaveReach(value + 0.1f);
        if (commit)
        {
            if (float.TryParse(Utf8(_reach), NumberStyles.Float, CultureInfo.InvariantCulture, out float typed)) SaveReach(typed);
            else WriteUtf8(_reach, value.ToString("0.0#", CultureInfo.InvariantCulture));
        }
        _reachTyping = active;
        Next(p, _btnH + 4);
        return active;
    }

    private void SaveReach(float yards)
    {
        if (_settings == null || float.IsNaN(yards)) return;
        yards = MathF.Round(Math.Clamp(yards, 0.5f, 20f) * 10f) / 10f;
        _settings.FollowNavMin = yards;
        WriteUtf8(_reach, yards.ToString("0.0#", CultureInfo.InvariantCulture));
        SaveSettings();
    }

    private void SaveSettings()
    {
        if (_settings == null) return;
        NavSettingsCommands.Save(_settings.Clone());
        _cardKey = 0;
    }

    private static void SetText(byte[] buffer, string text)
    {
        Array.Clear(buffer);
        WriteUtf8(buffer, text ?? string.Empty);
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Selection and local edits (the plugin's own rules, so the copy matches the next snapshot)
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>Plain click selects one row, Ctrl toggles a row, Shift selects from the anchor.</summary>
    private void ClickRow(int i)
    {
        var io = Gui.GetIO();
        if (io.KeyShift && _anchor >= 0)
        {
            if (!io.KeyCtrl) _multi.Clear();
            for (int k = Math.Min(_anchor, i); k <= Math.Max(_anchor, i); k++) _multi.Add(k);
            _selected = i;
        }
        else if (io.KeyCtrl)
        {
            if (!_multi.Remove(i)) { _multi.Add(i); _selected = i; }
            else if (_selected == i) _selected = _multi.Count > 0 ? _multi.Min() : -1;
            _anchor = i;
        }
        else if (_multi.Count == 1 && _selected == i) DropSelection();   // a second click lets go
        else SelectOnly(i);
        _place = Place.After;
        Pick();
    }

    private void SelectOnly(int i)
    {
        _multi.Clear();
        _multi.Add(i);
        _selected = _anchor = i;
    }

    private void ClearSelection()
    {
        bool had = _selected >= 0;
        DropSelection();
        if (had) Pick();
    }

    /// <summary>
    /// Tells RynthAi which step is selected here and where new ones go by it: the World Map marks it, and its new
    /// points go there too. Not needed when steps are moved or reversed: RynthAi's selection stays with the step.
    /// </summary>
    private void Pick()
    {
        NavCommands.Send(new NavCmd { Cmd = "selectEditPoint", Index = _selected, AddMode = Where().Mode, Pick = ++_pickSent });
        _pickUntil = Environment.TickCount64 + 1500;
    }

    /// <summary>
    /// Takes the shared selection when the map changed it, or a step landed in front of it. Several selected steps
    /// stay selected while it is still the same one.
    /// </summary>
    private void TakeSharedSelection(int count)
    {
        if (_data.EditSelectionVersion == 0 || _data.EditSelectionVersion == _editVersion) return;
        if (_data.EditPick != _pickSent && Environment.TickCount64 < _pickUntil) return;   // ours is still on its way
        _editVersion = _data.EditSelectionVersion;
        int at = _data.EditSelectedIndex;
        if (at == _selected && (at < 0 || _data.EditAddMode == Where().Mode)) return;
        if (at < 0 || at >= count) { DropSelection(); return; }
        SelectOnly(at);
        _place = _data.EditAddMode switch { 1 => Place.Before, 2 => Place.After, _ => Place.End };
        _scrollToSelected = true;
    }

    private void DropSelection()
    {
        _multi.Clear();
        _selected = _anchor = -1;
        _chatLoadedFor = _jumpLoadedFor = -1;
    }

    private List<int> SelectedIndices()
    {
        var list = new List<int>(_multi);
        list.Sort();
        return list;
    }

    private void RowMenuPick(int item)
    {
        switch (item)
        {
            case 0: if (_selected >= 0) SetActive(_selected); break;
            case 1: InsertPointAt(_selected, above: true); break;
            case 2: InsertPointAt(_selected, above: false); break;
            case 3: if (_selected >= 0) NavCommands.Send(new NavCmd { Cmd = "movePointHere", Index = _selected }); break;
            case 4: MoveSelected(-1); break;
            case 5: MoveSelected(+1); break;
            case 6: DuplicateSelected(); break;
            case 7: DeleteSelected(); break;
        }
    }

    private void SetActive(int i)
    {
        if (i < 0 || i >= _data.Points.Count) return;
        NavCommands.Send(new NavCmd { Cmd = "setActive", Index = i });
        _data.ActiveNavIndex = i;
        _cardKey = 0;
    }

    /// <summary>A row's ▲ / ▼: moves that one step (and keeps it selected if it was).</summary>
    private void MoveOne(int i, int delta)
    {
        bool wasSelected = _multi.Contains(i) && _multi.Count == 1;
        SelectOnly(i);
        MoveSelected(delta);
        if (!wasSelected) ClearSelection();
    }

    /// <summary>Moves the selected rows one slot, the way the plugin does (NavRouteEditing.Move).</summary>
    private void MoveSelected(int delta)
    {
        if (_multi.Count == 0) return;
        NavCommands.Send(new NavCmd { Cmd = "movePoints", Indices = SelectedIndices(), Delta = delta });
        var pts = _data.Points;
        var sel = new HashSet<NavPoint>();
        foreach (int i in _multi) sel.Add(pts[i]);
        NavPoint? focus = _selected >= 0 ? pts[_selected] : null, anchor = _anchor >= 0 && _anchor < pts.Count ? pts[_anchor] : null;
        NavPoint? activePt = _data.ActiveNavIndex >= 0 && _data.ActiveNavIndex < pts.Count ? pts[_data.ActiveNavIndex] : null;
        if (delta < 0)
        {
            for (int i = 1; i < pts.Count; i++)
                if (sel.Contains(pts[i]) && !sel.Contains(pts[i - 1])) (pts[i - 1], pts[i]) = (pts[i], pts[i - 1]);
        }
        else
        {
            for (int i = pts.Count - 2; i >= 0; i--)
                if (sel.Contains(pts[i]) && !sel.Contains(pts[i + 1])) (pts[i + 1], pts[i]) = (pts[i], pts[i + 1]);
        }
        _multi.Clear();
        for (int i = 0; i < pts.Count; i++) if (sel.Contains(pts[i])) _multi.Add(i);
        _selected = focus != null ? pts.IndexOf(focus) : -1;
        _anchor = anchor != null ? pts.IndexOf(anchor) : _selected;
        if (activePt != null) _data.ActiveNavIndex = pts.IndexOf(activePt);
        _chatLoadedFor = _jumpLoadedFor = -1;
        RebuildRows();
    }

    /// <summary>Each selected row gets a copy right after it (as the plugin does); the copies end up selected.</summary>
    private void DuplicateSelected()
    {
        if (_multi.Count == 0) return;
        NavCommands.Send(new NavCmd { Cmd = "duplicatePoints", Indices = SelectedIndices() });
        var result = new List<NavPoint>(_data.Points.Count + _multi.Count);
        var copies = new HashSet<int>();
        for (int i = 0; i < _data.Points.Count; i++)
        {
            NavPoint pt = _data.Points[i];
            result.Add(pt);
            if (!_multi.Contains(i)) continue;
            copies.Add(result.Count);
            result.Add(new NavPoint
            {
                Type = pt.Type, Desc = pt.Desc, Text = pt.Text, NS = pt.NS, EW = pt.EW, Z = pt.Z,
                Name = pt.Name, Seconds = pt.Seconds, Heading = pt.Heading, Ms = pt.Ms, Shift = pt.Shift,
            });
        }
        _data.Points = result;
        _multi.Clear();
        _multi.UnionWith(copies);
        _selected = _anchor = _multi.Count > 0 ? _multi.Min() : -1;
        _chatLoadedFor = _jumpLoadedFor = -1;
        Pick();
        RebuildRows();
    }

    private void DeleteSelected()
    {
        if (_multi.Count == 0) return;
        NavCommands.Send(new NavCmd { Cmd = "deletePoints", Indices = SelectedIndices() });
        RemoveLocal(new HashSet<int>(_multi));
    }

    /// <summary>Drops rows from the local copy and shifts the selection past them.</summary>
    private void RemoveLocal(HashSet<int> removed)
    {
        int Shift(int i) { int s = 0; foreach (int r in removed) if (r < i) s++; return i - s; }
        var keep = new List<int>();
        foreach (int i in _multi) if (!removed.Contains(i)) keep.Add(Shift(i));
        _selected = _selected >= 0 && !removed.Contains(_selected) ? Shift(_selected) : -1;
        _anchor = _anchor >= 0 && !removed.Contains(_anchor) ? Shift(_anchor) : _selected;
        _multi.Clear();
        _multi.UnionWith(keep);
        if (_selected < 0 && _multi.Count > 0) { _selected = _multi.Min(); Pick(); }
        for (int i = _data.Points.Count - 1; i >= 0; i--) if (removed.Contains(i)) _data.Points.RemoveAt(i);
        _chatLoadedFor = _jumpLoadedFor = -1;
        RebuildRows();
        UiSources.Nav.RequestRefresh();
    }

    private void ReverseLocal()
    {
        int last = _data.Points.Count - 1;
        _data.Points.Reverse();
        var flipped = new List<int>();
        foreach (int i in _multi) flipped.Add(last - i);
        _multi.Clear();
        _multi.UnionWith(flipped);
        if (_selected >= 0) _selected = last - _selected;
        if (_anchor >= 0) _anchor = last - _anchor;
        _chatLoadedFor = _jumpLoadedFor = -1;
        RebuildRows();
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Snapshots
    // ═══════════════════════════════════════════════════════════════════════

    private void TakeSnapshot()
    {
        var snap = UiSources.Nav.Current;
        if (snap == null || snap.Version == _seenVersion || _typing) return;
        _seenVersion = snap.Version;
        _data = snap.Value.Clone();
        _navFiles = _data.NavFiles.ToArray();
        int count = _data.Points.Count;

        // An add before / after the selection landed: keep adding in order (select past the new step).
        if (_pendingBump)
        {
            _pendingBump = false;
            if (count > _countBeforeAdd && _selected >= 0 && _selected + 1 < count) SelectOnly(_selected + 1);
        }
        TakeSharedSelection(count);
        _multi.RemoveWhere(i => i >= count);
        if (_selected >= count) _selected = -1;
        if (_selected < 0 && _multi.Count > 0) _selected = _multi.Min();
        if (_anchor >= count) _anchor = _selected;

        // Keep the step nav walks to in view while the route runs.
        if (_data.ActiveNavIndex != _lastActive)
        {
            _scrollToActive = _data.Mode is "route" or "patrol";
            _lastActive = _data.ActiveNavIndex;
        }

        // The tab of whatever runs, until the player picks one.
        if (!_tabPicked && ModeTab() is Tab t) _tab = t;
        // Follow: show who is followed while following.
        if (_data.FollowOn && !_whoPicked)
        {
            _who = _data.FollowWho == 2 ? Who.Name : Who.Leader;
            if (_who == Who.Name && _data.FollowName.Length > 0) WriteUtf8(_followName, _data.FollowName);
        }
        else if (!_whoPicked && _data.LeaderName.Length == 0 && _who == Who.Leader) _who = Who.Name;

        RebuildRows();
        int fileIdx = string.IsNullOrEmpty(_data.ActiveNavName) ? -1 : _data.NavFiles.IndexOf(_data.ActiveNavName);
        _fileLabel = fileIdx >= 0 ? _data.NavFiles[fileIdx]
            : string.IsNullOrEmpty(_data.ActiveNavName) || _data.ActiveNavName.StartsWith("None", StringComparison.Ordinal) ? "New route (unsaved)"
            : _data.ActiveNavName;
    }

    private void TakeSettings()
    {
        var snap = UiSources.NavSettings.Current;
        if (snap == null || snap.Version == _settingsVersion || _reachTyping) return;
        _settingsVersion = snap.Version;
        _settings = snap.Value.Clone();
        WriteUtf8(_reach, _settings.FollowNavMin.ToString("0.0#", CultureInfo.InvariantCulture));
    }

    private void RebuildRows()
    {
        var pts = _data.Points;
        while (_rows.Count < pts.Count) _rows.Add(new Row());
        if (_rows.Count > pts.Count) _rows.RemoveRange(pts.Count, _rows.Count - pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            NavPoint pt = pts[i];
            Row r = _rows[i];
            r.Num = i.ToString(CultureInfo.InvariantCulture);
            (r.Icon, r.IconColor, r.Label, r.Detail) = pt.Type switch
            {
                "Point" => (RynthIcons.MapPin, IcoPoint, Coords(pt), ""),
                "Checkpoint" => (RynthIcons.CheckCircle, IcoCheck, "Checkpoint", Coords(pt)),
                "Recall" => (RynthIcons.MagicWand, IcoRecall, "Recall", Or(pt.Name, After(pt.Desc))),
                "Pause" => (RynthIcons.Hourglass, IcoWait, "Wait", pt.Seconds > 0 ? $"{pt.Seconds:0.#} s" : After(pt.Desc)),
                "Chat" => (RynthIcons.ChatCircleText, IcoChat, "Chat", pt.Text.Length > 0 ? pt.Text : After(pt.Desc)),
                "OpenVendor" => (RynthIcons.Storefront, IcoVendor, "Vendor", Or(pt.Name, After(pt.Desc))),
                "PortalNPC" => (RynthIcons.Spiral, IcoPortal, "Portal", Or(pt.Name, After(pt.Desc))),
                "Npc" => (RynthIcons.User, IcoNpc, "NPC", Or(pt.Name, After(pt.Desc))),
                "Jump" => (RynthIcons.ArrowCircleUp, IcoJump, "Jump", $"{pt.Heading:0}° {Compass(pt.Heading)} · {pt.Ms / 10:0}%{(pt.Shift ? " · walking" : "")}"),
                _ => (RynthIcons.Info, Mute, pt.Type, After(pt.Desc)),
            };
            if (_data.HereKnown && pt.Type is not ("Pause" or "Chat" or "Recall"))
            {
                double dn = pt.NS - _data.HereNS, de = pt.EW - _data.HereEW;
                double yd = Math.Sqrt(dn * dn + de * de) * 240.0;
                r.Dist = yd < 1000 ? $"{yd:0} yd" : $"{yd / 1000:0.#}k yd";
            }
            else r.Dist = string.Empty;
        }
        int n = pts.Count;
        _stepCount = n == 1 ? "1 step" : $"{n} steps";
        _cardKey = 0;
    }

    private static string Or(string a, string b) => a.Length > 0 ? a : b;

    /// <summary>"[Vendor] Name" → "Name" (an older plugin's description).</summary>
    private static string After(string desc)
    {
        int k = desc.IndexOf("] ", StringComparison.Ordinal);
        return k >= 0 ? desc[(k + 2)..] : desc;
    }

    private static string Coords(NavPoint pt) =>
        $"{Math.Abs(pt.NS):0.00}{(pt.NS >= 0 ? "N" : "S")}, {Math.Abs(pt.EW):0.00}{(pt.EW >= 0 ? "E" : "W")}";
}
