// ============================================================================
//  The monster location tracker's gate (2026-12-11): is a newly classified creature a monster
//  whose spot is worth keeping? Pure: RynthAiPlugin.MobLocations.cs reads the facts from the
//  engine, this decides. Wait = ask again on a later tick (a name, wcid, position or the dungeon
//  answer not readable yet); the plugin gives up on an object that keeps waiting.
// ============================================================================

namespace RynthCore.Plugin.RynthAi.CreatureData;

internal enum MobGateVerdict { Record, Skip, Wait }

/// <summary>What the engine says about one object. Null = it can't tell (yet).</summary>
internal readonly record struct MobSightFacts(
    bool HasName,
    bool HasWcid,
    bool IsPlayerOrPet,
    bool? Attackable,
    // PublicWeenieDesc bitfield; null when unreadable.
    uint? Bitfield,
    // PropertyInt 134 PlayerKillerStatus; null when unreadable.
    int? PkStatus,
    // CreatureType; 0 = not known.
    int CreatureType,
    bool HasPosition,
    // In a dungeon; null while the cell data that tells isn't loaded.
    bool? InDungeon);

internal static class MobLocationGate
{
    // PublicWeenieDesc bitfield flags.
    public const uint BfPlayer = 0x8, BfAttackable = 0x10, BfVendor = 0x200, BfDoor = 0x1000, BfCorpse = 0x2000,
        BfLifestone = 0x4000, BfPortal = 0x40000;
    // Flags no monster has: players, vendors, doors, corpses, lifestones, portals.
    public const uint NotAMonster = BfPlayer | BfVendor | BfDoor | BfCorpse | BfLifestone | BfPortal;
    // PlayerKillerStatus.Protected: the town's people and quest givers (monsters are NPK, 2).
    public const int PkProtected = 1;

    public static MobGateVerdict Decide(in MobSightFacts f)
    {
        if (!f.HasName || !f.HasWcid) return MobGateVerdict.Wait;
        if (f.IsPlayerOrPet) return MobGateVerdict.Skip;
        if (f.Bitfield is uint bf && bf != 0)
        {
            if ((bf & NotAMonster) != 0) return MobGateVerdict.Skip;
            if ((bf & BfAttackable) == 0) return MobGateVerdict.Skip;   // an NPC
        }
        if (f.Attackable == false) return MobGateVerdict.Skip;
        // Nothing says it can be fought: neither the game's own check nor the bitfield.
        if (f.Attackable == null && (f.Bitfield is not uint b2 || (b2 & BfAttackable) == 0)) return MobGateVerdict.Wait;
        if (f.PkStatus == PkProtected) return MobGateVerdict.Skip;
        if (!CreatureTypeNames.IsHuntMobType(f.CreatureType)) return MobGateVerdict.Skip;
        if (!f.HasPosition) return MobGateVerdict.Wait;
        if (f.InDungeon == null) return MobGateVerdict.Wait;   // never guess "dungeon"
        return MobGateVerdict.Record;
    }
}
