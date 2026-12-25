using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using RynthCore.Loot;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.LegacyUi;
using RynthCore.Plugin.Shared;
using RynthCore.PluginCore;
using RynthCore.PluginSdk;
using RynthCore.RynthAiHostTests.Fakes;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests.Tests;

// 2026-10-03, Dargoth Hera on a busy server: RynthAi never looted his own kills, in "My Kills
// Only" and in "Loot All". Two causes:
//  1. A fresh corpse whose name and type (Container) were in the engine's identity snapshot
//     before its position was got filed as an inventory Container ("nopos-item") and was never
//     looked at again, so it was never a loot candidate. Your own kills hit it most: they are
//     created right next to you and classified at once.
//  2. Combat outranks looting, and a busy spawn always has a monster inside MonsterRange, so
//     a corpse waited until the area emptied. A lootable corpse in range that has waited
//     LootStarveMs now gets a turn while no monster is within LootStarveCloseYards.
internal static class LootCorpseTests
{
    private const uint Player = 0x50000D01;
    private const uint Corpse = 0x80261100;
    private const uint Gem = 0x80261101;
    private const uint Monster = 0x80246096;
    private const uint ItemTypeContainer = 0x200, ItemTypeGem = 0x800, ItemTypeCreature = 0x10;
    private const uint BfCorpse = 0x2000;
    private const uint LongDescKey = 16;
    private const string Me = "Dargoth Hera";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Register(Runner r)
    {
        r.Add("corpse: created before its position is readable, it is still a Corpse on the landscape", CorpseWithoutPositionIsCorpse);
        r.Add("corpse: the weenie corpse flag makes a nameless corpse a Corpse", CorpseFlagWithoutName);
        r.Add("corpse: one stuck in the inventory as a Container is moved to the landscape", CorpseInInventoryRescued);
        r.Add("corpse: a corpse named late (stored nameless) becomes a Corpse on access", CorpseNamedLateOnAccess);
        r.Add("loot chain: own corpse appears -> claimed -> opened -> item moved into the pack", FullLootChain);
        r.Add("loot chain: 'My Kills Only' loots your kill and skips another player's", OwnershipModes);
        r.Add("loot chain: your pet's kill is yours, also after the pet is gone; another owner's pet's is not", PetKillIsOwners);
        r.Add("loot chain: a stranger's pet of your pet's name costs one refused open, and teaches nothing about sharing", PetNameRefusedOnce);
        r.Add("loot chain: an item the cache never saw created is found in the corpse's contents and looted", UnseenItemRescued);
        r.Add("loot chain: without GetContainerContents an unseen item stays unseen (no crash)", UnseenItemOldEngine);
        r.Add("loot chain: an item the client lists but can't read yet holds the finish, and is looted once it reads", UnreadItemHoldsFinish);
        r.Add("loot chain: an item that never reads holds the finish only UnreadContentsWaitMs", UnreadItemHoldIsCapped);
        r.Add("loot starvation: a corpse waiting behind far-off combat gets a turn, a close monster keeps combat", LootStarvation);
        r.Add("loot starvation (R-20261115-165857-1de7): a starved open waits for combat's first attack at a fresh lock, at most 3 s", StarvedOpenWaitsForFirstAttack);
        r.Add("loot logging: a corpse held by combat is logged once, with the reason", HeldByCombatLoggedOnce);
        r.Add("boost loot: our kill holds the next target until its corpse is looted (one kill, one loot)", BoostLootOneKillOneLoot);
        r.Add("boost loot: the wait ends after BoostLootKillWaitMs, and with Boost Loot off; a close monster waits for the corpse unless health is under Heal At", BoostLootHoldLimits);
        r.Add("boost loot: looting the kill's corpse ends the wait; an older corpse does not", BoostLootWaitEndsOnKillCorpse);
        r.Add("boost loot (11-23): under Top Off HP mid-loot with a monster close, the heal wins the tick; the claim is kept and looting resumes once healed", BoostLootHealsBeforeLooting);
        r.Add("boost loot (11-23): Top Off HP only while Boost Loot's looting has the tick: not with Boost Loot off, no loot work, or under Heal At", BoostLootHealLimits);
        r.Add("boost loot / starved loot (11-22): a monster in range hitting us from beyond 5 yd is fought; the corpse waits", HitFromAfarIsAFight);
        r.Add("death wait (11-08, R-20261115-165857-1de7): the learned death + 1 s keeps nav off; a monster in range is locked at once", DeathWaitUsesLearnedTime);
        r.Add("death wait (11-08): not learned yet: 2.5 s + 1 s; the corpse's coming is timed and learned", DeathWaitDefaultAndLearns);
        r.Add("death wait (11-08): looting the kill's corpse ends it at once; a corpse the rules don't take ends it soon after it came", DeathWaitEndsOnLoot);
        r.Add("death wait (11-08): no corpse in the time: it carries on; a close attacker is fought; Looting off changes nothing", DeathWaitLimits);
        r.Add("death wait (11-20, Threads leave no corpses): two kills in a row with no corpse in a dungeon landblock, or of one monster, and no more waits there; a corpse brings them back", DeathWaitNoCorpseHere);
        r.Add("monster ignore: a close Priority 0 monster neither holds combat nor starves the corpse", IgnoredMonsterDoesNotHoldLoot);
        r.Add("loot gate (R-20261025 727b): a predicted kill still alive holds the corpse; after its window combat has it again", PredictedKillHoldsCorpse);
        r.Add("loot gate (R-20261025 727b): the kill notice, health 0 or a hit after the swap settle a predicted kill at once", PredictedKillSettled);
        r.Add("corpse close: a finished corpse is closed once (CloseContainer, API v76)", FinishedCorpseClosedOnce);
        r.Add("corpse close: an engine without CloseContainer leaves it to the next open (no close)", FinishedCorpseNotClosedOnOldEngine);
        r.Add("corpse close: an abandoned open corpse is closed once", AbandonedCorpseClosed);
        r.Add("corpse close (R-20261207 a47f): a corpse closed mid-loot is reopened with a fresh timeout, within a budget", ClosedCorpseReopenGetsFreshTimeout);
        r.Add("corpse close: stopping the macro mid-loot closes the open corpse, not marked completed", MacroStopClosesCorpse);
        r.Add("loot pacing: a pickup waits for the last bend-down, and no retry is timed while it plays", PickupWaitsForAnimation);
        r.Add("loot: the main pack, the only place loot can go on an engine with no raw move, takes none of an item's tries: judged full, the item given up, and one item's mark goes with it", RefusingPackIsLeftOut);
        r.Add("loot pacing: no pickup (first or retry) while the server owes an answer to a cast; it goes on the UseDone", PickupWaitsForCastAnswer);
        r.Add("corpse close: not while the last item is between the corpse and the pack - it closes once the item is in the inventory", CloseWaitsForInventory);
        r.Add("loot pacing: an item merged into a stack in the pack is confirmed without the 4 s arrival wait", MergedPickupConfirmedQuickly);
        r.Add("loot pacing: each item taken restarts the corpse timeout, so a corpse with many keeps is looted to the end", ManyKeepsBeatTheTimeout);
        r.Add("jump loot (2026-11-22): a corpse that closes during a jump pickup is reopened with jump-loot off; 3 closes during one item's pickups leave it (no reopen loop)", JumpLootCloseLoopEnds);
    }

    // ── World set-up ──────────────────────────────────────────────────────────

    private static (uint Cell, float X, float Y, float Z) Me0 => (0x1048002Au, 100f, 100f, 0f);

    private static void BaseWorld(bool corpsePositioned)
    {
        RynthAiPlugin._itemUseSentAt = 0;   // an item use of the test before holds the corpse use for 250 ms
        FakeHost.Reset();
        FakeHost.SalvageCalls = true; // UseObject + MoveItemExternal
        FakeHost.WeaponCalls = true;  // RequestId, HasAppraisalData
        FakeHost.Names[Player] = Me;
        FakeHost.Positions[Player] = Me0;
        FakeHost.PlayerPose = Me0;
        FakeHost.Names[Corpse] = "Corpse of Ancient Water Elemental";
        FakeHost.ItemTypes[Corpse] = ItemTypeContainer;
        FakeHost.Strings[(Corpse, LongDescKey)] = $"Killed by {Me}.";
        FakeHost.NotAttackable.Add(Corpse);
        if (corpsePositioned)
            FakeHost.Positions[Corpse] = (Me0.Cell, Me0.X + 1.0f, Me0.Y, Me0.Z);
        FakeHost.Names[Gem] = "Black Opal";
        FakeHost.ItemTypes[Gem] = ItemTypeGem;
        FakeHost.Containers[Gem] = Corpse;   // also installs GetObjectOwnershipInfo
        FakeHost.Appraised.Add(Gem);
    }

    // ── Classification (cause 1) ──────────────────────────────────────────────

    private static void CorpseWithoutPositionIsCorpse()
    {
        BaseWorld(corpsePositioned: false);
        var host = FakeHost.Create(Player);
        var cache = new WorldObjectCache(host);
        cache.SetPlayerId(Player);

        cache.OnCreateObject(Corpse);
        cache.Tick();

        Check.Eq(cache[unchecked((int)Corpse)]?.ObjectClass, AcObjectClass.Corpse, "a Corpse, not an inventory Container");
        Check.True(cache.GetLandscapeObjects().Any(o => o.Id == unchecked((int)Corpse)), "on the landscape (loot candidates come from there)");
        Check.False(cache.GetInventory().Any(o => o.Id == unchecked((int)Corpse)), "not in the inventory");

        FakeHost.Positions[Corpse] = (Me0.Cell, Me0.X + 1.0f, Me0.Y, Me0.Z);
        double d = cache.Distance(unchecked((int)Player), unchecked((int)Corpse));
        Check.True(d < 1.5, $"its distance reads once the position lands (d={d:0.00})");
    }

    private static void CorpseFlagWithoutName()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.Names.Remove(Corpse);
        FakeHost.Bitfields[Corpse] = BfCorpse;
        var host = FakeHost.Create(Player);
        var cache = new WorldObjectCache(host);
        cache.SetPlayerId(Player);

        cache.OnCreateObject(Corpse);
        cache.Tick();

