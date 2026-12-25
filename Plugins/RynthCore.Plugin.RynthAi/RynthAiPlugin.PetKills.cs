// RynthAiPlugin.PetKills.cs - A pet's kill is its owner's kill for looting.
//
// The corpse says "Killed by <pet name>." while the server gives the loot right to the pet's owner, so
// My Kills Only passed by every corpse your pet finished, and Fellowship Kills a fellow's pet's.
//
// Pets are remembered by name while they are out (PropertyInstanceId PetOwner 44), so a corpse looked
// at after the pet is gone still counts. Summons of one kind share a name: the owner kept for a name is
// you before a fellow before anyone else. So a stranger's same-named pet's kill can read as yours: the
// server refuses that open and the corpse is set aside for good (RynthAiPlugin.LootRights.cs), and
// nothing is learned about the fellowship's sharing from a pet's kill.
using System;
using System.Collections.Generic;
using System.Linq;

namespace RynthCore.Plugin.RynthAi;

public sealed partial class RynthAiPlugin
{
    private const int PetOwnerOther = 0, PetOwnerFellow = 1, PetOwnerSelf = 2;
    private const long PetScanEveryMs = 1000;   // a scan reads PetOwner on every landscape object

    private readonly Dictionary<string, (string Owner, int Rank)> _petOwnerByName = new(StringComparer.OrdinalIgnoreCase);
    private long _petScanAt;

    private void ForgetPetOwners()
    {
        _petOwnerByName.Clear();
        _petScanAt = 0;
    }

    /// <summary>Remembers the owner of every pet that is out, at most once every <see cref="PetScanEveryMs"/>.</summary>
    private void NotePetsOnLandscape()
    {
        WorldObjectCache? cache = _objectCache;
        long now = CorpseNowMs;
        if (cache == null || (_petScanAt != 0 && now - _petScanAt < PetScanEveryMs)) return;
        _petScanAt = now;
        // GetLandscapeObjects, not GetLandscape: not every pet is filed as a creature.
        foreach (WorldObject o in cache.GetLandscapeObjects())
        {
            if (o.ObjectClass == AcObjectClass.Corpse || string.IsNullOrWhiteSpace(o.Name)) continue;
            if (!Host.TryGetObjectInstanceIdProperty(unchecked((uint)o.Id), PropIidPetOwner, out uint owner) || owner == 0)
                continue;
            string key = NormalizeCharName(o.Name);
            var (name, rank) = PetOwnerOf(owner);
            if (key.Length == 0 || name.Length == 0) continue;
            if (_petOwnerByName.TryGetValue(key, out var kept) && kept.Rank > rank) continue;
            _petOwnerByName[key] = (name, rank);
        }
    }

    private (string Name, int Rank) PetOwnerOf(uint owner)
    {
        if (owner == _playerId) return (GetPlayerNameForLootOwnership(), PetOwnerSelf);
        // A fellow is known by id even when out of sight.
        string fellow = _fellowshipTracker?.GetMembers().FirstOrDefault(m => m.Id == unchecked((int)owner)).Name ?? "";
        if (fellow.Length > 0) return (fellow, PetOwnerFellow);
        return (Host.TryGetObjectName(owner, out string name) ? name : "", PetOwnerOther);
    }

    /// <summary>Who the loot right goes to: the owner when <paramref name="killerName"/> is a pet's name, else the name itself.</summary>
    internal string KillerForLootRights(string killerName)
    {
        string key = NormalizeCharName(killerName);
        if (key.Length == 0) return killerName;
        // You and your fellows are players, never pets.
        if (key.Equals(NormalizeCharName(GetPlayerNameForLootOwnership()), StringComparison.OrdinalIgnoreCase)
            || _fellowshipTracker?.IsMember(key) == true)
            return killerName;
        if (!_petOwnerByName.ContainsKey(key)) NotePetsOnLandscape();   // it may have come out since the last scan
        if (_petOwnerByName.TryGetValue(key, out var pet)) return pet.Owner;
        // A pet never seen out, or whose owner the client can't say: its name says it when the owner is you or a fellow
        // ("Alice's Golem", 2026-12-18). Anyone else's, or a monster named that way, stays as it is.
        string owner = PetOwnerName(killerName);
        return owner.Length > 0
            && (NormalizeCharName(owner).Equals(NormalizeCharName(GetPlayerNameForLootOwnership()), StringComparison.OrdinalIgnoreCase)
                || _fellowshipTracker?.IsMember(owner) == true)
            ? owner : killerName;
    }

    /// <summary>The owner's name in a pet's name ("Alice's Golem" -> "Alice"); empty when it isn't "name's pet".</summary>
    internal static string PetOwnerName(string killerName)
    {
        if (string.IsNullOrWhiteSpace(killerName)) return string.Empty;
        int k = killerName.IndexOf("'s ", StringComparison.Ordinal);
        return k > 0 ? killerName.Substring(0, k) : string.Empty;
    }
}
