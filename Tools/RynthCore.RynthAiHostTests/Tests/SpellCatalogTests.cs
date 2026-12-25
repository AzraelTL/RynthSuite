using System;
using System.IO;
using System.Linq;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// The Spells window's data and buff profiles: ACECustom's spell catalog (Combat\SpellCatalog.tsv),
// the buffing key a catalog spell maps to, profile files, and how buffing uses a chosen profile
// (its list replaces the built-in one; names without a tier ladder fall back to the spell family).
// Spell ids and levels below are read from the generated catalog.
internal static class SpellCatalogTests
{
    private const uint Player = 0x50000B01;
    private const uint STypeCreature = 31;

    // Catalog ids (ACECustom SpellCatalog-Full.csv).
    private const int StrengthSelfI = 2, StrengthSelfIII = 1329, StrengthSelfVI = 1332, StrengthOtherVI = 1337;
    private const int MightOfTheLugians = 2087, BladeBaneVI = 1562, IncantationOfBladeBane = 4393;
    private const int AuraOfBloodDrinkerSelfIII = 1613, ImpenetrabilityIncantation = 3980;
    private const int StrengthFamily = 1;

    public static void Register(Runner r)
    {
        r.Add("spell catalog: every ACECustom spell with school, level and target", CatalogLoads);
        r.Add("spell catalog: tier names strip to buffing's base names", StripTier);
        r.Add("spell catalog: Other, lore and item spells map to the ladder buffing casts", BuffKeys);
        r.Add("spell catalog: Item Enchantment buffs count as item spells", ItemSchool);
        r.Add("buff profile: save, list and load round-trip", ProfileRoundTrip);
        r.Add("buff profile: an id-only entry is filled in; a newer schema is refused", ProfileNormalizeAndSchema);
        r.Add("buff profile: a chosen profile replaces the built-in list (order kept, no disabled or duplicate lines)", ProfileReplacesList);
        r.Add("built-in buffs (R-20261119-195743-1993): Mana Conversion Mastery right after the four that raise casting skill, before the rest", ManaConversionEarly);
        r.Add("buff profile: a profile spell casts the best level known", ProfileResolvesTier);
        r.Add("buff profile: a name with no tier ladder falls back to its spell family", ProfileFamilyFallback);
        // Spotted by SilentKelpie (rynth PR #12); re-implemented here.
        r.Add("buffing: never a heal for health, stamina or mana, nor a dispel (list or profile); lasting boosts stay", BuffingNeverHealsOrDispels);
        r.Add("fellowship buffs: only with the setting on and in a fellowship; capped by the skill, never below the self level, refused levels passed over", FellowshipBuffs);
        r.Add("fellowship buffs: UseFellowshipBuffs defaults off, loads, saves, bridges, is in the settings map", FellowshipBuffsSetting);
        r.Add("buff profile: Loaded Files lists profiles, picks one by index, and the snapshot reports it", LoadedFilesPicker);
    }

    // ── Rig ─────────────────────────────────────────────────────────────────

    private static SpellCatalogEntry Spell(int id) =>
        SpellCatalog.Get(id) ?? throw new InvalidOperationException($"spell {id} missing from the catalog");

    /// <summary>A buff manager over FakeHost with the given buffed Creature skill and known spells.</summary>
    private static BuffManager NewBuffs(int buffedCreature, params int[] known)
    {
        FakeHost.Reset();
        foreach (int id in known) FakeHost.Spellbook.Add((uint)id);
        FakeHost.Skills[(Player, STypeCreature)] = (buffedCreature, 2);
        var host = FakeHost.Create();
        var settings = new LegacyUiSettings { EnableBuffing = true };
        var skills = new CharacterSkills(host);
        skills.SetPlayerId(Player);
        var spells = new SpellManager(host, settings);
        spells.InitializeNatively();
        spells.SetCharacterSkills(skills);
        var buffs = new BuffManager(host, settings, spells, new PlayerVitalsCache());
        buffs.SetCharacterSkills(skills);
        return buffs;
    }

