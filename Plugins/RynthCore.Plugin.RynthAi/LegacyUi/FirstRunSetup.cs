// ============================================================================
//  RynthAi - LegacyUi/FirstRunSetup.cs
//  First-run setup (2026-12-15). The first time RynthAi starts on a character a small window
//  asks a few questions, one per page, each skipped when it doesn't apply, and sets existing
//  settings from the answers (Docs/first-run-setup-user-stories.md has the table):
//
//    How do you fight?        -> the Monsters Default row's PreferredDamage
//    Which weapons?           -> the Items list (from the pack and wielded gear)
//    Attack / hunt distances  -> MonsterRange, OutdoorHuntRange
//    Make ammo when low?      -> MakeAmmoWhenLow (bow, crossbow, atlatl)
//    Kits and potions         -> the Items Consumables list, UsePotions
//    Buff yourself?           -> EnableBuffing (buff magic trained)
//    Loot profile             -> the loot profile + EnableLooting
//    While looting            -> EnableAutostack, EnableAutocram, EnableCombineSalvage (+ during
//                                salvage), EnableManaTapping
//
//  The last page lists the changes; nothing is applied until Done, which saves them as a new
//  settings profile named after the character and puts it in use (the profile it started from is
//  left as it was). Skip sets FirstRunSetupDone only. Nothing starts. /ra setup opens it again.
// ============================================================================
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using RynthCore.Loot;
using RynthCore.Plugin.Shared;
using RynthCore.Plugin.Shared.RynthUi;
using RynthCore.PluginSdk;
using static RynthCore.Plugin.Shared.RynthUi.RynthUi;

namespace RynthCore.Plugin.RynthAi.LegacyUi;

internal enum FightKind { Melee, Missile, Magic }

internal enum FirstRunPage { Fight, Weapons, Range, Ammo, Heal, Buffs, Loot, Upkeep, Summary }

/// <summary>A weapon or consumable the character carries, as the window lists it.</summary>
internal sealed class FirstRunItem
{
    public int Id;
    public string Name = "";
    public FightKind Kind;        // weapons
    public string Type = "";      // consumables: the ConsumableRule type
    public bool Wielded;
    public bool Launcher;         // a bow, crossbow or atlatl (takes ammo)
    public bool Picked;
}

/// <summary>The answers: what the window shows and what Done applies.</summary>
internal sealed class FirstRunAnswers
{
    public FirstRunPage Page;
    public FightKind Fight;
    public bool UseVoid;          // Magic means Void Magic (Void trained, War not)
    public List<FirstRunItem> Weapons = new();
    public List<FirstRunItem> Consumables = new();
    public int AttackYd, HuntYd;
    public FightKind? RangeFor;   // the style the distances were filled for
    public bool MakeAmmo = true;
    public bool AskBuff;
    public bool Buff = true;
    public int LootIdx;           // into the loot profile list; 0 = None
    public bool Stack = true, Cram = true, CombineSalvage = true, ManaTap = true;
    public string ProfileName = "";   // Done saves the answers as this settings profile (the character's name)
}

internal static class FirstRunSetup
{
    public static readonly string[] FightLabels = { "Melee", "Missile or thrown", "Magic" };

    private static readonly AcSkillType[] MeleeSkills =
        { AcSkillType.HeavyWeapons, AcSkillType.LightWeapons, AcSkillType.FinesseWeapons, AcSkillType.TwoHandedCombat };
    private static readonly AcSkillType[] MissileSkills = { AcSkillType.MissileWeapons };
    private static readonly AcSkillType[] MagicSkills = { AcSkillType.WarMagic, AcSkillType.VoidMagic };
    private static readonly AcSkillType[] BuffSkills =
        { AcSkillType.CreatureEnchantment, AcSkillType.LifeMagic, AcSkillType.ItemEnchantment };
    private static readonly string[] VitalTypes =
        { "HealthKit", "StaminaKit", "ManaKit", "HealthPotion", "StaminaPotion", "ManaPotion" };
    private static readonly LegacyUiSettings Defaults = new();

