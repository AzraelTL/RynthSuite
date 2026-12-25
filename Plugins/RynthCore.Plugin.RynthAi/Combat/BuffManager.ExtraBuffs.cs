using System;
using System.Collections.Generic;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Extra Buff Spells and Blacklisted Buff Families (2026-12-12, the Classic look's Buffs tab), laid
/// over whichever list buffing uses (the built-in list or the chosen buff profile):
///   - each extra spell joins the end of the list as its buffing key ("Strength Self"), resolved to
///     the best level of its family the character knows, like a buff profile's spells; one whose
///     family is already in the list, or a heal, dispel or debuff, is left out;
///   - a buff whose spell family is blacklisted leaves the list (never cast, never waited on), and
///     FindBestSpellId refuses a blacklisted family too (a fellowship version, a profile fallback).
/// Both lists are the settings' (LegacyUiSettings.ExtraBuffSpellIds / BlacklistedBuffFamilies),
/// replaced rather than edited, so a new list is noticed by reference. Pump thread.
/// </summary>
public partial class BuffManager
{
    private List<int>? _extraIdsSeen;
    private readonly Dictionary<string, BuffProfileEntry> _extraByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _extraKeys = new();
    // Buffing key -> spell family, for the blacklist. Only found families are kept (0 is asked again).
    private readonly Dictionary<string, int> _familyByKey = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The extra spells' buffing keys in use (tests, status).</summary>
    internal IReadOnlyList<string> ExtraBuffKeys
    {
        get { SyncExtraBuffs(); return _extraKeys; }
    }

    /// <summary>Positive values, each once, in their first order (a settings list from a file or the engine).</summary>
    internal static List<int> DistinctPositive(List<int>? source)
    {
        var list = new List<int>();
        if (source == null) return list;
        foreach (int v in source)
            if (v > 0 && !list.Contains(v)) list.Add(v);
        return list;
    }

    private void SyncExtraBuffs()
    {
        List<int> ids = _settings.ExtraBuffSpellIds;
        if (ReferenceEquals(ids, _extraIdsSeen)) return;
        _extraIdsSeen = ids;
        _extraByKey.Clear();
        _extraKeys.Clear();
        if (ids.Count == 0) return;

        SpellCatalog.EnsureLoaded(m => _host.Log(m));
        var left = new List<string>();
        foreach (int id in ids)
        {
            SpellCatalogEntry? c = SpellCatalog.Get(id);
            if (c == null) { left.Add($"spell {id} (not in the spell catalog)"); continue; }
            if (!IsLastingBuff(id)) { left.Add($"{c.Name} (a heal, dispel or debuff, not a buff)"); continue; }
            BuffProfileEntry e = BuffProfileStore.EntryFor(c);
            if (e.Key.Length == 0 || _extraByKey.ContainsKey(e.Key)) continue;
            _extraByKey[e.Key] = e;
            _extraKeys.Add(e.Key);
        }
        _host.Log($"[RynthAi] Extra Buff Spells: {_extraKeys.Count} ({string.Join(", ", _extraKeys)})"
                  + (left.Count > 0 ? $"; left out {string.Join(", ", left)}" : ""));
    }

    /// <summary><paramref name="list"/> with the extra spells added and the blacklisted families taken out.</summary>
    private List<string> WithExtrasAndBlacklist(List<string> list)
    {
        SyncExtraBuffs();
        if (_extraKeys.Count > 0)
        {
            var families = new HashSet<int>();
            foreach (string k in list)
            {
                int f = FamilyOfBuff(k);
                if (f != 0) families.Add(f);
            }
            foreach (string k in _extraKeys)
            {
                if (list.Exists(b => b.Equals(k, StringComparison.OrdinalIgnoreCase))) continue;
                int f = _extraByKey[k].FamilyId;
                // One cast per family: two buffs of one family would replace each other forever.
                if (f != 0 && !families.Add(f)) continue;
                list.Add(k);
            }
        }
        if (_settings.BlacklistedBuffFamilies.Count > 0)
            list.RemoveAll(k => IsFamilyBlacklisted(FamilyOfBuff(k)));
        return list;
    }

    internal bool IsFamilyBlacklisted(int family)
    {
        if (family == 0) return false;
        foreach (int f in _settings.BlacklistedBuffFamilies)
            if (f == family) return true;
        return false;
    }

    /// <summary>
    /// The spell family of a buffing key: a profile or extra spell's own, else the catalog's spell for the
    /// name ("Strength Self" -> Strength Self I; "Alchemy Mastery" -> Alchemy Mastery Self I), else the
    /// family of the spell the character would cast for it. 0 when nothing says.
    /// </summary>
    internal int FamilyOfBuff(string key)
    {
        if (_profileByKey.TryGetValue(key, out var p) && p.FamilyId != 0) return p.FamilyId;
        if (_extraByKey.TryGetValue(key, out var x) && x.FamilyId != 0) return x.FamilyId;
        if (_familyByKey.TryGetValue(key, out int known)) return known;

        SpellCatalog.EnsureLoaded(m => _host.Log(m));
        int family = (BuffProfileStore.CatalogSpellForBaseName(key)
                      ?? BuffProfileStore.CatalogSpellForBaseName(key + " Self"))?.FamilyId ?? 0;
        if (family == 0)
        {
            int id = _spellManager.GetDynamicSelfBuffId(key, SkillFor(key), LevelLacksComponents);
            family = id != 0 ? FamilyOfSpell(id) : 0;
        }
        if (family != 0) _familyByKey[key] = family;
        return family;
    }

    /// <summary>A spell's family: the catalog's, else the client spell table's. 0 when unknown.</summary>
    internal static int FamilyOfSpell(int spellId)
    {
        if (spellId <= 0) return 0;
        SpellCatalog.EnsureLoaded();
        SpellCatalogEntry? c = SpellCatalog.Get(spellId);
        if (c != null && c.FamilyId != 0) return c.FamilyId;
        try { return SpellTableStub.GetById(spellId)?.Family ?? 0; }
        catch { return 0; }   // the client spell table isn't reachable (host tests)
    }
}