    /// <summary>Runs <paramref name="body"/> with profile files in a fresh scratch folder.</summary>
    private static void WithProfileFolder(Action<string> body)
    {
        string folder = Path.Combine(Program.TempRoot, "BuffProfiles-" + Guid.NewGuid().ToString("N"));
        string? previous = BuffProfileStore.FolderOverride;
        BuffProfileStore.FolderOverride = folder;
        try { body(folder); }
        finally { BuffProfileStore.FolderOverride = previous; }
    }

    // ── Catalog ─────────────────────────────────────────────────────────────

    private static void CatalogLoads()
    {
        Check.True(SpellCatalog.IsLoaded, "the embedded catalog loads");
        Check.True(SpellCatalog.All.Count >= 6000, $"6000+ spells (got {SpellCatalog.All.Count})");
        foreach (string school in SpellCatalog.Schools)
            Check.True(SpellCatalog.All.Any(e => e.School == school), $"school present: {school}");
        Check.True(SpellCatalog.Effects.Contains("Buff"), "Buff is an effect");

        var s = Spell(StrengthSelfI);
        Check.Eq(s.Name, "Strength Self I", "id 2 is Strength Self I");
        Check.Eq(s.Level, 1, "level 1");
        Check.Eq(s.School, "Creature Enchantment", "Creature school");
        Check.True(s.IsSelf && s.IsBuff, "a Self buff");
        Check.Eq(s.FamilyId, StrengthFamily, "Strength family");
        Check.Eq(Spell(StrengthOtherVI).Target, "Other", "Strength Other VI targets Other");
        Check.Eq(SpellCatalog.GetByName("strength self vi")?.Id ?? 0, StrengthSelfVI, "name lookup ignores case");
        Check.True(SpellCatalog.Family(StrengthFamily).Count >= 16, "the Strength family has Self and Other ladders");
    }

    private static void StripTier()
    {
        Check.Eq(SpellCatalog.StripTier("Strength Self VI"), "Strength Self", "roman VI");
        Check.Eq(SpellCatalog.StripTier("Strength Self VIII"), "Strength Self", "roman VIII (not VII + I)");
        Check.Eq(SpellCatalog.StripTier("Strength Self IV"), "Strength Self", "roman IV (not V)");
        Check.Eq(SpellCatalog.StripTier("Incantation of Blade Bane"), "Blade Bane", "Incantation of");
        Check.Eq(SpellCatalog.StripTier("Aura of Blood Drinker Self III"), "Blood Drinker Self", "Aura of");
        Check.Eq(SpellCatalog.StripTier("Impenetrability Incantation"), "Impenetrability", "trailing Incantation");
        Check.Eq(SpellCatalog.StripTier("Might of the Lugians"), "Might of the Lugians", "lore names are unchanged");
    }

    private static void BuffKeys()
    {
        Check.Eq(SpellCatalog.BuffKeyFor(Spell(StrengthSelfVI)), "Strength Self", "a Self spell is its own ladder");
        Check.Eq(SpellCatalog.BuffKeyFor(Spell(StrengthOtherVI)), "Strength Self", "an Other spell casts the Self ladder");
        Check.Eq(SpellCatalog.BuffKeyFor(Spell(MightOfTheLugians)), "Strength Self", "a lore name casts its family's Self ladder");
        Check.Eq(SpellCatalog.BuffKeyFor(Spell(BladeBaneVI)), "Blade Bane", "an Item spell is its own ladder");
        Check.Eq(SpellCatalog.BuffKeyFor(Spell(IncantationOfBladeBane)), "Blade Bane", "the Incantation joins the Item ladder");
        Check.Eq(SpellCatalog.BuffKeyFor(Spell(AuraOfBloodDrinkerSelfIII)), "Blood Drinker Self", "weapon auras");
        Check.Eq(SpellCatalog.BuffKeyFor(Spell(ImpenetrabilityIncantation)), "Impenetrability", "Impenetrability Incantation");
    }