    /// <summary>
    /// The answers to start from. Fight: the kind whose best skill is trained or specialized,
    /// specialized first, then the higher buffed level; Melee when none is. <paramref name="skill"/>
    /// gives (training, buffed): 2 trained, 3 specialized. <paramref name="pack"/>: the items the
    /// character owns (pack and wielded), with whether each is wielded.
    /// </summary>
    public static FirstRunAnswers Guess(Func<AcSkillType, (int Training, int Buffed)> skill, LegacyUiSettings s,
        IEnumerable<(WorldObject Wo, bool Wielded)> pack)
    {
        var a = new FirstRunAnswers
        {
            Buff = s.EnableBuffing, LootIdx = s.LootProfileIdx,
            Stack = s.EnableAutostack, Cram = s.EnableAutocram, CombineSalvage = s.EnableCombineSalvage, ManaTap = s.EnableManaTapping,
        };
        (int t, int b) best = (0, 0);
        void Try(FightKind kind, AcSkillType[] skills)
        {
            foreach (var sk in skills)
            {
                var (t, b) = skill(sk);
                if (t < 2) continue;
                if (t > best.t || (t == best.t && b > best.b)) { best = (t, b); a.Fight = kind; }
            }
        }
        Try(FightKind.Melee, MeleeSkills);
        Try(FightKind.Missile, MissileSkills);
        Try(FightKind.Magic, MagicSkills);
        a.UseVoid = skill(AcSkillType.VoidMagic).Training >= 2 && skill(AcSkillType.WarMagic).Training < 2;
        a.AskBuff = BuffSkills.Any(sk => skill(sk).Training >= 2);

        foreach (var (wo, wielded) in pack.OrderByDescending(p => p.Wielded).ThenBy(p => p.Wo.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (KindOf(wo) is FightKind kind)
            {
                a.Weapons.Add(new FirstRunItem
                {
                    Id = wo.Id, Name = wo.Name, Kind = kind, Wielded = wielded, Picked = wielded,
                    Launcher = kind == FightKind.Missile && CombatManager.LauncherTypeOf(wo) != 0,
                });
                continue;
            }
            string? type = LegacyWeaponsUi.PackConsumableType(wo);
            if (type == null || Array.IndexOf(VitalTypes, type) < 0) continue;
            if (a.Consumables.Any(c => c.Name.Equals(wo.Name, StringComparison.OrdinalIgnoreCase))) continue;
            a.Consumables.Add(new FirstRunItem { Id = wo.Id, Name = wo.Name, Type = type, Picked = !IsPotion(type) || s.UsePotions });
        }
        foreach (var group in a.Weapons.GroupBy(w => w.Kind))
            if (!group.Any(w => w.Picked)) group.First().Picked = true;

        if (s.MonsterRange != Defaults.MonsterRange || Math.Abs(s.OutdoorHuntRange - Defaults.OutdoorHuntRange) > 0.5f)
        {
            a.AttackYd = s.MonsterRange;
            a.HuntYd = (int)Math.Round(s.OutdoorHuntRange);
            a.RangeFor = a.Fight;
        }
        return a;
    }

    /// <summary>Melee, Missile (launchers and thrown, not ammo) or Magic (wands, staffs, orbs); null for anything else.</summary>
    public static FightKind? KindOf(WorldObject wo)
    {
        if (WeaponList.IsWand(wo)) return FightKind.Magic;
        if (wo.ObjectClass == AcObjectClass.MissileWeapon) return CombatManager.IsAmmoItem(wo) ? null : FightKind.Missile;
        if (wo.ObjectClass == AcObjectClass.MeleeWeapon) return FightKind.Melee;
        return null;
    }

    private static bool IsPotion(string type) => type.EndsWith("Potion", StringComparison.Ordinal);

    /// <summary>The weapons the Weapons page lists: the chosen fight style's.</summary>
    public static List<FirstRunItem> WeaponChoices(FirstRunAnswers a) => a.Weapons.Where(w => w.Kind == a.Fight).ToList();

    /// <summary>The ammo question: Missile with a ticked bow, crossbow or atlatl.</summary>
    public static bool AsksAmmo(FirstRunAnswers a) =>
        a.Fight == FightKind.Missile && a.Weapons.Any(w => w.Kind == FightKind.Missile && w.Picked && w.Launcher);

    /// <summary>The pages for these answers, in order: a question is left out when it doesn't apply.</summary>
    public static List<FirstRunPage> Pages(FirstRunAnswers a, int lootCount)
    {
        var p = new List<FirstRunPage> { FirstRunPage.Fight };
        if (WeaponChoices(a).Count > 0) p.Add(FirstRunPage.Weapons);
        p.Add(FirstRunPage.Range);
        if (AsksAmmo(a)) p.Add(FirstRunPage.Ammo);
        if (a.Consumables.Count > 0) p.Add(FirstRunPage.Heal);
        if (a.AskBuff) p.Add(FirstRunPage.Buffs);
        if (lootCount > 1) p.Add(FirstRunPage.Loot);
        if (a.LootIdx > 0) p.Add(FirstRunPage.Upkeep);
        p.Add(FirstRunPage.Summary);
        return p;
    }

    /// <summary>Next (+1) or Back (-1).</summary>
    public static void Step(FirstRunAnswers a, int lootCount, int dir)
    {
        var p = Pages(a, lootCount);
        int i = Math.Max(0, p.IndexOf(a.Page));
        a.Page = p[Math.Clamp(i + dir, 0, p.Count - 1)];
        if (a.Page == FirstRunPage.Range) FillRange(a);
    }

    /// <summary>The distances for the chosen style, unless they were filled for it already.</summary>
    public static void FillRange(FirstRunAnswers a)
    {
        if (a.RangeFor == a.Fight) return;
        (a.AttackYd, a.HuntYd) = a.Fight == FightKind.Melee ? (20, 40) : (40, 60);
        a.RangeFor = a.Fight;
    }

    /// <summary>The Default row's PreferredDamage for an answer (DamageStyles' names).</summary>
    public static string DamageName(FirstRunAnswers a) => a.Fight switch
    {
        FightKind.Missile => DamageStyles.Name(DamageStyle.Missile),
        FightKind.Magic   => DamageStyles.Name(a.UseVoid ? DamageStyle.Void : DamageStyle.War),
        _                 => DamageStyles.Name(DamageStyle.Melee),
    };

    /// <summary>
    /// Done: writes the answers into the settings. <paramref name="element"/> reads a newly listed
    /// weapon's element (WeaponElementTracker). The loot profile itself is switched by the caller
    /// (the dashboard's picker). Starts nothing.
    /// </summary>
    public static void Apply(LegacyUiSettings s, FirstRunAnswers a, Func<int, string, (string Element, string Source)> element)
    {
        s.EnsureDefaultRule();
        s.MonsterRules[0].PreferredDamage = DamageName(a);

        var shown = WeaponChoices(a);
        if (shown.Count > 0)
        {
            var ids = shown.Select(w => w.Id).ToHashSet();
            var list = new List<ItemRule>();
            foreach (var w in shown.Where(w => w.Picked))
            {
                var rule = s.ItemRules.Find(r => r.Id == w.Id);
                if (rule == null)
                {
                    var (el, src) = element(w.Id, w.Name);
                    rule = new ItemRule { Id = w.Id, Name = w.Name, Element = el, ElementSource = src, Action = ItemRule.WeaponAction };
                }
                list.Add(rule);
            }
            list.AddRange(s.ItemRules.Where(r => !ids.Contains(r.Id)));
            s.ItemRules = list;
        }

        FillRange(a);
        s.MonsterRange = a.AttackYd;
        s.OutdoorHuntRange = a.HuntYd;

        if (AsksAmmo(a))
        {
            s.MakeAmmoWhenLow = a.MakeAmmo;
            if (a.MakeAmmo) s.EnableMissileCrafting = true;
        }

        if (a.Consumables.Count > 0)
        {
            static bool Same(FirstRunItem c, ConsumableRule r) => r.Id == c.Id || r.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase);
            var cons = s.ConsumableRules.Where(r => !a.Consumables.Any(c => !c.Picked && Same(c, r))).ToList();
            foreach (var c in a.Consumables.Where(c => c.Picked))
                if (!cons.Any(r => Same(c, r))) cons.Add(new ConsumableRule { Id = c.Id, Name = c.Name, Type = c.Type });
            s.ConsumableRules = cons;
            if (a.Consumables.Any(c => IsPotion(c.Type))) s.UsePotions = a.Consumables.Any(c => IsPotion(c.Type) && c.Picked);
        }

        if (a.AskBuff) s.EnableBuffing = a.Buff;
        s.EnableLooting = a.LootIdx > 0;
        if (a.LootIdx > 0)
        {
            s.EnableAutostack = a.Stack;
            s.EnableAutocram = a.Cram;
            s.EnableCombineSalvage = s.CombineBagsDuringSalvage = a.CombineSalvage;
            s.EnableManaTapping = a.ManaTap;
        }
        s.FirstRunSetupDone = true;
    }

