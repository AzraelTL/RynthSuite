using System.Collections.Generic;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.Combat;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// R-20261215-195738-c76a: a Monsters rule "species==Drudge" never matched (species gave a number from
// the wrong property). R-20261214-015452-8a02: Conquest's "Coal Fist Essense" wasn't taken for an essence.
internal static class MonsterSpeciesTests
{
    private const uint Player = 0x50000D31;

    public static void Register(Runner r)
    {
        r.Add("monster rules: species==Drudge (or a single =) matches by the creature type's name", SpeciesByName);
        r.Add("pet essence: the 'Essense' spelling is an essence, and its pet is matched to it", EssenseSpelling);
    }

    private static void SpeciesByName()
    {
        FakeHost.Reset();
        var host = FakeHost.Create();
        var cache = FakeHost.MakeCache(host, Player, new uint[0], new Dictionary<uint, float>());
        var e = new MonsterMatchEvaluator(cache, Player, wo => wo.Name switch
        {
            "Drudge Prowler" => 3,
            "Pyreal Wasp" => 9,
            _ => 0,
        });
        var drudge = new WorldObject(0x70001, "Drudge Prowler");
        var wasp = new WorldObject(0x70002, "Pyreal Wasp");
        var unknown = new WorldObject(0x70003, "Odd Thing");

        Check.True(e.Evaluate("species==Drudge", drudge, "Default"), "species==Drudge");
        Check.True(e.Evaluate("species==drudge", drudge, "Default"), "case ignored (the documented example)");
        Check.False(e.Evaluate("species==Drudge", wasp, "Default"), "a wasp is no drudge");
        Check.True(e.Evaluate("species==\"Phyntos Wasp\"", wasp, "Default"), "a two-word type in quotes");
        Check.True(e.Evaluate("species!=Drudge", wasp, "Default"), "!=");
        Check.True(e.Evaluate("species=drudge", drudge, "Default"), "a single = is == (R-20261221-173558-a041)");
        Check.False(e.Evaluate("species=drudge", wasp, "Default"), "a single = isn't true for every known species");
        Check.True(e.Evaluate("species = Drudge", drudge, "Default"), "a single = with spaces");
        Check.False(e.Evaluate("species>=Drudge && species<=Drudge", wasp, "Default"), ">= and <= still read as before");
        Check.False(e.Evaluate("species==Drudge", unknown, "Default"), "type not known yet: no match");

        var noLookup = new MonsterMatchEvaluator(cache, Player);
        Check.False(noLookup.Evaluate("species==Drudge", drudge, "Default"), "no type lookup and no type property: no match, no throw");
    }

    private static void EssenseSpelling()
    {
        Check.True(LegacyWeaponsUi.IsPetEssenceName("Coal Fist Essense"), "'Coal Fist Essense' is a pet essence name");
        Check.True(LegacyWeaponsUi.IsPetEssenceName("Coal Fist Essense (50)"), "with its level too");
        Check.Eq(PetEssenceName.BaseName("Coal Fist Essense"), "Coal Fist", "its pet is named 'Coal Fist'");
        Check.Eq(PetEssenceName.BaseName("Fire Moar Essence (50)"), "Fire Moar", "the usual spelling unchanged");
        Check.Eq(PetEssenceName.BaseName("Lockpick"), "Lockpick", "no ending: the name as it is");
        Check.False(LegacyWeaponsUi.IsPetEssenceName("Essense of Something"), "the word at the start is still not one");
    }
}