    private static void ItemSchool()
    {
        Check.True(SpellCatalog.IsItemSchoolBuff("Blade Bane VI"), "Blade Bane VI is an item spell");
        Check.True(SpellCatalog.IsItemSchoolBuff("Aura of Blood Drinker Self III"), "weapon auras are item spells");
        Check.False(SpellCatalog.IsItemSchoolBuff("Strength Self VI"), "Strength Self VI is not");
        Check.False(SpellCatalog.IsItemSchoolBuff("No Such Spell"), "unknown names are not");
        Check.Eq(SpellCatalog.SkillForSchool("Item Enchantment"), AcSkillType.ItemEnchantment, "Item school casts with Item Enchantment");
        Check.Eq(SpellCatalog.SkillForSchool("Life Magic"), AcSkillType.LifeMagic, "Life school casts with Life Magic");
    }

    // ── Profile files ───────────────────────────────────────────────────────

    private static void ProfileRoundTrip() => WithProfileFolder(folder =>
    {
        var profile = new BuffProfile { Name = "Mage: main", Notes = "test" };
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(StrengthOtherVI)));
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(BladeBaneVI)));
        profile.Entries[1].Enabled = false;

        string path = BuffProfileStore.PathFor(profile.Name);
        Check.Eq(Path.GetFileName(path), "Mage_ main.json", "':' is not allowed in a file name");
        BuffProfileStore.Save(profile, path);
        Check.False(File.Exists(path + ".tmp"), "no temp file left behind");
        Check.Eq(string.Join(",", BuffProfileStore.ListFileNames()), "Mage_ main.json", "the folder lists it");

        Check.True(BuffProfileStore.TryLoad(path, out var loaded, out string error), "loads: " + error);
        Check.Eq(loaded.Name, "Mage: main", "name kept");
        Check.Eq(loaded.Notes, "test", "notes kept");
        Check.Eq(loaded.Entries.Count, 2, "two entries");
        Check.Eq(loaded.Entries[0].SpellId, StrengthOtherVI, "spell id kept");
        Check.Eq(loaded.Entries[0].Key, "Strength Self", "buffing key kept");
        Check.Eq(loaded.Entries[0].School, "Creature Enchantment", "school kept");
        Check.False(loaded.Entries[1].Enabled, "disabled flag kept");

        Check.True(BuffProfileStore.Delete(path), "deletes");
        Check.Eq(BuffProfileStore.ListFileNames().Count, 0, "the folder is empty again");
    });

    private static void ProfileNormalizeAndSchema() => WithProfileFolder(folder =>
    {
        Directory.CreateDirectory(folder);
        string idOnly = Path.Combine(folder, "Hand Edited.json");
        File.WriteAllText(idOnly, "{\"Entries\":[{\"SpellId\":" + BladeBaneVI + "},{\"SpellId\":0}]}");
        Check.True(BuffProfileStore.TryLoad(idOnly, out var p, out string error), "an id-only file loads: " + error);
        Check.Eq(p.Name, "Hand Edited", "a blank name comes from the file name");
        Check.Eq(p.Entries.Count, 1, "an entry with neither id nor key is dropped");
        Check.Eq(p.Entries[0].Name, "Blade Bane VI", "name filled from the catalog");
        Check.Eq(p.Entries[0].Key, "Blade Bane", "key filled from the catalog");
        Check.Eq(p.Entries[0].School, "Item Enchantment", "school filled from the catalog");
        Check.Eq(p.Entries[0].Level, 6, "level filled from the catalog");
        Check.True(p.Entries[0].Enabled, "entries default to enabled");

        string newer = Path.Combine(folder, "Newer.json");
        File.WriteAllText(newer, "{\"Schema\":99,\"Entries\":[]}");
        Check.False(BuffProfileStore.TryLoad(newer, out _, out string why), "a newer schema is refused");
        Check.True(why.Contains("newer"), "and says why: " + why);
        Check.False(BuffProfileStore.TryLoad(Path.Combine(folder, "missing.json"), out _, out _), "a missing file is refused");
    });

    // ── Buffing with a profile ──────────────────────────────────────────────

    private static void ManaConversionEarly()
    {
        var list = NewBuffs(500).BuildBuiltInBuffList();
        Check.Eq(string.Join(",", list.Take(5)),
                 "Creature Enchantment Mastery,Focus Self,Willpower Self,Life Magic Mastery,Mana Conversion Mastery",
                 "the four that raise casting skill, then Mana Conversion Mastery (it cheapens the rest)");
        Check.Eq(list.IndexOf("Strength Self"), 5, "then the other creature buffs");
        Check.Eq(list.Count(b => b == "Mana Conversion Mastery"), 1, "once");
    }

    private static void ProfileReplacesList()
    {
        var buffs = NewBuffs(500);
        var builtIn = buffs.BuildBuiltInBuffList();
        Check.Eq(string.Join(",", buffs.BuildDynamicBuffList()), string.Join(",", builtIn), "no profile: the built-in list");

        var profile = new BuffProfile { Name = "test" };
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(BladeBaneVI)));
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(StrengthOtherVI)));
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(StrengthSelfIII)));   // same ladder as the line above
        var focus = BuffProfileStore.EntryFor(Spell(SpellCatalog.GetByName("Focus Self VI")!.Id));
        focus.Enabled = false;
        profile.Entries.Add(focus);
        buffs.ApplyBuffProfile(profile);

        Check.Eq(string.Join(",", buffs.BuildDynamicBuffList()), "Blade Bane,Strength Self", "profile order, one line per ladder, disabled skipped");
        Check.Eq(buffs.ActiveBuffProfileName, "test", "the active profile is named");
        Check.Eq(buffs.ActiveBuffProfileCount, 2, "two spells in use");
        Check.Eq(buffs.SkillFor("Blade Bane"), AcSkillType.ItemEnchantment, "the profile's school picks the casting skill");
    }

    private static void ProfileResolvesTier()
    {
        var buffs = NewBuffs(500, StrengthSelfI, StrengthSelfIII, StrengthSelfVI);
        var profile = new BuffProfile { Name = "test" };
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(StrengthOtherVI)));
        buffs.ApplyBuffProfile(profile);
        Check.Eq(buffs.FindBestSpellId("Strength Self", buffs.SkillFor("Strength Self")), StrengthSelfVI,
            "Strength Other VI in the profile casts the best Strength Self known (VI)");
    }

    private static void ProfileFamilyFallback()
    {
        // A server-custom line: its base name has no tier ladder, only its family is known.
        var custom = new BuffProfileEntry
        {
            SpellId = StrengthSelfI, Name = "Custom Strength", Key = "Custom Strength",
            FamilyId = StrengthFamily, School = "Creature Enchantment", Target = "Self", Level = 1,
        };
        var profile = new BuffProfile { Name = "custom" };
        profile.Entries.Add(custom);

        var buffs = NewBuffs(500, StrengthSelfIII, MightOfTheLugians);
        buffs.ApplyBuffProfile(profile);
        Check.Eq(buffs.FindBestSpellId("Custom Strength", AcSkillType.CreatureEnchantment), MightOfTheLugians,
            "skill 500: the family's highest known level (Might of the Lugians, 7)");

        buffs = NewBuffs(250, StrengthSelfIII, MightOfTheLugians);
        buffs.ApplyBuffProfile(profile);
        Check.Eq(buffs.FindBestSpellId("Custom Strength", AcSkillType.CreatureEnchantment), StrengthSelfIII,
            "skill 250 (tier 5): capped below 7, so Strength Self III");

        buffs = NewBuffs(500);
        buffs.ApplyBuffProfile(profile);
        Check.Eq(buffs.FindBestSpellId("Custom Strength", AcSkillType.CreatureEnchantment), 0,
            "cold spellbook: no guess for a name without a ladder");
    }

    // ── Loaded Files (engine picker → RynthPluginSelectProfile kind 4) ─────

    private static void LoadedFilesPicker() => WithProfileFolder(folder =>
    {
        foreach (string name in new[] { "Beta", "Alpha" })
        {
            var p = new BuffProfile { Name = name };
            p.Entries.Add(BuffProfileStore.EntryFor(Spell(StrengthSelfVI)));
            BuffProfileStore.Save(p, BuffProfileStore.PathFor(name));
        }

        FakeHost.Reset();
        var dash = new LegacyDashboardRenderer(FakeHost.Create());
        dash.RefreshBuffProfileFiles();

        using (var doc = System.Text.Json.JsonDocument.Parse(dash.BuildSnapshotJson()))
        {
            var root = doc.RootElement;
            string list = string.Join(",", root.GetProperty("buffProfiles").EnumerateArray().Select(e => e.GetString()));
            Check.Eq(list, "Built-in,Alpha.json,Beta.json", "Built-in first, then the files sorted");
            Check.Eq(root.GetProperty("currentBuffName").GetString(), "Built-in", "no profile chosen yet");
            Check.Eq(root.GetProperty("selectedBuffIdx").GetInt32(), 0, "Built-in selected");
        }

        dash.SelectProfileAtIndex(4, 2);
        Check.Eq(dash.Settings.CurrentBuffProfilePath, Path.Combine(folder, "Beta.json"), "index 2 picks Beta");
        using (var doc = System.Text.Json.JsonDocument.Parse(dash.BuildSnapshotJson()))
        {
            Check.Eq(doc.RootElement.GetProperty("currentBuffName").GetString(), "Beta", "the snapshot names it");
            Check.Eq(doc.RootElement.GetProperty("selectedBuffIdx").GetInt32(), 2, "and selects it");
        }

        dash.SelectProfileAtIndex(4, 99);
        Check.Eq(dash.Settings.CurrentBuffProfilePath, Path.Combine(folder, "Beta.json"), "an out-of-range index changes nothing");
        dash.SelectProfileAtIndex(4, 0);
        Check.Eq(dash.Settings.CurrentBuffProfilePath, "", "index 0 goes back to the built-in list");
    });

    private static void BuffingNeverHealsOrDispels()
    {
        SpellCatalog.EnsureLoaded();
        int Named(string n) => SpellCatalog.GetByName(n)?.Id ?? 0;
        foreach (string n in new[] { "Heal Self VI", "Revitalize Self VI", "Mana Boost Self VI", "Stamina to Mana Self VI",
                                     "Incantation of Heal Self", "Evaporate All Magic Other" })
        {
            Check.True(Named(n) != 0, $"{n} is in the catalog");
            Check.False(BuffManager.IsLastingBuff(Named(n)), $"{n} is never cast as a buff");
        }
        int dispels = 0;
        foreach (var c in SpellCatalog.All)
            if (c.FamilyName.Contains("Dispel", StringComparison.OrdinalIgnoreCase))
            {
                dispels++;
                if (BuffManager.IsLastingBuff(c.Id)) Check.True(false, $"dispel {c.Name} ({c.Id}) counted as a buff");
            }
        Check.True(dispels > 10, $"every dispel in the catalog is refused ({dispels})");
        foreach (string n in new[] { "Strength Self VI", "Regeneration Self VI", "Rejuvenation Self VI", "Mana Renewal Self VI",
                                     "Blade Bane VI", "Aura of Blood Drinker Self VI" })
            Check.True(BuffManager.IsLastingBuff(Named(n)), $"{n} stays a buff");

        // Void damage-over-time spells and Festering Curse are cast on a monster: debuffs, never buffs
        // (ACECustom labels them Buff; the catalog files them as Debuff, 2026-12-17).
        foreach (string n in new[] { "Destructive Curse VII", "Incantation of Destructive Curse", "Festering Curse I",
                                     "Corrosion VII", "Incantation of Corruption" })
        {
            Check.True(Named(n) != 0, $"{n} is in the catalog");
            Check.True(Spell(Named(n)).IsDebuff && !Spell(Named(n)).IsBuff, $"{n} is a debuff");
            Check.False(BuffManager.IsLastingBuff(Named(n)), $"{n} is never cast as a buff");
        }
        Check.False(SpellCatalog.All.Any(e => e.IsBuff && (e.FamilyName.StartsWith("NetherDamageOverTime", StringComparison.Ordinal)
                        || e.FamilyName == "NetherDamageHealingReductionRaising")), "no damage-over-time family is left filed as Buff");

        // A spell the catalog doesn't know goes by name.
        foreach (string n in new[] { "Heal Self IX", "Mana to Health Other II", "Extinguish All Magic Self", "Dispel Creature" })
            Check.True(BuffManager.IsVitalOrDispelName(n), $"by name: {n} is a heal or dispel");
        foreach (string n in new[] { "Mana Renewal Self IX", "Regeneration Other", "Strength Self", "" })
            Check.False(BuffManager.IsVitalOrDispelName(n), $"by name: '{n}' is not");

        // The built-in list, every spell known at skill 500: none of these is ever picked.
        var all = new System.Collections.Generic.List<int>();
        foreach (var c in SpellCatalog.All) all.Add(c.Id);
        var buffs = NewBuffs(500, all.ToArray());
        foreach (string buff in buffs.BuildBuiltInBuffList())
        {
            int id = buffs.FindBestSpellId(buff, buffs.SkillFor(buff));
            if (id != 0 && !BuffManager.IsLastingBuff(id)) Check.True(false, $"built-in {buff} resolved to a heal or dispel ({id})");
        }

        // A profile that names Mana Boost and Heal Self: left out, and logged once.
        buffs = NewBuffs(500, all.ToArray());
        var profile = new BuffProfile { Name = "heals" };
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(Named("Mana Boost Self VI"))));
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(Named("Heal Self VI"))));
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(Named("Regeneration Self VI"))));
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(StrengthSelfVI)));
        buffs.ApplyBuffProfile(profile);
        Check.Eq(buffs.ActiveBuffProfileCount, 2, "only the two buffs are in use");
        Check.False(buffs.BuildDynamicBuffList().Any(b => b.Contains("Mana Boost") || b.Contains("Heal Self")), "the heals are not in the list");
        Check.True(FakeHost.Logs.Any(l => l.Contains("left out") && l.Contains("Mana Boost Self VI") && l.Contains("Heal Self VI")), "logged what was left out");
        Check.Eq(buffs.FindBestSpellId("Mana Boost Self", AcSkillType.LifeMagic), 0, "and the picker never resolves Mana Boost for buffing");
    }

    private const int GreaterEmpoweringConclave = 3177, SuperiorEmpoweringConclave = 3178;

    private static void FellowshipBuffs()
    {
        SpellCatalog.EnsureLoaded();
        Check.True(BuffManager.IsFellowshipSpell(Spell(SuperiorEmpoweringConclave)), "Superior Empowering the Conclave is a fellowship spell");
        Check.False(BuffManager.IsFellowshipSpell(Spell(MightOfTheLugians)), "Might of the Lugians is not");
        Check.Eq(Spell(SuperiorEmpoweringConclave).FamilyId, StrengthFamily, "same family as Strength Self");

        bool inFellow = true;
        BuffManager Rig(int buffed, bool on, params int[] known)
        {
            var b = NewBuffs(buffed, known);
            Settings(b).UseFellowshipBuffs = on;
            b.InFellowship = () => inFellow;
            return b;
        }
        int Pick(BuffManager b) => b.FindBestSpellId("Strength Self", AcSkillType.CreatureEnchantment);

        int[] all = { StrengthSelfVI, MightOfTheLugians, GreaterEmpoweringConclave, SuperiorEmpoweringConclave };
        Check.Eq(Pick(Rig(500, on: false, all)), MightOfTheLugians, "setting off: the self buff");
        Check.Eq(Pick(Rig(500, on: true, all)), SuperiorEmpoweringConclave, "on, in a fellowship, skill 500: the level-7 fellowship version");
        inFellow = false;
        Check.Eq(Pick(Rig(500, on: true, all)), MightOfTheLugians, "solo: never");
        inFellow = true;
        Check.Eq(Pick(Rig(300, on: true, all)), GreaterEmpoweringConclave, "skill 300 (tier 6): the level-6 fellowship version, as the self buff is VI");
        Check.Eq(Pick(Rig(500, on: true, StrengthSelfVI, MightOfTheLugians, GreaterEmpoweringConclave)), MightOfTheLugians,
            "only a lower fellowship level known: the self buff (never weaker)");
        Check.Eq(Pick(Rig(500, on: true, StrengthSelfVI, MightOfTheLugians)), MightOfTheLugians, "no fellowship version known: the self buff");

        var refused = Rig(500, on: true, all);
        Spells(refused).MarkNoComponents(SuperiorEmpoweringConclave);
        Check.Eq(Pick(refused), MightOfTheLugians, "the fellowship level refused for components: the self buff (the lower fellowship level is weaker)");

        // A buff profile goes through the same picker; its family fallback never picks a fellowship spell itself.
        var prof = Rig(500, on: false, all);
        var profile = new BuffProfile { Name = "fellow" };
        profile.Entries.Add(BuffProfileStore.EntryFor(Spell(StrengthOtherVI)));
        prof.ApplyBuffProfile(profile);
        Check.Eq(Pick(prof), MightOfTheLugians, "profile, setting off: the self buff");
        Settings(prof).UseFellowshipBuffs = true;
        Check.Eq(Pick(prof), SuperiorEmpoweringConclave, "profile, setting on: the fellowship version");

        // The fellowship version's level is the catalog's, not the name's (no numeral in its name).
        Check.Eq(BuffManager.GetSpellLevel(SpellTableStub.GetById(SuperiorEmpoweringConclave)!), 7, "Superior Empowering the Conclave is level 7");
        int volition = SpellCatalog.GetByName("Superior Volition of the Conclave")!.Id;
        Check.Eq(BuffManager.GetSpellLevel(SpellTableStub.GetById(volition)!), 7, "Superior Volition of the Conclave is 7, not V");
    }

    private static LegacyUiSettings Settings(BuffManager b) =>
        (LegacyUiSettings)typeof(BuffManager).GetField("_settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(b)!;

    private static SpellManager Spells(BuffManager b) =>
        (SpellManager)typeof(BuffManager).GetField("_spellManager", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(b)!;

    private static void FellowshipBuffsSetting()
    {
        Check.False(new LegacyUiSettings().UseFellowshipBuffs, "a new profile: off");
        var on = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(new LegacyUiSettings { UseFellowshipBuffs = true }, RynthAiJsonContext.Default.LegacyUiSettings),
            RynthAiJsonContext.Default.LegacyUiSettings);
        Check.True(on != null && on.UseFellowshipBuffs, "on is saved and loaded");
        var copy = typeof(LegacyDashboardRenderer).GetMethod("CopySettings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var dst = new LegacyUiSettings();
        copy.Invoke(null, new object[] { new LegacyUiSettings { UseFellowshipBuffs = true }, dst });
        Check.True(dst.UseFellowshipBuffs, "a profile with it on loads on");

        var payload = System.Text.Json.JsonSerializer.Deserialize("{\"PatrolOnLogin\":false}", RynthAiJsonContext.Default.SettingsBridgePayload);
        Check.True(payload != null && payload.UseFellowshipBuffs == null, "an older engine's payload has no value");
        var s = new LegacyUiSettings { UseFellowshipBuffs = true };
        var dash = (LegacyDashboardRenderer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
        typeof(LegacyDashboardRenderer).GetField("_profileLoaded", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(dash, true);
        typeof(LegacyDashboardRenderer).GetField("_settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(dash, s);
        typeof(LegacyDashboardRenderer).GetField("_advancedSettingsUi", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(dash, new LegacyAdvancedSettingsUi(s));
        var sent = System.Text.Json.JsonSerializer.Deserialize(dash.BuildSettingsJson(), RynthAiJsonContext.Default.SettingsBridgePayload);
        Check.True(sent != null && sent.UseFellowshipBuffs == true, "sent to the engine face");
        dash.ApplySettingsJson("{\"PatrolOnLogin\":false}");
        Check.True(s.UseFellowshipBuffs, "a save without the field leaves it on");
        dash.ApplySettingsJson("{\"UseFellowshipBuffs\":false}");
        Check.False(s.UseFellowshipBuffs, "a save with it off turns it off");

        var live = new LegacyUiSettings();
        var map = ExpressionTests.Engine(settings: live).BuildSettingsMapPublic();
        Check.True(map.TryGetValue("UseFellowshipBuffs", out var entry), "in the settings map");
        Check.Eq(entry.Get(), "0", "reads off");
        entry.Set("1");
        Check.True(live.UseFellowshipBuffs, "and sets on");
    }
}