    /// <summary>"Here's what I set": one plain line per change.</summary>
    public static List<string> Summary(FirstRunAnswers a, string[] lootNames)
    {
        static string YesNo(bool b) => b ? "yes" : "no";
        static string Names(IEnumerable<FirstRunItem> items) { var n = items.Select(i => i.Name).ToList(); return n.Count > 0 ? string.Join(", ", n) : "none"; }
        FillRange(a);
        var lines = new List<string> { "Fight with " + DamageName(a) };
        if (WeaponChoices(a).Count > 0) lines.Add("Use: " + Names(WeaponChoices(a).Where(w => w.Picked)));
        lines.Add($"Attack monsters within {a.AttackYd} yd");
        lines.Add($"Hunt for monsters out to {a.HuntYd} yd");
        if (AsksAmmo(a)) lines.Add("Make ammo when low: " + YesNo(a.MakeAmmo));
        if (a.Consumables.Count > 0) lines.Add("Kits and potions: " + Names(a.Consumables.Where(c => c.Picked)));
        if (a.AskBuff) lines.Add("Buff yourself: " + YesNo(a.Buff));
        if (a.LootIdx > 0)
        {
            lines.Add("Loot with " + (a.LootIdx < lootNames.Length ? lootNames[a.LootIdx] : "the current profile"));
            lines.Add("Stack items: " + YesNo(a.Stack));
            lines.Add("Move loot to side packs: " + YesNo(a.Cram));
            lines.Add("Combine salvage bags: " + YesNo(a.CombineSalvage));
            lines.Add("Drain loot into mana stones: " + YesNo(a.ManaTap));
        }
        else lines.Add("Looting: off");
        if (a.ProfileName.Length > 0) lines.Add($"Saved as profile \"{a.ProfileName}\"");
        return lines;
    }
}

