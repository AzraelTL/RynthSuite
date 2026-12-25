// The buff bot casts on another player, so a self buff is swapped for its other-cast version of the
// same family and level, found in the spell data (SpellDatabase):
//   1. the same name with "Self" read as "Other" ("Strength Self VI" -> "Strength Other VI",
//      "Incantation of Armor Self" -> "Incantation of Armor Other");
//   2. else (the level 7 lore names: "Might of the Lugians" -> "Might of the 5 Mules", "Aura of
//      Defense" -> "Web of Defense") the spell with the same category, power and components that
//      isn't self-only.
// Item spells (Impenetrability, the banes) and fellowship spells have no version for one player and
// are left out. A spell that is already cast on others is kept.
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RynthCore.Plugin.RynthAi.BuffBot;

internal static class BuffBotSpells
{
    private static readonly Regex SelfWord = new(@"\bSelf\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// The other-cast version of <paramref name="spellId"/>, 0 when there is none.
    /// <paramref name="usable"/> (the character knows it, say) picks among several; null takes the first.
    /// </summary>
    public static int OtherVersionOf(int spellId, Func<int, bool>? usable = null)
    {
        if (spellId <= 0 || !SpellDatabase.HasSpell(spellId)) return 0;
        if (!SpellDatabase.IsSelfOnly(spellId))
            return CastsOnOthers(spellId) && Ok(spellId, usable) ? spellId : 0;

        string name = SpellDatabase.GetSpellName(spellId);
        if (SelfWord.IsMatch(name))
        {
            foreach (int id in SpellDatabase.IdsByName(SelfWord.Replace(name, "Other", 1)))
                if (CastsOnOthers(id) && Ok(id, usable)) return id;
        }

        if (!SpellDatabase.TryGetCategoryAndPower(spellId, out int category, out int power) || category == 0) return 0;
        string formula = SpellDatabase.Formula(spellId);
        foreach (int id in SpellDatabase.IdsInCategory(category))
        {
            if (id == spellId || !CastsOnOthers(id)) continue;
            if (!SpellDatabase.TryGetCategoryAndPower(id, out _, out int p) || p != power) continue;
            if (formula.Length > 0 && !string.Equals(SpellDatabase.Formula(id), formula, StringComparison.OrdinalIgnoreCase)) continue;
            if (Ok(id, usable)) return id;
        }
        return 0;
    }

    /// <summary>True for a spell cast on another creature: not self-only, not on an item, not on a fellowship.</summary>
    public static bool CastsOnOthers(int spellId)
    {
        if (SpellDatabase.IsSelfOnly(spellId)) return false;
        SpellCatalog.EnsureLoaded();
        SpellCatalogEntry? c = SpellCatalog.Get(spellId);
        if (c == null) return SpellDatabase.GetSpellName(spellId).Contains(" Other", StringComparison.OrdinalIgnoreCase);
        return c.Target.Equals("Other", StringComparison.OrdinalIgnoreCase)
               && !c.Description.Contains("fellowship member", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Ok(int id, Func<int, bool>? usable)
    {
        if (usable == null) return true;
        try { return usable(id); }
        catch { return false; }
    }

    /// <summary>
    /// The other-cast ids for <paramref name="selfIds"/>, in order, without repeats (two buffs of a
    /// family give one); <paramref name="missing"/> names what has no version.
    /// </summary>
    public static List<int> OtherVersions(IEnumerable<int> selfIds, Func<int, bool>? usable, out List<string> missing)
    {
        var ids = new List<int>();
        missing = new List<string>();
        foreach (int self in selfIds)
        {
            if (self <= 0) continue;
            int other = OtherVersionOf(self, usable);
            if (other == 0) { missing.Add(SpellDatabase.GetSpellNameOrId(self)); continue; }
            if (!ids.Contains(other)) ids.Add(other);
        }
        return ids;
    }
}