        Check.Eq(cache[unchecked((int)Corpse)]?.ObjectClass, AcObjectClass.Corpse, "the corpse flag alone makes it a Corpse");
        FakeHost.Names[Corpse] = "Corpse of Ancient Water Elemental";
        Check.Eq(cache[unchecked((int)Corpse)]?.Name, "Corpse of Ancient Water Elemental", "the name fills in later");
    }

    private static void CorpseInInventoryRescued()
    {
        // The old trap, reproduced directly: an entry filed as an inventory Container (as
        // TryClassify did before the fix when the position wasn't readable yet).
        BaseWorld(corpsePositioned: false);
        FakeHost.Names.Remove(Corpse);
        var host = FakeHost.Create(Player);
        var cache = new WorldObjectCache(host);
        cache.SetPlayerId(Player);
        _ = cache[unchecked((int)Corpse)]; // nameless, positionless: the lazy lookup says "not yet"
        // File it as the old code did.
        var byId = (Dictionary<int, WorldObject>)typeof(WorldObjectCache).GetField("_byId", Any)!.GetValue(cache)!;
        var inv = (HashSet<int>)typeof(WorldObjectCache).GetField("_inventory", Any)!.GetValue(cache)!;
        var make = typeof(WorldObjectCache).GetMethod("Make", Any)!;
        lock (typeof(WorldObjectCache).GetField("_gate", Any)!.GetValue(cache)!)
        {
            byId[unchecked((int)Corpse)] = (WorldObject)make.Invoke(cache, new object[] { unchecked((int)Corpse), "", AcObjectClass.Container })!;
            inv.Add(unchecked((int)Corpse));
        }
        FakeHost.Names[Corpse] = "Corpse of Ancient Water Elemental";
        FakeHost.Positions[Corpse] = (Me0.Cell, Me0.X + 1.0f, Me0.Y, Me0.Z);

        typeof(WorldObjectCache).GetField("_lastReclassifyTime", Any)!.SetValue(cache, DateTime.MinValue);
        cache.Tick(); // the 2 s pass

        var wo = byId[unchecked((int)Corpse)];
        Check.Eq(wo.ObjectClass, AcObjectClass.Corpse, "rescued to Corpse");
        Check.True(cache.GetLandscapeObjects().Any(o => o.Id == unchecked((int)Corpse)), "and on the landscape");
        Check.True(FakeHost.Logs.Any(l => l.Contains("was filed as Container")), "the rescue is logged");
    }

    private static void CorpseNamedLateOnAccess()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.Names.Remove(Corpse);
        FakeHost.ItemTypes.Remove(Corpse);
        var host = FakeHost.Create(Player);
        var cache = new WorldObjectCache(host);
        cache.SetPlayerId(Player);
        _ = cache[unchecked((int)Corpse)];  // positioned, nameless, typeless: Unknown landscape
        Check.Eq(cache[unchecked((int)Corpse)]?.ObjectClass, AcObjectClass.Unknown, "stored as Unknown first");

        FakeHost.Names[Corpse] = "Corpse of Ancient Water Elemental";
        Check.Eq(cache[unchecked((int)Corpse)]?.ObjectClass, AcObjectClass.Corpse, "a Corpse as soon as its name reads");
    }

    // ── The plugin, without Initialize (no UI, no disk) ───────────────────────

    private sealed class Bot
    {
        public readonly RynthAiPlugin P = new();
        public readonly LegacyUiSettings S = new()
        {
            IsMacroRunning = true,
            EnableLooting = true,
            EnableCombat = false,
            LootOwnership = 0, // My Kills Only
            LootContentSettleMs = 0,
            LootEmptyCorpseMs = 0,
            StopLootingWhenPackFull = false,
        };
        public readonly WorldObjectCache Cache;

        public Bot(RynthCoreHost host)
        {
            typeof(RynthPluginBase).GetMethod("Attach", Any)!.Invoke(P, new object[] { FakeHost.LastApi });
            var dash = (LegacyDashboardRenderer)RuntimeHelpers.GetUninitializedObject(typeof(LegacyDashboardRenderer));
            typeof(LegacyDashboardRenderer).GetField("_profileLoaded", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(dash, true);   // a stand-in with its profile in memory
            typeof(LegacyDashboardRenderer).GetField("_settings", Any)!.SetValue(dash, S);
            Set("_dashboard", dash);
            Cache = new WorldObjectCache(host);
            Cache.SetPlayerId(Player);
            Set("_objectCache", Cache);
            Set("_playerId", Player);

            string profile = Path.Combine(Program.TempRoot, "loot-corpse-test.json");
            var p = new LootProfile { Name = "gems" };
            var rule = new LootRule { Name = "Gems", Action = LootAction.Keep };
            rule.Conditions.Add(new ObjectClassCondition { ObjectClass = AcObjectClass.Gem });
            p.Rules.Add(rule);
            p.Save(profile);
            S.CurrentLootPath = profile;
        }

        public void Set(string f, object? v) => typeof(RynthAiPlugin).GetField(f, Any)!.SetValue(P, v);
        public T Get<T>(string f) => (T)typeof(RynthAiPlugin).GetField(f, Any)!.GetValue(P)!;
        public object? Call(string m, params object[] a) => typeof(RynthAiPlugin).GetMethod(m, Any)!.Invoke(P, a);
        public bool HasLootWork() => (bool)Call("HasLootWork", S, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!;
        public void Tick(BotActivity act)
        {
            Set("_activity", act);
            Call("TickCorpseOpening");
        }
    }

    private static void FullLootChain()
    {
        BaseWorld(corpsePositioned: false);   // identity before position: the old trap
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);

        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        Check.Eq(bot.Cache[unchecked((int)Corpse)]?.ObjectClass, AcObjectClass.Corpse, "the fresh corpse is a Corpse");

        FakeHost.Positions[Corpse] = (Me0.Cell, Me0.X + 1.0f, Me0.Y, Me0.Z);
        Check.True(bot.HasLootWork(), "looting wants the tick: an own corpse in range");

        bot.Tick(BotActivity.Looting);
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the corpse is claimed");
        Check.True(FakeHost.Logs.Any(l => l.Contains("claimed corpse target")), "claim logged");
        Check.True(FakeHost.Uses.Contains(Corpse), "the corpse is opened (UseObject on it)");

        // The server opens it: the item arrives, then ViewContents.
        bot.Cache.OnCreateObject(Gem);
        bot.Cache.Tick();
        bot.P.OnViewObjectContents(Corpse);

        for (int i = 0; i < 100 && !FakeHost.ExternalMoves.Any(m => m.Id == Gem); i++)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        Check.True(FakeHost.ExternalMoves.Contains((Gem, Player, 0)),
            "the gem is moved into the main pack (moves: " + string.Join(",", FakeHost.ExternalMoves.Select(m => $"{m.Id:X8}->{m.Target:X8}")) + ")");
        Check.False(FakeHost.Uses.Contains(Gem), "never used (a use can wield)");
    }

    // "Killed by <pet>.": My Kills Only passed by the corpses your own pet finished.
    private const uint Pet = 0x80261200, OtherPet = 0x80261201, TheirPet = 0x80261202, Stranger = 0x50000D77;
    private const uint PetOwnerProp = 44;

    private static void PetUp(uint id, string name, uint owner)
    {
        FakeHost.Names[id] = name;
        FakeHost.ItemTypes[id] = ItemTypeCreature;
        FakeHost.Positions[id] = (Me0.Cell, Me0.X + 3.0f, Me0.Y, Me0.Z);
        FakeHost.InstanceIds[(id, PetOwnerProp)] = owner;
    }

    private static void PetKillIsOwners()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.Strings[(Corpse, LongDescKey)] = "Killed by Ember Wisp.";
        FakeHost.Names[Stranger] = "Passing Stranger";
        PetUp(Pet, "Ember Wisp", Player);
        PetUp(OtherPet, "Frost Wisp", Stranger);
        var bot = new Bot(FakeHost.Create(Player));
        foreach (uint id in new[] { Corpse, Pet, OtherPet }) bot.Cache.OnCreateObject(id);
        bot.Cache.Tick();

        Check.Eq(bot.P.KillerForLootRights("Ember Wisp"), Me, "your pet's name reads as you");
        Check.Eq(bot.P.KillerForLootRights("Frost Wisp"), "Passing Stranger", "another player's pet reads as them");
        Check.Eq(bot.P.KillerForLootRights("Drudge Ravener"), "Drudge Ravener", "a monster keeps its name");
        Check.Eq(bot.P.KillerForLootRights(Me + "'s Golem"), Me, "a pet named for you, never seen out: yours by its name");
        Check.Eq(bot.P.KillerForLootRights("Passing Stranger's Golem"), "Passing Stranger's Golem", "a stranger's keeps its name");

        // The pet is gone when the corpse is looked at.
        bot.Cache.OnDeleteObject(Pet);
        FakeHost.InstanceIds.Remove((Pet, PetOwnerProp));
        Check.True(bot.HasLootWork(), "looting wants the tick: your pet's kill");
        bot.Tick(BotActivity.Looting);
        Check.True(FakeHost.Uses.Contains(Corpse), "the corpse is opened under My Kills Only (before: passed by)");

        FakeHost.Strings[(Corpse, LongDescKey)] = "Killed by Frost Wisp.";
        var fresh = new Bot(FakeHost.Create(Player));
        foreach (uint id in new[] { Corpse, OtherPet }) fresh.Cache.OnCreateObject(id);
        fresh.Cache.Tick();
        Check.False(fresh.HasLootWork(), "another player's pet's kill is not yours");

        // A fellow's pet, the fellow out of sight: the fellowship list names the owner.
        var tracker = new FellowshipTracker();
        void Field(string f, object v) => typeof(FellowshipTracker).GetField(f, Any)!.SetValue(tracker, v);
        Field("_lastRefresh", DateTime.MaxValue);
        Field("_memberCache", new Dictionary<int, string> { [unchecked((int)Stranger)] = "Far Fellow" });
        FakeHost.Names.Remove(Stranger);
        var grouped = new Bot(FakeHost.Create(Player));
        grouped.Set("_fellowshipTracker", tracker);
        grouped.P.InFellowshipOverride = () => true;
        grouped.S.LootOwnership = 1;   // Fellowship Kills
        foreach (uint id in new[] { Corpse, OtherPet }) grouped.Cache.OnCreateObject(id);
        grouped.Cache.Tick();
        Check.Eq(grouped.P.KillerForLootRights("Frost Wisp"), "Far Fellow", "a fellow's pet reads as the fellow");
        Check.Eq(grouped.P.KillerForLootRights("Far Fellow's Golem"), "Far Fellow", "and by its name alone");
        Check.True(grouped.HasLootWork(), "Fellowship Kills takes a fellow's pet's kill");
    }

    private static void PetNameRefusedOnce()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.Strings[(Corpse, LongDescKey)] = "Killed by Ember Wisp.";
        FakeHost.Names[Stranger] = "Passing Stranger";
        PetUp(Pet, "Ember Wisp", Player);
        PetUp(TheirPet, "Ember Wisp", Stranger);
        var bot = new Bot(FakeHost.Create(Player));
        bot.P.InFellowshipOverride = () => true;
        foreach (uint id in new[] { Corpse, TheirPet, Pet }) bot.Cache.OnCreateObject(id);
        bot.Cache.Tick();
        Check.Eq(bot.P.KillerForLootRights("Ember Wisp"), Me, "yours is kept over a stranger's of the same name");

        bot.Tick(BotActivity.Looting);
        Check.True(FakeHost.Uses.Contains(Corpse), "the name reads as yours: it is opened");
        bot.P.NoteLootRightsText("You do not yet have the right to loot the Corpse of Ancient Water Elemental.");
        bot.Tick(BotActivity.Looting);
        Check.True(CorpseFinished(bot), "refused: set aside for good");
        int opens = FakeHost.Uses.Count(u => u == Corpse);
        for (int i = 0; i < 5; i++) { bot.Tick(BotActivity.Looting); Thread.Sleep(10); }
        Check.Eq(FakeHost.Uses.Count(u => u == Corpse), opens, "never opened again");
        Check.Eq(opens, 1, "one refused open");
        var shares = bot.Get<RynthCore.Plugin.RynthAi.Loot.LootShareTracker>("_lootShares");
        Check.Eq(shares.For("Another Fellow", ""), RynthCore.Plugin.RynthAi.Loot.LootShareTracker.Share.Unknown,
            "the fellowship is not marked as not sharing");
    }

    // 2026-10-11, Silentkelpie: a Necrolytic Extract on his own kill, a Keep rule for it, left on
    // the corpse with no [LootEval] line. The cache never processed a create for it, so it was
    // in neither the inventory nor the landscape set and GetContainedItems never returned it.
    private static void UnseenItemRescued()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.ContentsCalls = true;
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        Check.True(bot.HasLootWork(), "looting wants the tick");
        bot.Tick(BotActivity.Looting);
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the corpse is claimed");

        // The gem is in the corpse but its create never reaches the cache.
        bot.P.OnViewObjectContents(Corpse);
        Check.False(bot.Cache.GetContainedItems(unchecked((int)Corpse)).Any(), "the cache has nothing for the corpse (the bug's state)");

        for (int i = 0; i < 100 && !FakeHost.ExternalMoves.Any(m => m.Id == Gem); i++)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        Check.True(FakeHost.Logs.Any(l => l.Contains("the object cache had missed") && l.Contains("Black Opal")), "the rescue is logged with the item");
        Check.True(FakeHost.ExternalMoves.Contains((Gem, Player, 0)), "the unseen gem is looted");
    }

    // A corpse finished 130 ms after it opened, from the items the cache already had: the second item the
    // client listed in it couldn't be read yet, so it was never judged and was left behind.
    private static Bot CorpseWithUnreadItem()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.ContentsCalls = true;
        FakeHost.Ints[(Gem, 11)] = 100; FakeHost.Ints[(Gem, 12)] = 1;
        FakeHost.Containers[Gem2] = Corpse;   // listed in the corpse, no name or position yet
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.S.LootCorpseTimeoutMs = 60_000;
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        bot.Tick(BotActivity.Looting);
        bot.Cache.OnCreateObject(Gem);        // the cache has the first gem only
        bot.Cache.Tick();
        FakeHost.GroundContainer = Corpse;
        bot.P.OnViewObjectContents(Corpse);
        return bot;
    }

    private static bool CorpseFinished(Bot bot) =>
        bot.Get<Dictionary<int, long>>("_completedCorpses").ContainsKey(unchecked((int)Corpse));

    private static void UnreadItemHoldsFinish()
    {
        var bot = CorpseWithUnreadItem();
        LootWithMerges(bot, 2000, wantMoves: 99);   // past the empty-corpse wait, short of the hold's cap
        Check.True(FakeHost.ExternalMoves.Any(m => m.Id == Gem), "the gem the cache had is looted");
        Check.False(CorpseFinished(bot), "not finished while the client lists an item that can't be read");
        Check.True(FakeHost.Logs.Any(l => l.Contains("can't be read yet")), "the hold is logged");

        FakeHost.Names[Gem2] = "Black Opal";
        FakeHost.ItemTypes[Gem2] = ItemTypeGem;
        FakeHost.Appraised.Add(Gem2);
        FakeHost.Ints[(Gem2, 11)] = 100; FakeHost.Ints[(Gem2, 12)] = 1;
        LootWithMerges(bot, 3000, wantMoves: 2);
        Check.True(FakeHost.ExternalMoves.Any(m => m.Id == Gem2), "once it reads, it is found and looted");
        Check.True(FakeHost.Logs.Any(l => l.Contains("the object cache had missed") && l.Contains($"0x{Gem2:X8}")), "the rescue names it");
    }

    private static void UnreadItemHoldIsCapped()
    {
        var bot = CorpseWithUnreadItem();
        long start = Environment.TickCount64;
        while (!CorpseFinished(bot) && Environment.TickCount64 - start < 6000)
        {
            foreach (var m in FakeHost.ExternalMoves) FakeHost.Containers[m.Id] = 0;
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        long took = Environment.TickCount64 - start;
        long cap = RynthAiPlugin.UnreadContentsWaitMs;
        Check.True(CorpseFinished(bot), "the corpse is finished in the end");
        Check.True(took >= cap - 200 && took < cap + 2000, $"after about {cap} ms (took {took} ms)");
    }

    private static void UnseenItemOldEngine()
    {
        BaseWorld(corpsePositioned: true);
        var host = FakeHost.Create(Player);   // no GetContainerContents
        var bot = new Bot(host);
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        bot.Tick(BotActivity.Looting);
        bot.P.OnViewObjectContents(Corpse);
        for (int i = 0; i < 20; i++) { bot.Tick(BotActivity.Looting); Thread.Sleep(5); }
        Check.False(FakeHost.ExternalMoves.Any(m => m.Id == Gem), "nothing to find it with: not looted");
        Check.False(FakeHost.Logs.Any(l => l.Contains("the object cache had missed")), "no rescue line");
    }

    private static void OwnershipModes()
    {
        BaseWorld(corpsePositioned: true);
        const uint Other = 0x80261200;
        FakeHost.Names[Other] = "Corpse of Ancient Water Elemental";
        FakeHost.ItemTypes[Other] = ItemTypeContainer;
        FakeHost.Strings[(Other, LongDescKey)] = "Killed by Charlie.";
        FakeHost.Positions[Other] = (Me0.Cell, Me0.X, Me0.Y + 1.0f, Me0.Z);
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.OnCreateObject(Other);
        bot.Cache.Tick();

        bool Loot(uint id) => (bool)bot.Call("ShouldLootCorpse", bot.Cache[unchecked((int)id)]!)!;
        Check.True(Loot(Corpse), "My Kills Only: your own kill is looted");
        Check.False(Loot(Other), "My Kills Only: another player's kill is skipped");
        bot.S.LootOwnership = 2;
        Check.True(Loot(Other), "All Corpses: anyone's kill is looted");
    }

    private static Bot StarvationWorld(float monsterMeters, out CombatManager combat, Action<LegacyUiSettings>? configure = null)
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.Names[Monster] = "Ancient Water Elemental";
        FakeHost.ItemTypes[Monster] = ItemTypeCreature;
        FakeHost.Positions[Monster] = (Me0.Cell, Me0.X + monsterMeters, Me0.Y + 0.5f, Me0.Z);
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.S.EnableCombat = true;
        bot.S.MonsterRange = 50;
        configure?.Invoke(bot.S);
        bot.Cache.OnCreateObject(Corpse);
        _ = bot.Cache[unchecked((int)Monster)];
        bot.Cache.OnUpdateHealth(Monster, 1f);
        bot.Cache.Tick();
        combat = new CombatManager(host, bot.S, bot.Cache);
        combat.SetPlayerId(Player);
        typeof(CombatManager).GetField("_lastScanTime", Any)?.SetValue(combat, DateTime.MinValue);
        combat.ScanNearbyTargets();
        bot.Set("_combatManager", combat);
        return bot;
    }

    private static void AgeCorpse(Bot bot, long ms)
    {
        var waiting = bot.Get<Dictionary<int, long>>("_corpseWaitingSince");
        waiting[unchecked((int)Corpse)] = Environment.TickCount64 - ms;
    }

    private static void LootStarvation()
    {
        var bot = StarvationWorld(15f, out var combat);
        Check.True(combat.HasTargets, "combat has a target in range (15 m)");
        Check.True(combat.HasEngageableTarget, "and wants the tick");

        Check.True(bot.HasLootWork(), "the corpse is lootable and in range");
        Check.False(bot.Get<bool>("_lootStarved"), "fresh: not starved yet");
        var noStarve = new ArbiterInputs(true, false, true, true, false, true, combatEngaged: true);
        Check.Eq(ActivityArbiter.Decide(in noStarve), BotActivity.Combat, "combat first while the corpse is fresh");

        bot.Tick(BotActivity.Combat);
        Check.Eq(bot.Get<int>("_targetCorpseId"), 0, "no claim while combat holds the tick");

        AgeCorpse(bot, RynthAiPlugin.LootStarveMs + 1000);
        Check.True(bot.HasLootWork(), "still lootable");
        Check.True(bot.Get<bool>("_lootStarved"), "waited past LootStarveMs: starved");
        Check.True((bool)bot.Call("IsLootStarvedTurn", true, true)!, "no monster within 5 yd: looting gets a turn");
        var starve = new ArbiterInputs(true, false, true, true, false, true, combatEngaged: true, lootStarved: true);
        Check.Eq(ActivityArbiter.Decide(in starve), BotActivity.Looting, "the arbiter gives Looting the tick");

        bot.Set("_lootStarveTurn", true);
        bot.Tick(BotActivity.Looting);
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the starved corpse is claimed despite combat targets");
        Check.True(FakeHost.Uses.Contains(Corpse), "and opened");

        // A monster on top of you keeps combat in charge.
        var close = StarvationWorld(2f, out var combat2);
        Check.True(combat2.HasCloseThreat(RynthAiPlugin.LootStarveCloseYards), "a monster within 5 yd");
        AgeCorpse(close, RynthAiPlugin.LootStarveMs + 1000);
        Check.True(close.HasLootWork(), "corpse lootable");
        Check.False((bool)close.Call("IsLootStarvedTurn", true, true)!, "close monster: no loot turn, combat keeps the tick");
        var buffing = new ArbiterInputs(true, true, true, true, false, true, lootStarved: true);
        Check.Eq(ActivityArbiter.Decide(in buffing), BotActivity.Buffing, "buffing still outranks a starved corpse");
    }

    // 2026-11-15, R-20261115-165857-1de7: a corpse claimed with nothing about, then a monster locked at
    // 15.5 m. The starved turn kept Looting and the open went out 0.3 s after the lock, ahead of the
    // first cast; the server didn't answer it for 5 s and combat stood behind it ("Combat" showing).
    private static void StarvedOpenWaitsForFirstAttack()
    {
        DateTime now = new(2026, 11, 15, 11, 57, 33);
        RynthClock.TestNow = () => now;
        try
        {
            var bot = StarvationWorld(15f, out var combat);
            AgeCorpse(bot, RynthAiPlugin.LootStarveMs + 1000);
            Check.True(bot.HasLootWork(), "the corpse is lootable");
            Check.True((bool)bot.Call("IsLootStarvedTurn", true, true)!, "starved, nothing within 5 yd: a loot turn");
            combat.HandleCombatTrigger();
            Check.Eq(combat.activeTargetId, unchecked((int)Monster), "combat locks the monster (15 m)");
            Check.True(combat.FirstAttackPendingMs >= 0, "its first attack hasn't gone out");

            bot.Set("_lootStarveTurn", true);
            bot.Tick(BotActivity.Looting);
            Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the starved corpse is claimed");
            Check.False(FakeHost.Uses.Contains(Corpse), "but not opened ahead of the fight's first attack");
            Check.True(FakeHost.Logs.Any(l => l.Contains($"open of 0x{Corpse:X8} waits for combat's first attack")), "and says so");

            // The first cast goes out ([CombatLatency]'s engagement): the open follows.
            object latency = typeof(CombatManager).GetField("_latency", Any)!.GetValue(combat)!;
            latency.GetType().GetMethod("OnAttack")!.Invoke(latency, new object?[] { combat.activeTargetId, (double)Environment.TickCount64, "Magic", null });
            Check.Eq(combat.FirstAttackPendingMs, -1.0, "attacked: nothing pending");
            bot.Tick(BotActivity.Looting);
            Check.True(FakeHost.Uses.Contains(Corpse), "now the corpse is opened");
            Check.True(FakeHost.Logs.Any(l => l.Contains($"attempting open for 0x{Corpse:X8} (d=") && l.Contains("combat locked on")),
                       "the open line gives the distance and the fight: " + FakeHost.Logs.LastOrDefault(l => l.Contains("attempting open")));

            // A lock that can't attack doesn't stop the starved turn for good.
            var stuck = StarvationWorld(15f, out var combat2);
            AgeCorpse(stuck, RynthAiPlugin.LootStarveMs + 1000);
            stuck.HasLootWork();
            combat2.HandleCombatTrigger();
            stuck.Set("_lootStarveTurn", true);
            stuck.Tick(BotActivity.Looting);
            Check.False(FakeHost.Uses.Contains(Corpse), "held while the lock is fresh");
            now = now.AddMilliseconds(RynthAiPlugin.StarvedOpenYieldsMs + 1);
            stuck.Tick(BotActivity.Looting);
            Check.True(FakeHost.Uses.Contains(Corpse), "past StarvedOpenYieldsMs the open goes");
        }
        finally { RynthClock.TestNow = null; }
    }

    private static void IgnoredMonsterDoesNotHoldLoot()
    {
        // The same close (2 m) Water Elemental that keeps combat in charge above, with its rule at Priority 0.
        var bot = StarvationWorld(2f, out var combat, s => s.MonsterRules = new List<MonsterRule>
        {
            new MonsterRule { Name = "Default", Priority = 1 },
            new MonsterRule { Name = "Water Elemental", Priority = 0 },
        });
        Check.False(combat.HasTargets, "an ignored monster is not a target");
        Check.False(combat.HasNearbyMonsters, "and not a monster nearby");
        Check.False(combat.HasCloseThreat(RynthAiPlugin.LootStarveCloseYards), "nor a close threat that keeps the starved corpse waiting");
        Check.False(combat.HasEngageableTarget, "combat does not want the tick");
        AgeCorpse(bot, RynthAiPlugin.LootStarveMs + 1000);
        Check.True(bot.HasLootWork(), "the corpse is lootable");
        var inputs = new ArbiterInputs(true, false, combat.HasEngageableTarget, true, false, true, combatEngaged: combat.HasEngageableTarget);
        Check.Eq(ActivityArbiter.Decide(in inputs), BotActivity.Looting, "so looting has the tick without needing a starved turn");
    }

    // ── A predicted kill that is still alive (report R-20261025-183343-727b, Conquest) ─────────
    // The bot swapped off a Curator of Torment as a predicted kill (34% health left), the Rynthid it
    // locked next died at once, and with the Curator kept out of the scan HasTargets went false:
    // "Corpse loot: claimed corpse target", 4.6 s of looting with the live Curator 1.9 m away.

    /// <summary>The Water Elemental 2 m away fought, then swapped off as a predicted kill (dropped,
    /// out of the scan), with combat's target clock at <paramref name="now"/>.</summary>
    private static Bot PredictedKillWorld(out CombatManager combat, Func<DateTime> now)
    {
        var bot = StarvationWorld(2f, out combat);
        FakeHost.Wcids[Monster] = 40030;
        combat.TargetClock = now;
        combat.SetDamageStores(null, new RynthCore.Plugin.RynthAi.CreatureData.MonsterDamageStore());
        combat.EngageForTest(unchecked((int)Monster));
        combat.CastAndPredictForTest(0x8008AB76, "Fire", 8);   // one cast at it (the kill notice credits it)
        combat.PredictedSwapForTest();
        Rescan(combat);
        return bot;
    }

    private static void Rescan(CombatManager combat)
    {
        typeof(CombatManager).GetField("_lastScanTime", Any)?.SetValue(combat, DateTime.MinValue);
        combat.ScanNearbyTargets();
    }

    private static void PredictedKillHoldsCorpse()
    {
        DateTime now = new(2026, 10, 25, 19, 32, 58);
        var bot = PredictedKillWorld(out var combat, () => now);
        int mob = unchecked((int)Monster);
        Check.Eq(combat.activeTargetId, 0, "the swap dropped it");
        Check.False(combat.ScannedTargets.Any(t => t.Id == mob), "and the scan is kept off it (its death animation)");
        Check.True(combat.HasTargets, "but it still counts as a target in range (corpse gates, nav hold)");
        Check.True(combat.HasCloseThreat(RynthAiPlugin.LootStarveCloseYards), "and as a close threat (no starved loot turn)");
        Check.True(combat.HasEngageableTarget, "so combat keeps the tick");

        Check.True(bot.HasLootWork(), "the corpse is lootable");
        bot.Tick(BotActivity.Combat);
        Check.Eq(bot.Get<int>("_targetCorpseId"), 0, "no corpse claimed while combat holds the tick");
        Check.True(FakeHost.Logs.Any(l => l.Contains($"corpse 0x{Corpse:X8} waits for combat")), "the corpse waits for combat, and says so");
        bot.Tick(BotActivity.Looting);
        Check.Eq(bot.Get<int>("_targetCorpseId"), 0, "nor with the Looting tick (the claim gate holds too)");
        Check.False(FakeHost.Uses.Contains(Corpse), "the corpse is not opened");
        AgeCorpse(bot, RynthAiPlugin.LootStarveMs + 1000);
        bot.HasLootWork();
        Check.False((bool)bot.Call("IsLootStarvedTurn", true, true)!, "a long-waiting corpse gets no starved turn past it either");

        // Its window passes with no word of its death: it is a target again at once.
        now = now.AddSeconds(2.1);
        Rescan(combat);
        Check.True(combat.ScannedTargets.Any(t => t.Id == mob), "after the window it is scanned again");
        Check.True(FakeHost.Logs.Any(l => l.Contains("not confirmed 2.1 s after the swap and it is still alive: it is a target again")),
                   "said once the window ends");
        combat.HandleCombatTrigger();
        Check.Eq(combat.activeTargetId, mob, "and combat locks it again");
    }

    private static void PredictedKillSettled()
    {
        DateTime now = new(2026, 10, 25, 19, 32, 58);
        int mob = unchecked((int)Monster);

        // The kill notice confirms it: the corpse may be looted.
        var bot = PredictedKillWorld(out var combat, () => now);
        combat.OnKillNotification("You killed the Ancient Water Elemental!");
        Check.False(combat.HasTargets, "kill notice: dead, nothing in range");
        Check.False(combat.HasEngageableTarget, "combat lets the tick go");
        Check.True(combat.IsKillSuppressed(mob), "the scan stays off it while its corpse forms");
        bot.HasLootWork();
        bot.Tick(BotActivity.Looting);
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the corpse is claimed");

        // Health 0 from the server: dead too.
        bot = PredictedKillWorld(out combat, () => now);
        Check.True(combat.HasTargets, "pending");
        bot.Cache.OnUpdateHealth(Monster, 0f);   // the bot's cache is combat's world filter
        Check.False(combat.HasTargets, "health 0: dead, nothing in range");

        // A damage line on it after the swap (a killing blow sends none): alive, back in the scan now.
        PredictedKillWorld(out combat, () => now);
        combat.HandleChatForDamage("You singe Ancient Water Elemental for 7883 points with Incantation of Flame Bolt.", 7);
        Check.False(combat.IsKillSuppressed(mob), "the hit lifts the suppression");
        Check.True(FakeHost.Logs.Any(l => l.Contains("took a 7883-point hit after the swap")), "and says so");
        Rescan(combat);
        Check.True(combat.ScannedTargets.Any(t => t.Id == mob), "scanned again before the window ends");
        combat.HandleCombatTrigger();
        Check.Eq(combat.activeTargetId, mob, "combat goes back to it at once");
    }

    // ── Boost Loot Priority: one kill, one loot (2026-10-14, Kelpie: the next target was locked
    //    6 ms after each kill, the corpse came 3 s later, and corpses were looted in batches) ──

    /// <summary>
    /// A monster <paramref name="monsterMeters"/> away, Boost Loot Priority on, and combat's
    /// HoldNewTarget wired to the plugin. The corpse is created only with <paramref name="withCorpse"/>.
    /// </summary>
    private static Bot BoostWorld(float monsterMeters, bool withCorpse, out CombatManager combat, bool boost = true)
        => BoostWorld(monsterMeters, withCorpse, out combat, out _, boost);

    private static Bot BoostWorld(float monsterMeters, bool withCorpse, out CombatManager combat, out RynthCoreHost host, bool boost = true)
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.Names[Monster] = "Ancient Water Elemental";
        FakeHost.ItemTypes[Monster] = ItemTypeCreature;
        FakeHost.Positions[Monster] = (Me0.Cell, Me0.X + monsterMeters, Me0.Y + 0.5f, Me0.Z);
        host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.S.EnableCombat = true;
        bot.S.MonsterRange = 50;
        bot.S.BoostLootPriority = boost;
        if (withCorpse) bot.Cache.OnCreateObject(Corpse);
        _ = bot.Cache[unchecked((int)Monster)];
        bot.Cache.OnUpdateHealth(Monster, 1f);
        bot.Cache.Tick();
        combat = new CombatManager(host, bot.S, bot.Cache);
        combat.SetPlayerId(Player);
        typeof(CombatManager).GetField("_lastScanTime", Any)?.SetValue(combat, DateTime.MinValue);
        combat.ScanNearbyTargets();
        bot.Set("_combatManager", combat);
        combat.HoldNewTarget = () => (bool)bot.Call("BoostLootHoldsNewTarget")!;
        return bot;
    }

    // 2026-11-22 (#rynthsuite 11-15: "I clear a mob and start looting and a mob spawns and approaches
    // me ... I just stand there and take hits"). "A monster on you" was distance only (5 yd), so one
    // hitting from farther off (a bow, a spell, a big monster's middle past 5 yd) was no fight: with
    // Boost Loot the looter kept the tick and no target was locked. Its hit lines now count.
    private static void HitFromAfarIsAFight()
    {
        DateTime now = new(2026, 11, 22, 12, 0, 0);
        const string Hit = "Ancient Water Elemental bites your arm for 30 points of piercing damage!";

        var bot = BoostWorld(15f, withCorpse: true, out var combat);
        combat.TargetClock = () => now;
        Check.True(bot.HasLootWork(), "a lootable corpse in range");
        combat.HandleCombatTrigger();
        Check.Eq(combat.activeTargetId, 0, "Boost Loot: the monster at 15 m isn't locked while the corpse waits");
        Check.False(combat.IsUnderCloseAttack, "nothing within 5 yd, no hits: not engaged");

        combat.HandleChatForDamage("Some Other Monster slashes your leg for 12 points of slashing damage!");
        Check.False(combat.IsBeingHitByScanned, "a hit from a monster not in the scan changes nothing");

        combat.HandleChatForDamage(Hit);
        Check.True(combat.IsBeingHitByScanned, "the monster at 15 m hits us");
        Check.True(combat.IsUnderCloseAttack, "so a fight is on us");
        var hit = new ArbiterInputs(true, false, combat.HasEngageableTarget, true, false, true,
                                    combatEngaged: combat.IsUnderCloseAttack, boostLoot: true);
        Check.Eq(ActivityArbiter.Decide(in hit), BotActivity.Combat, "the arbiter gives Combat the tick, Boost Loot or not");
        combat.HandleCombatTrigger();
        Check.Eq(combat.activeTargetId, unchecked((int)Monster), "and the monster is locked");

        now = now.AddMilliseconds(CombatManager.HitTakenRecentMs + 1);
        Check.False(combat.IsBeingHitByScanned, "no hit for over 4 s: no longer counts");

        // A miss is an attack too.
        combat.HandleChatForDamage("You evaded Ancient Water Elemental!");
        Check.True(combat.IsBeingHitByScanned, "'You evaded X!' counts as X attacking");

        // The starved loot turn (Boost Loot off) gives way to it the same way.
        var starved = StarvationWorld(15f, out var combat2);
        combat2.TargetClock = () => now;
        AgeCorpse(starved, RynthAiPlugin.LootStarveMs + 1000);
        Check.True(starved.HasLootWork(), "a starved corpse");
        Check.True((bool)starved.Call("IsLootStarvedTurn", true, true)!, "no hits, nothing within 5 yd: a loot turn");
        combat2.HandleChatForDamage(Hit);
        Check.False((bool)starved.Call("IsLootStarvedTurn", true, true)!, "hit from 15 m: no loot turn, combat keeps the tick");
    }

    private static void BoostLootOneKillOneLoot()
    {
        var bot = BoostWorld(15f, withCorpse: false, out var combat);
        Check.False((bool)bot.Call("BoostLootHoldsNewTarget")!, "no kill, no corpse: nothing to wait for");

        // The kill lands; the corpse doesn't exist yet (ACE creates it after the death animation).
        bot.Call("NoteBoostLootKill");
        combat.HandleCombatTrigger();
        Check.Eq(combat.activeTargetId, 0, "the next monster (15 m) is not locked while the corpse forms");
        Check.True(FakeHost.Logs.Any(l => l.Contains("[CombatTarget] next target waits: Boost Loot Priority")), "said once");
        Check.True(bot.HasLootWork(), "the forming corpse is loot work");
        Check.False(combat.IsUnderCloseAttack, "nothing locked, nothing close: not engaged");
        var waiting = new ArbiterInputs(true, false, combat.HasEngageableTarget, true, false, true,
                                        combatEngaged: combat.IsUnderCloseAttack, boostLoot: true);
        Check.Eq(ActivityArbiter.Decide(in waiting), BotActivity.Looting, "so the arbiter gives Looting the tick");

        // The corpse arrives: it is claimed and opened before the next fight.
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        Check.True(bot.HasLootWork(), "the kill's corpse is lootable");
        combat.HandleCombatTrigger();
        Check.Eq(combat.activeTargetId, 0, "still no new target with the corpse in range");
        bot.Tick(BotActivity.Looting);
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the corpse is claimed");
        Check.True(FakeHost.Uses.Contains(Corpse), "and opened");
    }

    private static void BoostLootHoldLimits()
    {
        // The corpse never comes: the wait runs out and the next monster is locked.
        var bot = BoostWorld(15f, withCorpse: false, out var combat);
        bot.Call("NoteBoostLootKill");
        bot.Set("_boostLootKillAt", Environment.TickCount64 - RynthAiPlugin.BoostLootKillWaitMs - 1);
        Check.False((bool)bot.Call("BoostLootHoldsNewTarget")!, "past BoostLootKillWaitMs: no hold");
        combat.HandleCombatTrigger();
        Check.Eq(combat.activeTargetId, unchecked((int)Monster), "the next monster is locked");

        // A monster within 5 yd (2026-11-22: "loot any new corpse available and hunt after looting is
        // complete"): with health at or above Heal At the corpse still comes first...
        var close = BoostWorld(2f, withCorpse: false, out var combat2);
        combat2.HoldNewTargetThroughThreat = () => (bool)close.Call("BoostLootHoldsThroughThreat")!;
        close.Set("_vitals", new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 90 });
        close.Call("NoteBoostLootKill");
        combat2.HandleCombatTrigger();
        Check.Eq(combat2.activeTargetId, 0, "a monster at 2 m, health 90%: not locked, the corpse first");
        // ...under Heal At, a monster on you is fought at once, as before.
        close.Set("_vitals", new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 30 });
        combat2.HandleCombatTrigger();
        Check.Eq(combat2.activeTargetId, unchecked((int)Monster), "health 30% (under Heal At): locked, the corpse waits");
        // Without the corpses-first hook (an engine host that doesn't wire it): the old rule.
        var plain = BoostWorld(2f, withCorpse: false, out var combatPlain);
        plain.Call("NoteBoostLootKill");
        combatPlain.HandleCombatTrigger();
        Check.Eq(combatPlain.activeTargetId, unchecked((int)Monster), "no hook: a monster at 2 m is locked");

        // Boost Loot off: the old order (combat first) is unchanged.
        var off = BoostWorld(15f, withCorpse: false, out var combat3, boost: false);
        off.Call("NoteBoostLootKill");
        Check.False(off.HasLootWork(), "no forming-corpse loot work without Boost Loot");
        combat3.HandleCombatTrigger();
        Check.Eq(combat3.activeTargetId, unchecked((int)Monster), "the next monster is locked at once");

        // Rare-only looting: most kills leave nothing to wait for.
        var rare = BoostWorld(15f, withCorpse: false, out var combat4);
        rare.S.LootOnlyRareCorpses = true;
        rare.Call("NoteBoostLootKill");
        combat4.HandleCombatTrigger();
        Check.Eq(combat4.activeTargetId, unchecked((int)Monster), "Loot Only Rare Corpses: no wait");

        // Loot Mode rares (rares and needed mana stones only): the same.
        var raresMode = BoostWorld(15f, withCorpse: false, out var combat5);
        raresMode.S.LootMode = RynthCore.Plugin.RynthAi.Loot.LootModes.Rares;
        raresMode.Call("NoteBoostLootKill");
        combat5.HandleCombatTrigger();
        Check.Eq(combat5.activeTargetId, unchecked((int)Monster), "Loot Mode rares: no wait");
    }

    private static void BoostLootWaitEndsOnKillCorpse()
    {
        var bot = BoostWorld(15f, withCorpse: false, out _);
        var waiting = bot.Get<Dictionary<int, long>>("_corpseWaitingSince");
        const int Older = 0x0BADC0DE, Fresh = 0x0BADF00D;

        bot.Call("NoteBoostLootKill");
        long kill = bot.Get<long>("_boostLootKillAt");
        waiting[Older] = kill - 5000;
        bot.Call("EndBoostLootKillWait", Older);
        Check.Eq(bot.Get<long>("_boostLootKillAt"), kill, "a corpse from an earlier kill doesn't end the wait");

        waiting[Fresh] = kill + 1500;
        bot.Call("EndBoostLootKillWait", Fresh);
        Check.Eq(bot.Get<long>("_boostLootKillAt"), 0L, "the kill's corpse (first seen after it) ends the wait");
        Check.False((bool)bot.Call("BoostLootHoldsNewTarget")!, "so combat goes on at once");
    }

    // ── Boost Loot heals first (2026-11-23, the owner: "for loot boost below health max it keeps
    //    looting. I think it should interrupt looting and heal") ──

    /// <summary>
    /// The vitals step on the plugin's settings and vitals, wired as RynthAiPlugin wires it, with a
    /// monster within Monster Range (InCombatOverride) so the fight's heal line would apply.
    /// </summary>
    private static BuffManager BoostVitals(Bot bot, RynthCoreHost host, PlayerVitalsCache v, bool wired = true)
    {
        bot.Set("_vitals", v);
        var sm = new SpellManager(host, bot.S);
        var b = new BuffManager(host, bot.S, sm, v);
        b.InCombatOverride = () => true;
        if (wired) b.BoostLootHealsToTopOff = () => (bool)bot.Call("BoostLootHealsToTopOff")!;
        return b;
    }

    private static PlayerVitalsCache Vitals(uint health)
        => new() { MaxHealth = 500, CurrentHealth = health, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 };

    /// <summary>One arbiter tick as RynthAiPlugin.OnTick builds it (the Boost Loot corpses-first part).</summary>
    private static BotActivity Decide(Bot bot, CombatManager combat, BuffManager b)
    {
        bool wantBuff = b.PendingSpellId != 0 || b.WantsVitalRecharge;
        bool wantLoot = bot.HasLootWork();
        bot.Set("_lastWantLoot", wantLoot);
        bool engaged = combat.IsUnderCloseAttack;
        if (engaged && wantLoot && (bool)bot.Call("BoostLootFirst", bot.S)!) engaged = false;
        var inputs = new ArbiterInputs(true, wantBuff, combat.HasEngageableTarget, wantLoot, false, false,
                                       combatEngaged: engaged, boostLoot: bot.S.BoostLootPriority);
        var act = ActivityArbiter.Decide(in inputs);
        bot.S.BotAction = ActivityArbiter.ToBotAction(act);
        return act;
    }

    private static void BoostLootHealsBeforeLooting()
    {
        var bot = BoostWorld(2f, withCorpse: true, out var combat, out var host);
        bot.S.HealAt = 60;
        bot.S.TopOffHP = 95;
        bot.S.EmergencyHealAt = 0;
        bot.S.StaminaToHealthAt = 0;
        var v = Vitals(500);
        var b = BoostVitals(bot, host, v);

        // Full health: the corpse is claimed and opened with a monster 2 m away (corpses first).
        Check.Eq(Decide(bot, combat, b), BotActivity.Looting, "full health, a monster close: Boost Loot loots first");
        bot.Tick(BotActivity.Looting);
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the corpse is claimed");
        Check.True(FakeHost.Uses.Contains(Corpse), "and opened");

        // Hit to 70%: over Heal At 60, under Top Off HP 95. It used to loot on (the fight's line, Heal At).
        v.CurrentHealth = 350;
        var old = BoostVitals(bot, host, v, wired: false);
        Check.False(old.WantsHealNow(), "the old rule: in a fight the line is Heal At 60, 70% is over it (looting went on)");
        Check.True((bool)bot.Call("BoostLootHealsToTopOff")!, "Boost Loot's looting has the tick: Top Off HP applies");
        Check.True(b.WantsHealNow(), "70% < Top Off HP 95: a heal is wanted");
        Check.Eq(Decide(bot, combat, b), BotActivity.Buffing, "the heal wins the tick over looting");

        // The server opens the corpse while the heal has the tick: nothing is picked up, the claim stays.
        bot.Cache.OnCreateObject(Gem);
        bot.Cache.Tick();
        bot.P.OnViewObjectContents(Corpse);
        for (int i = 0; i < 20; i++)
        {
            bot.Tick(BotActivity.Buffing);
            Thread.Sleep(10);
        }
        Check.False(FakeHost.ExternalMoves.Any(m => m.Id == Gem), "no pickup while healing");
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the claim is kept through the heal");

        // Healed over Top Off HP: looting resumes on the same corpse.
        v.CurrentHealth = 480;   // 96%
        Check.False(b.WantsHealNow(), "96%: over Top Off HP, no heal wanted");
        Check.Eq(Decide(bot, combat, b), BotActivity.Looting, "looting has the tick again");
        for (int i = 0; i < 100 && !FakeHost.ExternalMoves.Any(m => m.Id == Gem); i++)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        Check.True(FakeHost.ExternalMoves.Contains((Gem, Player, 0)), "the gem is looted after the heal");

        // Heal At 0: the fight's line healed nothing; Top Off HP heals while looting.
        var dw = BoostWorld(2f, withCorpse: true, out var combatDw, out var hostDw);
        dw.S.HealAt = 0;
        dw.S.TopOffHP = 80;
        dw.S.EmergencyHealAt = 0;
        dw.S.StaminaToHealthAt = 0;
        var vDw = Vitals(500);
        var bDw = BoostVitals(dw, hostDw, vDw);
        Check.Eq(Decide(dw, combatDw, bDw), BotActivity.Looting, "Heal At 0, full health: looting (the tick that records loot work)");
        vDw.CurrentHealth = 350;   // 70%
        Check.False(BoostVitals(dw, hostDw, vDw, wired: false).WantsHealNow(), "Heal At 0, the old rule: no heal at 70% in a fight");
        Check.Eq(Decide(dw, combatDw, bDw), BotActivity.Buffing, "Heal At 0: 70% < Top Off HP 80 while looting: the heal wins");
        vDw.CurrentHealth = 410;   // 82%
        Check.Eq(Decide(dw, combatDw, bDw), BotActivity.Looting, "over Top Off HP: looting");
    }

    private static void BoostLootHealLimits()
    {
        // Boost Loot off: the fight's line (Heal At) as before; nothing changes.
        var off = BoostWorld(2f, withCorpse: true, out _, out var hostOff, boost: false);
        off.S.HealAt = 60;
        off.S.TopOffHP = 95;
        var vOff = Vitals(350);
        var bOff = BoostVitals(off, hostOff, vOff);
        off.Set("_lastWantLoot", true);
        Check.False((bool)off.Call("BoostLootHealsToTopOff")!, "Boost Loot off: no Top Off line");
        Check.False(bOff.WantsHealNow(), "Boost Loot off, 70%, Heal At 60 in a fight: no heal (unchanged)");

        // Boost Loot on, no loot work: a fight like any other.
        var idle = BoostWorld(2f, withCorpse: false, out _, out var hostIdle);
        idle.S.HealAt = 60;
        idle.S.TopOffHP = 95;
        var vIdle = Vitals(350);
        var bIdle = BoostVitals(idle, hostIdle, vIdle);
        idle.Set("_lastWantLoot", false);
        Check.False((bool)idle.Call("BoostLootHealsToTopOff")!, "no loot work: no Top Off line");
        Check.False(bIdle.WantsHealNow(), "no loot work, 70%: Heal At 60 is the line (unchanged)");

        // Under Heal At: a monster on you is fought first, as before (11-22), and the fight's line heals.
        var low = BoostWorld(2f, withCorpse: true, out var combatLow, out var hostLow);
        low.S.HealAt = 60;
        low.S.TopOffHP = 95;
        low.S.EmergencyHealAt = 0;
        low.S.StaminaToHealthAt = 0;
        var vLow = Vitals(250);   // 50%
        var bLow = BoostVitals(low, hostLow, vLow);
        low.Set("_lastWantLoot", true);
        Check.False((bool)low.Call("BoostLootHealsToTopOff")!, "under Heal At: corpses first is off, so no Top Off line");
        Check.True(bLow.WantsHealNow(), "50% < Heal At 60: the fight's heal");
        Check.Eq(Decide(low, combatLow, bLow), BotActivity.Buffing, "the heal has the tick");
        var noHeal = new ArbiterInputs(true, false, combatLow.HasEngageableTarget, true, false, false,
                                       combatEngaged: combatLow.IsUnderCloseAttack, boostLoot: true);
        Check.True(combatLow.IsUnderCloseAttack, "the rig: a monster 2 m away is on us");
        Check.Eq(ActivityArbiter.Decide(in noHeal), BotActivity.Combat, "between heals, a monster on you is fought (not looted past)");
    }

    // ── The death wait (2026-11-08, Tom: the bot ran off from its kill, then turned round and ran back
    //    when the corpse came after the death animation) ──

    private const string Elemental = "Ancient Water Elemental";

    /// <summary>BoostWorld with Boost Loot off and combat's hold wired to both holds, on a clock the test moves.</summary>
    private static Bot DeathWorld(float monsterMeters, out CombatManager combat, Func<long> clock)
    {
        RynthAiPlugin.CorpseClock = clock;
        var bot = BoostWorld(monsterMeters, withCorpse: false, out combat, boost: false);
        combat.HoldNewTarget = () => (bool)bot.Call("LootHoldsNewTarget")!;
        combat.HoldNewTargetWhy = () => (string)bot.Call("LootHoldWhy")!;
        return bot;
    }

    private static void RestoreCorpseClock() => RynthAiPlugin.CorpseClock = static () => Environment.TickCount64;

    private static BotActivity Arbiter(Bot bot, CombatManager combat)
    {
        bool wantLoot = bot.HasLootWork();
        var inputs = new ArbiterInputs(true, false, combat.HasEngageableTarget, wantLoot, false, true,
                                       combatEngaged: combat.IsUnderCloseAttack, deathWait: wantLoot && bot.Get<bool>("_deathWaitHeld"));
        return ActivityArbiter.Decide(in inputs);
    }

    private static void DeathWaitUsesLearnedTime()
    {
        long now = 1_000_000;
        try
        {
            var bot = DeathWorld(15f, out var combat, () => now);
            bot.P.XpTableForTests.RecordDeath(Elemental, 1500);
            bot.Call("StartDeathWait", Elemental);
            Check.Eq(bot.Get<long>("_deathWaitMs"), 2500L, "the learned 1.5 s and 1 s more");
            Check.True(FakeHost.Logs.Any(l => l.Contains("waiting up to 2.5 s for the corpse of 'Ancient Water Elemental'") && l.Contains("learned over 1 kill")),
                       "said once, plainly: " + FakeHost.Logs.LastOrDefault());
            Check.Eq(Arbiter(bot, combat), BotActivity.Looting, "Looting has the tick (no nav, no hunt walk)");
            // 2026-11-15, R-20261115-165857-1de7: the next monster was held for the death + 1 s while the
            // looter, which claims no corpse with combat targets in range, waited for the fight: 3.6 s
            // standing until the monster walked within 5 yd. Combat locks it at once now.
            combat.HandleCombatTrigger();
            Check.Eq(combat.activeTargetId, unchecked((int)Monster), "the next monster (15 m) is locked at once");
            Check.False(FakeHost.Logs.Any(l => l.Contains("[CombatTarget] next target waits")), "nothing holds it");
            Check.Eq(Arbiter(bot, combat), BotActivity.Combat, "and fought");
            Check.True(bot.Get<long>("_deathWaitAt") != 0, "the wait itself goes on (for when the fight is over)");

            // No fight left (the owner's case: the last kill): the wait keeps nav off for the death + 1 s.
            BotActivity Calm()
            {
                bool wantLoot = bot.HasLootWork();
                var inputs = new ArbiterInputs(true, false, false, wantLoot, false, true, deathWait: wantLoot && bot.Get<bool>("_deathWaitHeld"));
                return ActivityArbiter.Decide(in inputs);
            }
            Check.Eq(Calm(), BotActivity.Looting, "nothing to fight: Looting holds the tick, nav waits");
            now += 2400;
            Check.Eq(Calm(), BotActivity.Looting, "still at 2.4 s");
            now += 200;
            Check.Eq(Calm(), BotActivity.Navigating, "at 2.6 s, no corpse: nav carries on");
        }
        finally { RestoreCorpseClock(); }
    }

    private static void DeathWaitDefaultAndLearns()
    {
        long now = 2_000_000;
        try
        {
            var bot = DeathWorld(15f, out var combat, () => now);
            bot.Set("_loginComplete", true);
            string? killed = (string?)bot.Call("NoteMonsterStatsKill", $"You killed {Elemental}!");
            Check.Eq(killed, Elemental, "the kill notice names it");
            bot.Call("StartDeathWait", killed!);
            Check.Eq(bot.Get<long>("_deathWaitMs"), RynthAiPlugin.DeathWaitDefaultMs + RynthAiPlugin.DeathWaitExtraMs, "not learned: 2.5 s + 1 s");
            Check.True(FakeHost.Logs.Any(l => l.Contains("isn't learned yet")), "and says so");
            now += 2100;
            bot.Cache.OnCreateObject(Corpse);
            bot.Cache.Tick();
            bot.Call("NoteCorpseCreated", Corpse);
            Check.Eq(bot.Get<int>("_deathCorpseId"), unchecked((int)Corpse), "the kill's corpse is known");
            Check.Near(bot.P.XpTableForTests.DeathMs(Elemental) ?? 0, 2100, 1e-9, "its death learned: 2.1 s");
            Check.Eq(bot.P.MonsterStatsForTests.Get(Elemental)!.CorpseKills, 1, "and on the session's row");
            Check.Eq(Arbiter(bot, combat), BotActivity.Looting, "the corpse is here and lootable: Looting");
            bot.Set("_targetCorpseId", unchecked((int)Corpse));   // the looter claims it
            now += 5000;   // past the 3.5 s: the corpse is being looted, so it still holds
            Check.Eq(Arbiter(bot, combat), BotActivity.Looting, "while its corpse is claimed the wait goes on");
        }
        finally { RestoreCorpseClock(); }
    }

    private static void DeathWaitEndsOnLoot()
    {
        long now = 3_000_000;
        try
        {
            var bot = DeathWorld(15f, out var combat, () => now);
            bot.Call("StartDeathWait", Elemental);
            now += 1500;
            bot.Cache.OnCreateObject(Corpse);
            bot.Cache.Tick();
            bot.Call("NoteCorpseCreated", Corpse);
            bot.HasLootWork();
            bot.Call("MarkCorpseCompleted", unchecked((int)Corpse));
            Check.Eq(bot.Get<long>("_deathWaitAt"), 0L, "looted: the wait is over at once");
            Check.True(FakeHost.Logs.Any(l => l.Contains("done waiting for the corpse of 'Ancient Water Elemental' after 1.5 s: its corpse is looted")),
                       "said once: " + FakeHost.Logs.LastOrDefault());
            combat.HandleCombatTrigger();
            Check.Eq(combat.activeTargetId, unchecked((int)Monster), "and combat goes on");

            // A corpse the rules don't take (another player's kill, My Kills Only): no longer than its coming and the look.
            var other = DeathWorld(15f, out var combat2, () => now);
            FakeHost.Strings[(Corpse, LongDescKey)] = "Killed by Someone Else.";
            other.Call("StartDeathWait", Elemental);
            now += 1500;
            other.Cache.OnCreateObject(Corpse);
            other.Cache.Tick();
            other.Call("NoteCorpseCreated", Corpse);
            Check.Eq(Arbiter(other, combat2), BotActivity.Looting, "just came: the loot rules get their look");
            now += RynthAiPlugin.DeathWaitDecideMs + 1;
            Check.Eq(Arbiter(other, combat2), BotActivity.Combat, "not ours: it carries on");
            Check.True(FakeHost.Logs.Any(l => l.Contains("the loot rules don't take it")), "and says why");

            // Ours and lootable, but the looter leaves it for the fight (monsters in range): no stand-off.
            // 2026-11-08: the wait held combat's next target while looting waited for combat; the
            // character stood 7.8 s, then the whole loot held it (16 s for a 1.2 s death).
            var standoff = DeathWorld(15f, out var combat3, () => now);
            FakeHost.Strings.Remove((Corpse, LongDescKey));
            standoff.Call("StartDeathWait", Elemental);
            now += 1200;
            standoff.Cache.OnCreateObject(Corpse);
            standoff.Cache.Tick();
            standoff.Call("NoteCorpseCreated", Corpse);
            Check.Eq(Arbiter(standoff, combat3), BotActivity.Looting, "just came: the looter gets its moment to claim it");
            Check.True(standoff.Get<List<int>>("_lootableInRange").Contains(unchecked((int)Corpse)), "it is lootable in range");
            Check.Eq(standoff.Get<int>("_targetCorpseId"), 0, "but not claimed");
            now += RynthAiPlugin.DeathWaitDecideMs + 1;
            Check.Eq(Arbiter(standoff, combat3), BotActivity.Combat, "unclaimed a second after it came: the fight goes on");
            combat3.HandleCombatTrigger();
            Check.Eq(combat3.activeTargetId, unchecked((int)Monster), "and the next monster is locked");
            Check.True(FakeHost.Logs.Any(l => l.Contains("the looter leaves it for the fight")), "says why: " + FakeHost.Logs.LastOrDefault());
        }
        finally { RestoreCorpseClock(); }
    }

    private static void DeathWaitLimits()
    {
        long now = 4_000_000;
        try
        {
            // No corpse ever: the wait ends at its time, once.
            var bot = DeathWorld(15f, out var combat, () => now);
            bot.Call("StartDeathWait", Elemental);
            Check.True(bot.HasLootWork() && bot.Get<bool>("_deathWaitHeld"), "holding (nav)");
            Check.False((bool)bot.Call("LootHoldsNewTarget")!, "but not combat's next target (2026-11-15)");
            now += RynthAiPlugin.DeathWaitDefaultMs + RynthAiPlugin.DeathWaitExtraMs;
            bot.HasLootWork();
            Check.False(bot.Get<bool>("_deathWaitHeld"), "past the time: no hold");
            Check.Eq(FakeHost.Logs.Count(l => l.Contains("no corpse came in 3.5 s")), 1, "said once");
            combat.HandleCombatTrigger();
            Check.Eq(combat.activeTargetId, unchecked((int)Monster), "the next monster is locked");
            bot.HasLootWork();
            Check.Eq(FakeHost.Logs.Count(l => l.Contains("done waiting")), 1, "and not again");

            // A monster 2 m away is fought whatever the wait.
            var close = DeathWorld(2f, out var combat2, () => now);
            close.Call("StartDeathWait", Elemental);
            combat2.HandleCombatTrigger();
            Check.Eq(combat2.activeTargetId, unchecked((int)Monster), "a monster at 2 m: locked");
            Check.Eq(Arbiter(close, combat2), BotActivity.Combat, "and fought");

            // Looting off: nothing changes.
            var off = DeathWorld(15f, out var combat3, () => now);
            off.S.EnableLooting = false;
            off.Call("StartDeathWait", Elemental);
            Check.Eq(off.Get<long>("_deathWaitAt"), 0L, "no wait");
            Check.False(off.HasLootWork(), "no loot work");
            combat3.HandleCombatTrigger();
            Check.Eq(combat3.activeTargetId, unchecked((int)Monster), "the next monster is locked at once");
            Check.Eq(Arbiter(off, combat3), BotActivity.Combat, "combat as before");

            // Rare-only looting: as Boost Loot, nothing to wait for.
            var rare = DeathWorld(15f, out _, () => now);
            rare.S.LootOnlyRareCorpses = true;
            rare.Call("StartDeathWait", Elemental);
            Check.Eq(rare.Get<long>("_deathWaitAt"), 0L, "Loot Only Rare Corpses: no wait");
        }
        finally { RestoreCorpseClock(); }
    }

    // 2026-11-20: "in threads it shouldn't wait for the death animation since mobs don't have corpses, it needs
    // to move as fast as possible" (Thread 0x5C47: every kill "no corpse came in 3.5 s, carrying on").
    private static void DeathWaitNoCorpseHere()
    {
        long now = 5_000_000;
        const string Rager = "Threadbound Corrupt Rager";
        var thread = (Cell: 0x5C47017Bu, X: 100f, Y: 100f, Z: 0f);
        try
        {
            var bot = DeathWorld(15f, out _, () => now);
            FakeHost.PlayerPose = thread;
            void KillWithNoCorpse(string who)
            {
                bot.Call("StartDeathWait", who);
                Check.True(bot.Get<long>("_deathWaitAt") != 0, $"{who}: waited for");
                now += RynthAiPlugin.DeathWaitDefaultMs + RynthAiPlugin.DeathWaitExtraMs;
                bot.HasLootWork();
                Check.Eq(bot.Get<long>("_deathWaitAt"), 0L, $"{who}: no corpse, the wait ends");
            }
            KillWithNoCorpse(Rager);
            KillWithNoCorpse(Elemental);
            Check.Eq(FakeHost.Logs.Count(l => l.Contains("2 kills in a row in landblock 0x5C47 left no corpse")), 1, "the landblock stops waiting, said once");

            bot.Call("StartDeathWait", "Threadbound Rynthid Slayer");
            Check.Eq(bot.Get<long>("_deathWaitAt"), 0L, "a third kill there, a new monster: no wait");
            Check.False(bot.HasLootWork() && bot.Get<bool>("_deathWaitHeld"), "nothing holds the character");
            Check.True(FakeHost.Logs.Any(l => l.Contains("no wait for the corpse of 'Threadbound Rynthid Slayer': the last 2 kills in landblock 0x5C47 left no corpse")), "and says why");

            // Outdoors no landblock counts; a monster whose last two kills left no corpse gets none.
            FakeHost.PlayerPose = Me0;
            KillWithNoCorpse(Rager);   // its second in a row, outdoors
            Check.Eq(FakeHost.Logs.Count(l => l.Contains($"'{Rager}' left no corpse 2 times in a row")), 1, "the monster stops waiting, said once");
            bot.Call("StartDeathWait", Rager);
            Check.Eq(bot.Get<long>("_deathWaitAt"), 0L, "outdoors, the Rager: no wait (its last 2 kills left no corpse)");
            bot.Call("StartDeathWait", "Mosswart");
            Check.True(bot.Get<long>("_deathWaitAt") != 0, "outdoors, another monster: waited for as before");
            now += RynthAiPlugin.DeathWaitDefaultMs + RynthAiPlugin.DeathWaitExtraMs;
            bot.HasLootWork();

            // A corpse in the Thread's landblock: it waits there again (and for that monster).
            FakeHost.PlayerPose = thread;
            bot.Set("_loginComplete", true);
            bot.Call("NoteMonsterStatsKill", $"You killed {Elemental}!");   // the corpse timer expects its corpse
            FakeHost.Positions[Corpse] = (thread.Cell, 101f, 100f, 0f);
            bot.Cache.OnCreateObject(Corpse);
            bot.Cache.Tick();
            bot.Call("NoteCorpseCreated", Corpse);
            bot.Call("StartDeathWait", "Threadbound Rynthid Slayer");
            Check.True(bot.Get<long>("_deathWaitAt") != 0, "a corpse came in 0x5C47: kills there are waited for again");
        }
        finally { RestoreCorpseClock(); }
    }

    private static void HeldByCombatLoggedOnce()
    {
        var bot = StarvationWorld(15f, out _);
        bot.HasLootWork();
        for (int i = 0; i < 5; i++) bot.Tick(BotActivity.Combat);
        int lines = FakeHost.Logs.Count(l => l.Contains($"corpse 0x{Corpse:X8} waits for combat"));
        Check.Eq(lines, 1, "one line for the held corpse, not one per tick");
    }

    // ── Closing the corpse when done (2026-10-04: "when finished looting I don't think the
    //    corpse closes"). API v76 CloseContainer sends the client's own close packet (0x0195). ──

    /// <summary>Claims, opens and starts looting the corpse; the gem's move has been sent.
    /// With <paramref name="closeSupported"/> the host has CloseContainer and GetGroundContainerId,
    /// and the client reports the corpse open (as the engine does after ViewContents).</summary>
    private static Bot OpenCorpseAndSendPickup(bool closeSupported)
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.CloseContainerCalls = closeSupported;
        var host = FakeHost.Create(Player);
        Check.Eq(host.HasCloseContainer, closeSupported, "the host's CloseContainer support");
        var bot = new Bot(host);
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        bot.Tick(BotActivity.Looting);
        Check.True(FakeHost.Uses.Contains(Corpse), "the corpse is opened");

        bot.Cache.OnCreateObject(Gem);
        bot.Cache.Tick();
        if (closeSupported)
            FakeHost.GroundContainer = Corpse;
        bot.P.OnViewObjectContents(Corpse);
        for (int i = 0; i < 100 && !FakeHost.ExternalMoves.Any(m => m.Id == Gem); i++)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        Check.True(FakeHost.ExternalMoves.Contains((Gem, Player, 0)), "the gem's move is sent");
        Check.Eq(FakeHost.Closes.Count, 0, "nothing closed while an item is still being looted");
        return bot;
    }

    private static bool Completed(Bot bot) =>
        bot.Get<Dictionary<int, long>>("_completedCorpses").ContainsKey(unchecked((int)Corpse));

    /// <summary>The gem lands in the pack; ticks until the corpse is marked completed.</summary>
    private static void FinishLooting(Bot bot)
    {
        FakeHost.Containers[Gem] = Player;
        for (int i = 0; i < 200 && !Completed(bot); i++)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        Check.True(Completed(bot), "the corpse is completed once its last item is in the pack");
    }

    private static void FinishedCorpseClosedOnce()
    {
        var bot = OpenCorpseAndSendPickup(closeSupported: true);
        FinishLooting(bot);
        Check.Eq(string.Join(",", FakeHost.Closes.Select(c => $"{c:X8}")), $"{Corpse:X8}", "the finished corpse is closed, once");
        Check.Eq(bot.Get<int>("_busyCount"), 0, "the close adds nothing to the busy count");
        Check.Eq(bot.Get<int>("_openedContainerId"), 0, "the bot no longer holds it open");

        // Until the server's answer lands the client still reports it open: no second close.
        for (int i = 0; i < 5; i++) bot.Tick(BotActivity.Looting);
        Check.Eq(FakeHost.Closes.Count, 1, "no re-close while the client still shows it");
        Check.Eq(bot.Get<int>("_openedContainerId"), 0, "a completed corpse is not re-claimed from the client's state");

        // The server's CloseGroundContainer: the window goes, StopViewingObjectContents follows.
        FakeHost.GroundContainer = 0;
        bot.P.OnStopViewingObjectContents(Corpse);
        for (int i = 0; i < 5; i++) bot.Tick(BotActivity.Looting);
        Check.Eq(FakeHost.Closes.Count, 1, "still one close after the server's answer");
        Check.Eq(FakeHost.Uses.Count(u => u == Corpse), 1, "never a UseObject to close it");
    }

    private static void FinishedCorpseNotClosedOnOldEngine()
    {
        var bot = OpenCorpseAndSendPickup(closeSupported: false);
        FinishLooting(bot);
        Check.Eq(FakeHost.Closes.Count, 0, "no CloseContainer on an engine before v76");
        Check.Eq(FakeHost.Uses.Count(u => u == Corpse), 1, "and no UseObject to close it either");
    }

    // R-20261207-145831-a47f: AC's loot window closes an open corpse on its own (its range check); the
    // reopen must not inherit the timeout already run down since the last pickup.
    private static void ClosedCorpseReopenGetsFreshTimeout()
    {
        var bot = OpenCorpseAndSendPickup(closeSupported: true);
        long now = Environment.TickCount64;
        int timeoutMs = Math.Max(2000, bot.S.LootCorpseTimeoutMs);

        // The last progress was long ago: 1 s short of the corpse timeout.
        bot.Set("_corpseTargetSince", now - (timeoutMs - 1000));
        FakeHost.GroundContainer = 0;
        bot.P.OnStopViewingObjectContents(Corpse);
        Check.Eq(bot.Get<int>("_openedContainerId"), 0, "the close is seen");
        Check.Eq(bot.Get<int>("_targetCorpseId"), unchecked((int)Corpse), "the corpse stays the target");
        long since = bot.Get<long>("_corpseTargetSince");
        Check.True(Environment.TickCount64 - since < 1000, "the reopen gets a fresh corpse timeout");
        Check.False((bool)bot.Call("HasCorpseTimedOut", bot.S, now + 2000)!, "not timed out 2 s after the close");

        // Reopened, then closed again past the budget: the old clock runs on.
        FakeHost.GroundContainer = Corpse;
        bot.P.OnViewObjectContents(Corpse);
        Check.Eq(bot.Get<int>("_openedContainerId"), unchecked((int)Corpse), "reopened");
        bot.Set("_corpseFirstOpenedAt", Environment.TickCount64 - RynthAiPlugin.CorpseReopenBudgetMs - 1);
        long stale = Environment.TickCount64 - (timeoutMs - 1000);
        bot.Set("_corpseTargetSince", stale);
        FakeHost.GroundContainer = 0;
        bot.P.OnStopViewingObjectContents(Corpse);
        Check.Eq(bot.Get<long>("_corpseTargetSince"), stale, "past the reopen budget the clock is not restarted");
        Check.False(Completed(bot), "nothing marked the corpse done");
    }

    private static void AbandonedCorpseClosed()
    {
        var bot = OpenCorpseAndSendPickup(closeSupported: true);
        bot.Call("AbandonCurrentCorpse", Environment.TickCount64, "timeout");
        Check.Eq(string.Join(",", FakeHost.Closes.Select(c => $"{c:X8}")), $"{Corpse:X8}", "the abandoned corpse is closed, once");
        Check.True(Completed(bot), "an opened corpse that timed out is completed (as before)");
        Check.Eq(bot.Get<int>("_openedContainerId"), 0, "and released");
    }

    private static void MacroStopClosesCorpse()
    {
        var bot = OpenCorpseAndSendPickup(closeSupported: true);
        bot.S.IsMacroRunning = false;
        bot.Call("CloseOpenCorpseOnMacroStop");
        Check.Eq(string.Join(",", FakeHost.Closes.Select(c => $"{c:X8}")), $"{Corpse:X8}", "the open corpse is closed when the macro stops");
        Check.False(Completed(bot), "not completed: a later run can loot what is left");

        // Macro off, ticking on: no further close before the server's answer.
        for (int i = 0; i < 5; i++) bot.Tick(BotActivity.Idle);
        Check.Eq(FakeHost.Closes.Count, 1, "one close");
        FakeHost.GroundContainer = 0;
        bot.P.OnStopViewingObjectContents(Corpse);
        Check.Eq(bot.Get<int>("_openedContainerId"), 0, "the server's answer clears the open corpse");

        // No open corpse: nothing to close.
        bot.Call("CloseOpenCorpseOnMacroStop");
        Check.Eq(FakeHost.Closes.Count, 1, "a stop with no corpse open closes nothing");
    }

    // 2026-10-07, Drakkon: picking up an item plays a bend-down, and the engine holds queued
    // moves until it ends (about 2.2 s). RynthAi retried every 0.5 s from the send and gave up
    // after 3 tries, so items were skipped while their first move had not even gone out.
    private static void PickupWaitsForAnimation()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.ServerGates = true; // GetCastBusyState
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        bot.Tick(BotActivity.Looting);
        Check.True(FakeHost.Uses.Contains(Corpse), "the corpse is opened");

        // The last pickup is still animating when the corpse's contents arrive.
        FakeHost.CastBusy = 1;
        bot.Cache.OnCreateObject(Gem);
        bot.Cache.Tick();
        bot.P.OnViewObjectContents(Corpse);
        TickFor(bot, 500);
        Check.False(FakeHost.ExternalMoves.Any(m => m.Id == Gem), "no pickup sent while the character animates");

        FakeHost.CastBusy = 0;
        for (int i = 0; i < 100 && !FakeHost.ExternalMoves.Any(m => m.Id == Gem); i++)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 1, "the pickup goes out once the character is still");

        // The bot's Loot Retry Timeout (the LootBaseline default).
        int retryWindowMs = bot.S.LootRetryTimeoutMs;

        // Its own bend-down plays for longer than 3 retry windows: no retry, no give-up.
        FakeHost.CastBusy = 1;
        TickFor(bot, retryWindowMs * 3 + 300);
        Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 1, "no retry while the pickup animates");
        Check.False(FakeHost.Logs.Any(l => l.Contains("pickup failed")), "the item is not given up on");

        // Still again and the item still on the corpse: the retry window starts now.
        FakeHost.CastBusy = 0;
        TickFor(bot, retryWindowMs / 2);
        Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 1, "the retry window counts from when the character is still");
        // (Also past the 4 s answer wait from the send by now: R-20261029-122319-321f.)
        TickFor(bot, retryWindowMs);
        Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 2, "then one retry");
    }

    // 2026-10-15, Drakkon: every item went to one pack the server wouldn't take loot into (its
    // contents unknown to the client), 3 tries each, and every item on every corpse was skipped.
    // A pack that takes none of an item's tries now counts as full for a while: the item gets one
    // more round into another pack, and with none left looting stops with the pack-full message.
    // 2026-10-29 (R-20261029-122319-321f): only the server's refusals mark a pack full, so the
    // refusals are given here (unanswered tries: LootRetryTimingTests).
    private static void RefusingPackIsLeftOut()
    {
        var refusals = new RynthCore.Plugin.RynthAi.Loot.PackRefusals();
        refusals.Refuse(7, 1000);
        Check.True(refusals.IsRefused(7, 1000 + RynthCore.Plugin.RynthAi.Loot.PackRefusals.HoldMs - 1), "refused for the hold");
        Check.False(refusals.IsRefused(7, 1000 + RynthCore.Plugin.RynthAi.Loot.PackRefusals.HoldMs), "then tried again");
        refusals.Refuse(8, 0);
        refusals.Accepted(8);
        Check.False(refusals.IsRefused(8, 1), "an item landing there ends the hold");

        BaseWorld(corpsePositioned: true);
        FakeHost.WeenieErrorCalls = true;   // the server's refusals (2026-10-29: only they mark a pack full)
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        bot.Tick(BotActivity.Looting);
        bot.Cache.OnCreateObject(Gem);
        bot.Cache.Tick();
        bot.P.OnViewObjectContents(Corpse);

        // The main pack (the only destination here) never takes the gem: it stays on the corpse,
        // and the server refuses each move once its pickup has run (~0.8 s: "Unable to put X into
        // container" + InventoryServerSaveFailed with no error code).
        int seen = 0;
        var refuseAt = new List<long>();
        long end = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < end && !FakeHost.Logs.Any(l => l.Contains("pickup failed")))
        {
            for (; seen < FakeHost.ExternalMoves.Count; seen++)
                if (FakeHost.ExternalMoves[seen].Id == Gem) refuseAt.Add(Environment.TickCount64 + 800);
            while (refuseAt.Count > 0 && Environment.TickCount64 >= refuseAt[0])
            {
                refuseAt.RemoveAt(0);
                FakeHost.WeenieError(0, 0x00A0, Gem);
            }
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        // 2026-11-12: loot goes only to the main pack (the client takes nothing from a corpse straight
        // into a side pack), so one item refused there may be the server refusing the item (a pickup
        // timer), not the pack: it is given up and its mark goes with it. A second item refused
        // there keeps the mark (LootRetryTimingTests.FullMainPackRefusals).
        Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 3, "three tries into the main pack, each after the last one's refusal");
        Check.True(FakeHost.ExternalMoves.Where(m => m.Id == Gem).All(m => m.Target == Player), "all into the main pack");
        Check.True(FakeHost.Logs.Any(l => l.Contains("the main pack took none of 3 tries") && l.Contains("treating it as full") && l.Contains("nowhere else to put it")),
            "the refusing pack is judged full, and there is nowhere else to go, said once");
        Check.Eq(FakeHost.Logs.Count(l => l.Contains("took none of 3 tries")), 1, "said once");
        Check.True(FakeHost.Logs.Any(l => l.Contains("pickup failed for")), "the gem is given up after its three tries, not sent round again");
        Check.True(FakeHost.Logs.Any(l => l.Contains("the only place loot can go")), "one item's refusals: its mark goes with it");
        Check.False(bot.Get<RynthCore.Plugin.RynthAi.Loot.PackRefusals>("_packRefusals").IsRefused(unchecked((int)Player), Environment.TickCount64),
            "so the main pack is not left out for the next item");
    }

    // A pickup sent while Bloodstone Bolt VII was unanswered came back
    // "too busy" (ACE refuses a pickup while IsBusy); the assess-timeout path skips the busy gate.
    private static void PickupWaitsForCastAnswer()
    {
        BaseWorld(corpsePositioned: true);
        FakeHost.ServerGates = true; // GetCastBusyState, GetUseDoneSeq
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        long t = 80_000_000;
        ActionPacer.Reset(); ActionPacer.Enabled = true; ActionPacer.NowMs = () => t;
        try
        {
            bot.Cache.OnCreateObject(Corpse);
            bot.Cache.Tick();
            bot.Tick(BotActivity.Looting);
            Check.True(FakeHost.Uses.Contains(Corpse), "the corpse is opened");
            ActionPacer.Reset(); ActionPacer.Enabled = true; ActionPacer.NowMs = () => t;   // the open is answered

            // A cast goes out (Combat) and has no answer yet when the contents arrive.
            ActionPacer.Begin(host, PacedKind.Cast, 0, "Bloodstone Bolt VII", "Combat", FakeHost.UseDoneSeq);
            bot.Cache.OnCreateObject(Gem);
            bot.Cache.Tick();
            bot.P.OnViewObjectContents(Corpse);
            for (int i = 0; i < 10; i++) { t += 50; bot.Tick(BotActivity.Looting); Thread.Sleep(10); }
            Check.False(FakeHost.ExternalMoves.Any(m => m.Id == Gem), "no pickup while the cast is unanswered");
            Check.Eq(FakeHost.Logs.Count(l => l.Contains("pickup waits - the server still owes an answer")), 1, "the hold is logged once");

            FakeHost.UseDone(0);   // the cast's answer
            for (int i = 0; i < 100 && !FakeHost.ExternalMoves.Any(m => m.Id == Gem); i++) { t += 50; bot.Tick(BotActivity.Looting); Thread.Sleep(10); }
            Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 1, "the pickup goes on the cast's UseDone");

            // The item stays on the corpse (no answer); the next cast is unanswered when a retry is
            // due (after the answer wait, 2026-10-29: R-20261029-122319-321f).
            ActionPacer.Begin(host, PacedKind.Cast, 0, "Bloodstone Bolt I", "Combat", FakeHost.UseDoneSeq);
            TickFor(bot, (int)RynthAiPlugin.PickupAnswerWaitMinMs + bot.S.LootRetryTimeoutMs + 500);
            Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 1, "no retry while a cast is unanswered");
            FakeHost.UseDone(0);
            TickFor(bot, 300);
            Check.Eq(FakeHost.ExternalMoves.Count(m => m.Id == Gem), 2, "the retry goes once it is answered");
        }
        finally { ActionPacer.Enabled = false; ActionPacer.Reset(); ActionPacer.NowMs = () => Environment.TickCount64; }
    }
    // 2026-10-07: the client takes an item off the corpse list as soon as the move is sent; the
    // corpse was closed then, and the character picked the item up after the corpse closed.
    private static void CloseWaitsForInventory()
    {
        var bot = OpenCorpseAndSendPickup(closeSupported: true);
        FakeHost.Containers[Gem] = 0x7FFFFFF0;   // off the corpse, not in a pack yet
        TickFor(bot, 1500);
        Check.Eq(FakeHost.Closes.Count, 0, "not closed while the item is on its way");
        Check.False(Completed(bot), "not completed either");

        FakeHost.Containers[Gem] = Player;       // in the main pack
        for (int i = 0; i < 200 && FakeHost.Closes.Count == 0; i++)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        Check.Eq(FakeHost.Closes.Count, 1, "closed once the item is in the inventory");
        Check.True(FakeHost.Logs.Any(l => l.Contains("pickup confirmed")), "and the pickup confirmed");
    }

    // 2026-10-11, Silentkelpie: Necrolytic Extracts and Coalesced Aetheria merge into stacks
    // already in the pack (StackableMerge). The server removes the picked object and the client
    // keeps no container for it, so it never "arrived" in the inventory and every such item
    // waited out PickupArriveMaxMs (4 s) before the next pickup. With the 12 s corpse timeout,
    // a corpse with three or four keeps was closed part way through.
    private const uint Gem2 = 0x80261102, Gem3 = 0x80261103;

    private static Bot ThreeGemCorpse(int corpseTimeoutMs)
    {
        BaseWorld(corpsePositioned: true);
        foreach (uint g in new[] { Gem2, Gem3 })
        {
            FakeHost.Names[g] = "Black Opal";
            FakeHost.ItemTypes[g] = ItemTypeGem;
            FakeHost.Containers[g] = Corpse;
            FakeHost.Appraised.Add(g);
        }
        // Stackable, as the real merging items are: only a stack that ends up with no container
        // counts as merged (an unknown item off the corpse with no container is still on its way).
        foreach (uint g in new[] { Gem, Gem2, Gem3 })
        {
            FakeHost.Ints[(g, 11)] = 100;   // MaxStackSize
            FakeHost.Ints[(g, 12)] = 1;     // StackCount
        }
        FakeHost.CloseContainerCalls = true;
        var host = FakeHost.Create(Player);
        var bot = new Bot(host);
        bot.S.LootCorpseTimeoutMs = corpseTimeoutMs;
        bot.Cache.OnCreateObject(Corpse);
        bot.Cache.Tick();
        bot.Tick(BotActivity.Looting);
        Check.True(FakeHost.Uses.Contains(Corpse), "the corpse is opened");
        foreach (uint g in new[] { Gem, Gem2, Gem3 })
            bot.Cache.OnCreateObject(g);
        bot.Cache.Tick();
        FakeHost.GroundContainer = Corpse;
        bot.P.OnViewObjectContents(Corpse);
        return bot;
    }

    /// <summary>Ticks for up to <paramref name="ms"/>; every item whose move went out merges at once.</summary>
    private static long LootWithMerges(Bot bot, int ms, int wantMoves)
    {
        long start = Environment.TickCount64, end = start + ms;
        while (Environment.TickCount64 < end && FakeHost.ExternalMoves.Select(m => m.Id).Distinct().Count() < wantMoves)
        {
            foreach (var m in FakeHost.ExternalMoves)
                FakeHost.Containers[m.Id] = 0;   // merged: gone from the corpse, no container
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
        foreach (var m in FakeHost.ExternalMoves)
            FakeHost.Containers[m.Id] = 0;
        return Environment.TickCount64 - start;
    }

    private static void MergedPickupConfirmedQuickly()
    {
        var bot = ThreeGemCorpse(corpseTimeoutMs: 60_000);
        long took = LootWithMerges(bot, 6000, wantMoves: 2);
        Check.Eq(FakeHost.ExternalMoves.Select(m => m.Id).Distinct().Count(), 2, "the second pickup goes out");
        Check.True(took < 2800, $"the second pickup follows the first merge in about the settle time, not 4 s more (took {took} ms)");
        Check.True(FakeHost.Logs.Any(l => l.Contains("merged into a stack in the pack")), "the confirm says why");
    }

    private static void ManyKeepsBeatTheTimeout()
    {
        // Each merged item takes about PickupSettleMs (1 s) to confirm; three in a row take longer
        // than this corpse timeout, which only an idle corpse should hit.
        var bot = ThreeGemCorpse(corpseTimeoutMs: 2200);
        LootWithMerges(bot, 8000, wantMoves: 3);
        TickFor(bot, 1500);
        var moved = FakeHost.ExternalMoves.Select(m => m.Id).Distinct().ToList();
        Check.Eq(moved.Count, 3, "all three gems are taken (moved: " + string.Join(",", moved.Select(i => $"{i:X8}")) + ")");
        Check.False(FakeHost.Logs.Any(l => l.Contains("abandoning corpse")), "the corpse is not abandoned on the timeout");
    }

    // 2026-11-22: jump-loot from a corpse about 4 m away. The client closed the corpse 1.5-2 s after
    // each jump pickup (outside its use radius at the once-a-second check); the reopen started the
    // item's tries over and the next pickup jumped again, so one corpse was opened and closed for
    // 1-5 minutes. Now the close turns jump-loot off for the corpse, and each close during one item's
    // pickups is one of its tries on that corpse: three, and the item is left.
    private static void JumpLootCloseLoopEnds()
    {
        var oldClock = RynthAiPlugin.CorpseClock;
        var oldPace = ActionPacer.NowMs;
        long t = 60_000_000;
        RynthAiPlugin.CorpseClock = () => t;
        ActionPacer.NowMs = () => t;
        ActionPacer.ForgetLootJump();
        try
        {
            BaseWorld(corpsePositioned: true);
            FakeHost.CloseContainerCalls = true;
            FakeHost.TapJumpCalls = true;
            var host = FakeHost.Create(Player);
            var bot = new Bot(host);
            bot.S.LootJumpEnabled = true;
            bot.S.LootCorpseTimeoutMs = 120_000;
            bot.Set("_vitals", new PlayerVitalsCache { MaxHealth = 100, CurrentHealth = 100, MaxStamina = 100, CurrentStamina = 100, MaxMana = 100, CurrentMana = 100 });
            bot.Cache.OnCreateObject(Corpse);
            bot.Cache.OnCreateObject(Gem);
            for (int i = 0; i < 50; i++) bot.Cache.Tick();

            void TickUntil(Func<bool> done, long maxMs)
            {
                long end = t + maxMs;
                while (t < end && !done()) { t += 20; bot.Tick(BotActivity.Looting); }
            }
            int Opens() => FakeHost.Uses.Count(u => u == Corpse);
            int Moves() => FakeHost.ExternalMoves.Count(m => m.Id == Gem);

            int closes = 0;
            for (int round = 0; round < 8 && !Completed(bot); round++)
            {
                int opens = Opens();
                TickUntil(() => Opens() > opens || Completed(bot), 10_000);
                if (Opens() == opens) break;
                FakeHost.GroundContainer = Corpse;
                bot.P.OnViewObjectContents(Corpse);
                int moves = Moves();
                TickUntil(() => Moves() > moves || Completed(bot), 5_000);
                if (Moves() == moves) break;
                // The hop: about 1.5 s later the client closes the corpse, the gem still on it.
                TickUntil(() => false, 1_500);
                FakeHost.GroundContainer = 0;
                bot.P.OnStopViewingObjectContents(Corpse);
                closes++;
            }
            TickUntil(() => false, 10_000);

            Check.Eq(FakeHost.TapJumps, 1, "only the first pickup jumps; after the corpse closed on it the pickups bend down");
            Check.True(FakeHost.Logs.Any(l => l.Contains("jump-loot is off for this corpse")), "the switch is logged");
            Check.Eq(Moves(), RynthAiPlugin.MaxClosesPerLootItem, $"the gem gets {RynthAiPlugin.MaxClosesPerLootItem} pickups across the reopens, not a fresh 3 tries on every open");
            Check.Eq(closes, RynthAiPlugin.MaxClosesPerLootItem, "and the corpse closed on each of them");
            Check.True(FakeHost.Logs.Any(l => l.Contains($"closed during its pickup {RynthAiPlugin.MaxClosesPerLootItem} times")), "leaving the gem is logged");
            Check.True(Opens() <= RynthAiPlugin.MaxClosesPerLootItem + 1, $"no reopen loop: {Opens()} opens");
            Check.True(Completed(bot), "the corpse is finished once the gem is left");
        }
        finally
        {
            RynthAiPlugin.CorpseClock = oldClock;
            ActionPacer.NowMs = oldPace;
            ActionPacer.ForgetLootJump();
        }
    }

    private static void TickFor(Bot bot, int ms)
    {
        long end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            bot.Tick(BotActivity.Looting);
            Thread.Sleep(10);
        }
    }
}