/// <summary>The window. Render thread; Done and Skip hand the answers to the tick.</summary>
internal sealed class FirstRunSetupWindow
{
    public const string Title = "RynthAi setup##rynthai_firstrun";

    /// <summary>Draws it; returns true when Done or Skip was pressed (<paramref name="done"/> says which).</summary>
    public bool Render(FirstRunAnswers a, string[] lootNames, out bool done)
    {
        done = false;
        bool closed = false;
        float k = Math.Max(0.5f, Font(RynthUiFont.Ui11).FontSize / 11f);
        Vector2 display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(new Vector2(display.X / 2, display.Y / 3), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));

        ImGui.PushStyleColor(ImGuiCol.WindowBg, WithAlpha(Background, 0xF2));
        ImGui.PushStyleColor(ImGuiCol.TitleBg, Color(RynthUiColor.TitleBar));
        ImGui.PushStyleColor(ImGuiCol.TitleBgActive, Color(RynthUiColor.TitleBar));
        ImGui.PushStyleColor(ImGuiCol.Border, Accent);
        ImGui.PushStyleColor(ImGuiCol.Text, Text);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, Field);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10 * k, 8 * k));
        bool visible = ImGui.Begin(Title, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(6);
        if (!visible) { ImGui.End(); return false; }
        try
        {
            using (PushFont(RynthUiFont.Ui11))
            {
                ImGui.Dummy(new Vector2(300 * k, 0));
                DrawPage(a, lootNames, k);

                ImGui.Dummy(new Vector2(0, 6 * k));
                var pages = FirstRunSetup.Pages(a, lootNames.Length);
                bool first = a.Page == pages[0], last = a.Page == FirstRunPage.Summary;
                Vector2 p = ImGui.GetCursorScreenPos();
                float h = 22 * k, x = p.X;
                string next = last ? "Done" : "Next";
                if (!first)
                {
                    float bw = ButtonWidth("Back") + 12 * k;
                    if (Button("##fr_back", "Back", new Vector2(x, p.Y), new Vector2(bw, h), Text, ButtonFill)) FirstRunSetup.Step(a, lootNames.Length, -1);
                    x += bw + 6 * k;
                }
                float nw = ButtonWidth(next) + 12 * k;
                if (Button("##fr_next", next, new Vector2(x, p.Y), new Vector2(nw, h), Text, AccentFill))
                {
                    if (last) { done = true; closed = true; }
                    else FirstRunSetup.Step(a, lootNames.Length, +1);
                }
                x += nw + 6 * k;
                float sw = ButtonWidth("Skip setup") + 12 * k;
                if (Button("##fr_skip", "Skip setup", new Vector2(x, p.Y), new Vector2(sw, h), Text, ButtonFill)) closed = true;
                ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + h));
                ImGui.Dummy(new Vector2(x + sw - p.X, 2 * k));
                if (first) Label("(you can change this later in Settings)", Mute);
            }
        }
        finally { ImGui.End(); }
        return closed;
    }

    private static void DrawPage(FirstRunAnswers a, string[] lootNames, float k)
    {
        switch (a.Page)
        {
            case FirstRunPage.Fight:
                Label("How do you fight?", Accent);
                int fight = (int)a.Fight;
                for (int i = 0; i < FirstRunSetup.FightLabels.Length; i++)
                {
                    if (i > 0) ImGui.SameLine();
                    ImGui.RadioButton(FirstRunSetup.FightLabels[i] + "##fr_fight", ref fight, i);
                }
                a.Fight = (FightKind)fight;
                break;

            case FirstRunPage.Weapons:
                Label(a.Fight switch
                {
                    FightKind.Magic => "Which wands will you use?",
                    FightKind.Missile => "Which bows or thrown weapons will you use?",
                    _ => "Which weapons will you use?",
                }, Accent);
                foreach (var w in FirstRunSetup.WeaponChoices(a))
                    ImGui.Checkbox((w.Wielded ? w.Name + " (wielded)" : w.Name) + "##fr_w" + w.Id, ref w.Picked);
                break;

            case FirstRunPage.Range:
                Label("Attack monsters within", Accent);
                ImGui.SetNextItemWidth(240 * k);
                ImGui.SliderInt("##fr_attack", ref a.AttackYd, 5, 100, "%d yd");
                ImGui.Dummy(new Vector2(0, 4 * k));
                Label("Hunt for monsters out to", Accent);
                ImGui.SetNextItemWidth(240 * k);
                ImGui.SliderInt("##fr_hunt", ref a.HuntYd, 10, 300, "%d yd");
                break;

            case FirstRunPage.Ammo:
                Label("Make ammo from heads and shafts when low?", Accent);
                YesNo("##fr_ammo", ref a.MakeAmmo);
                break;

            case FirstRunPage.Heal:
                Label("Use these kits and potions", Accent);
                foreach (var c in a.Consumables)
                    ImGui.Checkbox(c.Name + "##fr_c" + c.Id, ref c.Picked);
                break;

            case FirstRunPage.Buffs:
                Label("Buff yourself?", Accent);
                YesNo("##fr_buff", ref a.Buff);
                break;

            case FirstRunPage.Loot:
                Label("Loot profile", Accent);
                int idx = Math.Clamp(a.LootIdx, 0, lootNames.Length - 1);
                ImGui.SetNextItemWidth(240 * k);
                ImGui.Combo("##fr_loot", ref idx, lootNames, lootNames.Length);
                a.LootIdx = idx;
                break;

            case FirstRunPage.Upkeep:
                Label("While looting", Accent);
                ImGui.Checkbox("Stack items that stack##fr_stack", ref a.Stack);
                ImGui.Checkbox("Move loot into side packs##fr_cram", ref a.Cram);
                ImGui.Checkbox("Combine salvage bags##fr_salv", ref a.CombineSalvage);
                ImGui.Checkbox("Drain loot into empty mana stones##fr_tap", ref a.ManaTap);
                break;

            case FirstRunPage.Summary:
                Label("Here's what I set", Accent);
                foreach (var line in FirstRunSetup.Summary(a, lootNames))
                    Label(line, Text);
                break;
        }
    }

    private static void YesNo(string id, ref bool value)
    {
        int v = value ? 0 : 1;
        ImGui.RadioButton("Yes" + id, ref v, 0);
        ImGui.SameLine();
        ImGui.RadioButton("No" + id, ref v, 1);
        value = v == 0;
    }
}
