using System;

namespace RynthCore.Plugin.RynthAi;

/// <summary>
/// Where a weapon aura's timer comes from (a 2026-12-17 #rynthsuite Discord ask).
///
/// Blood Drinker, Hermetic Link, Heart Seeker, Defender, Swift Killer and Spirit Drinker are cast on
/// the weapon on older-era servers: nothing shows in the player's enchantments, so the buff manager
/// keeps its own item timer from the cast line. On later-era servers they are "Aura of ..." spells
/// that land on the PLAYER with a real duration, which the live enchantment read shows like any
/// other player buff. Whichever the server does is read, never configured:
///   - the family is in the live read (or was, this session / on this character): the player's own
///     enchantments decide on/off and expiry, like every player buff;
///   - it never was: the item timer decides, as before.
/// </summary>
internal static class WeaponAuraRules
{
    /// <summary>
    /// After a cast the live read may not show the aura yet; for this long the cast's item timer still
    /// counts, so a freshly cast aura is not cast again before the registry catches up.
    /// </summary>
    public const double JustCastGraceSeconds = 45;

    private static readonly string[] Names =
    {
        "Blood Drinker", "Aura of Infected Caress",
        "Hermetic Link", "Aura of Mystic's Blessing",
        "Heart Seeker", "Aura of Elysa's Sight",
        "Spirit Drinker", "Aura of Infected Spirit Carress", "Aura of Infected Spirit Caress",
        "Swift Killer", "Aura of Atlan's Alacrity",
        "Defender", "Aura of Cragstone's Will",
    };

    /// <summary>True for a spell of one of the six weapon aura families (any tier, either name form).</summary>
    public static bool IsWeaponAura(string spellName)
    {
        if (string.IsNullOrEmpty(spellName)) return false;
        foreach (string n in Names)
            if (spellName.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    /// <summary>
    /// True when the family is judged from the player's live enchantments, false when from the weapon's
    /// item timer.
    /// </summary>
    /// <param name="isWeaponAura">The spell is one of the six aura families.</param>
    /// <param name="onPlayerNow">The player's timers hold the family now (live read).</param>
    /// <param name="seenOnPlayer">A live read has shown the family on the player this session or before on this character.</param>
    /// <param name="secondsSinceItemCast">Seconds since the item timer's cast, null with none.</param>
    public static bool UsePlayerEnchantments(bool isWeaponAura, bool onPlayerNow, bool seenOnPlayer, double? secondsSinceItemCast)
    {
        if (!isWeaponAura) return false;
        if (onPlayerNow) return true;
        if (!seenOnPlayer) return false;                       // an older-era server: the weapon carries it
        // Seen on the player before but not there now: gone (expired, dispelled, death) - unless it was
        // only just cast and the live read hasn't caught up.
        return !(secondsSinceItemCast is double s && s >= 0 && s < JustCastGraceSeconds);
    }
}
