using System;
using System.IO;
using RynthCore.Plugin.RynthAi;
using RynthCore.Plugin.RynthAi.Meta;
using RynthCore.RynthAiHostTests.Tests;
using RynthCore.RynthAiTests.Harness;

namespace RynthCore.RynthAiHostTests;

// Offline tests for RynthAi's host-bound logic: loot rule matching and metas. Each test prints
// PASS / FAIL, or KNOWN for a registered real bug (which does not fail the run).
//
// Run: dotnet run -c Release                 (all tests)
//      dotnet run -c Release -- vtank        (tests whose name contains "vtank")
internal static class Program
{
    /// <summary>Scratch folder next to the exe for files tests write. Emptied at start.</summary>
    public static string TempRoot { get; } = Path.Combine(AppContext.BaseDirectory, "scratch");

    /// <summary>DungeonHazardStore's folder before Main pointed it at the scratch folder.</summary>
    public static string LiveHazardFolder { get; private set; } = "";

    /// <summary>DungeonRouteMaker's folder (NavProfiles) before Main pointed it at the scratch folder.</summary>
    public static string LiveRouteFolder { get; private set; } = "";

    /// <summary>CreatureProfileStore's folder before Main pointed it at the scratch folder.</summary>
    public static string LiveCreatureFolder { get; private set; } = "";

    /// <summary>DungeonHazardSurfaces' folder (HazardTextures.txt) before Main pointed it at the scratch folder.</summary>
    public static string LiveHazardTextureFolder { get; private set; } = "";

    private static int Main(string[] args)
    {
        if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true);
        Directory.CreateDirectory(TempRoot);

        // SAFETY: the expression engine reads and writes pvars/gvars (and reads ItemGiver
        // profiles) under C:\Games\RynthSuite\RynthAi. Point them at the scratch folder before
        // any engine exists. The "expr: safety" test checks this held.
        ExpressionEngine.PvarsDir = Path.Combine(TempRoot, "pvars");
        ExpressionEngine.GvarsPath = Path.Combine(TempRoot, "gvars.txt");
        ExpressionEngine.ItemGiverDir = Path.Combine(TempRoot, "ItemGiver");
        // The dungeon map bake writes floor plans under C:\Games\RynthSuite\RynthAi\Maps.
        RynthCore.Plugin.RynthAi.Maps.DungeonMapBake.CacheDir = Path.Combine(TempRoot, "Maps");
        // A sighted lava/acid hotspot is persisted under C:\Games\RynthSuite\RynthAi\DungeonHazards.
        LiveHazardFolder = RynthCore.Plugin.RynthAi.DungeonHazardStore.Folder;
        RynthCore.Plugin.RynthAi.DungeonHazardStore.Folder = Path.Combine(TempRoot, "DungeonHazards");
        // Camp spots are saved under C:\Games\RynthSuite\RynthAi\CampSpots.
        RynthCore.Plugin.RynthAi.Camp.CampSpotFile.Folder = Path.Combine(TempRoot, "CampSpots");
        // Detector C's flagged floor textures are persisted to C:\Games\RynthSuite\RynthAi\HazardTextures.txt.
        LiveHazardTextureFolder = RynthCore.Plugin.RynthAi.DungeonHazardSurfaces.Folder;
        RynthCore.Plugin.RynthAi.DungeonHazardSurfaces.Folder = Path.Combine(TempRoot, "HazardTextures");
        RynthCore.Plugin.RynthAi.DungeonHazardSurfaces.Reload();
        // Dungeon routes (/ra dunroute, /ra dunpatrol-save, RynthAi.Routes) are saved to C:\Games\RynthSuite\RynthAi\NavProfiles.
        LiveRouteFolder = RynthCore.Plugin.RynthAi.DungeonRouteMaker.Folder;
        RynthCore.Plugin.RynthAi.DungeonRouteMaker.Folder = Path.Combine(TempRoot, "NavProfiles");
        // Appraised creatures are saved to C:\Games\RynthSuite\RynthAi\CreatureData\creatures.json.
        LiveCreatureFolder = RynthCore.Plugin.RynthAi.CreatureData.CreatureProfileStore.Folder;
        RynthCore.Plugin.RynthAi.CreatureData.CreatureProfileStore.Folder = Path.Combine(TempRoot, "CreatureData");
        // /ub equip create writes an equipment profile into C:\Games\RynthSuite\RynthAi\LootProfiles.
        RynthCore.Plugin.RynthAi.RynthAiPlugin.UbEquipFolder = Path.Combine(TempRoot, "UbEquip");

        // Spell names (item spells, spell expiry by name) come from the plugin's embedded table.
        SpellDatabase.Load();
        // ACECustom spell catalog (Spells window, buff profiles), also embedded in the plugin.
        SpellCatalog.EnsureLoaded(Console.WriteLine);

        var runner = new Runner();
        NativeLootTests.Register(runner);
        VTankLootTests.Register(runner);
        LootRuleMatchTests.Register(runner);
        LootLateIdTests.Register(runner);
        LootWandTests.Register(runner);
        LootRaresModeTests.Register(runner);
        LootChatLineTests.Register(runner);
        ItemInfoTextColorTests.Register(runner);
        ItemInfoPartColorTests.Register(runner);
        LootSurveyTests.Register(runner);
        PropertyDumpTests.Register(runner);
        T11LootTests.Register(runner);
        MagItemDescriberTests.Register(runner);
        ExpressionTests.Register(runner);
        MetaTests.Register(runner);
        MetaCommandAuditTests.Register(runner);
        SelfTestMetaTests.Register(runner);
        NoKillTests.Register(runner);
        MetaSchedulerTests.Register(runner);
        NavEngineTests.Register(runner);
        FollowLeaderTests.Register(runner);
        NavReachTests.Register(runner);
        NavResumeTests.Register(runner);
        RynthNavWalkTests.Register(runner);
        PatrolDoorwayTests.Register(runner);
        PatrolSettingsTests.Register(runner);
        PatrolPocketTests.Register(runner);
        PatrolPortalTests.Register(runner);
        LedgeTests.Register(runner);
        DunNavToTests.Register(runner);
        StraightenTests.Register(runner);
        HoleTests.Register(runner);
        PlannerObjectTests.Register(runner);
        StuckOpeningTests.Register(runner);
        BlockedDoorwayTests.Register(runner);
        StaticCollisionTests.Register(runner);
        StackedStepTests.Register(runner);
        JumpDownTests.Register(runner);
        NavJumpStepTests.Register(runner);
        StuckLogAndCornerTests.Register(runner);
        ObstacleMergeTests.Register(runner);
        PlacedObjectTests.Register(runner);
        PlacedBandTests.Register(runner);
        DunRouteTests.Register(runner);
        DunExploreTests.Register(runner);
        CampTests.Register(runner);
        BuffTests.Register(runner);
        BuffItemsTests.Register(runner);
        SpellCatalogTests.Register(runner);
        CombatMathTests.Register(runner);
        WeaponTests.Register(runner);
        RuleMatchTests.Register(runner);
        RadarSnapshotTests.Register(runner);
        AmmoTests.Register(runner);
        MissileAmmoSwapTests.Register(runner);
        VTankYieldTests.Register(runner);
        OffhandTests.Register(runner);
        HandSwapTests.Register(runner);
        OutdoorHuntTests.Register(runner);
        HuntOnLoginTests.Register(runner);
        AnimStuckWatchTests.Register(runner);
        AnimStuckNavTests.Register(runner);
        RecallRetryTests.Register(runner);
        KeepHuntingAfterDeathTests.Register(runner);
        HuntBuildingTests.Register(runner);
        BuildingFurnitureTests.Register(runner);
        FloodPerfTests.Register(runner);
        LootSalvageTests.Register(runner);
        LootCorpseTests.Register(runner);
        LootRetryTimingTests.Register(runner);
        LootClaimMismatchTests.Register(runner);
        LootKillerHoldTests.Register(runner);
        LootRightsTests.Register(runner);
        BoostNavTests.Register(runner);
        NavHeadingTests.Register(runner);
        LootNothingLineTests.Register(runner);
        ChatPassTests.Register(runner);
        LootPerDayTests.Register(runner);
        ChestLootTests.Register(runner);
        ItemToolTests.Register(runner);
        TimedCommandsTests.Register(runner);
        CommandButtonsTests.Register(runner);
        VanishedItemTests.Register(runner);
        KitUsedUpTests.Register(runner);
        VitalWandGateTests.Register(runner);
        KitSkillTests.Register(runner);   // R-20261208-195041-e555: no kit with Healing untrained
        OwnCorpseTests.Register(runner);
        UseRefusalTests.Register(runner);
        IdlePeaceDangerTests.Register(runner);
        StanceHoldTests.Register(runner);
        CorpseKillerTests.Register(runner);
        VitalsTests.Register(runner);
        HealOthersTests.Register(runner);   // Heal Others (2026-12-14)
        DispelItemTests.Register(runner);
        DispelSelfTests.Register(runner);
        HandCastTests.Register(runner);
        MultiTargetTests.Register(runner);
        CastSafetyTests.Register(runner);
        HealLatencyTests.Register(runner);
        HealGraceTests.Register(runner);
        ZeroHealTests.Register(runner);
        HealHoldTests.Register(runner);
        HealUpSpeedTests.Register(runner);
        MacroStopSourceTests.Register(runner);
        BlastTests.Register(runner);
        ArcWhenClearTests.Register(runner);
        WallTests.Register(runner);
        RingTests.Register(runner);
        VtRingImportTests.Register(runner);
        CombatHookTests.Register(runner);
        UseAtLoginTests.Register(runner);
        LearnSpellsTests.Register(runner);
        AttackLatencyTests.Register(runner);
        TargetingTests.Register(runner);
        LootAddItemTests.Register(runner);
        GiveTests.Register(runner);
        UbCompatTests.Register(runner);
        UbInventoryTests.Register(runner);
        MetaAuditTests.Register(runner);
        MetaSampleCompatTests.Register(runner);
        IdRefusalTests.Register(runner);
        DungeonMapBakeTests.Register(runner);
        MonsterEditorTests.Register(runner);
        InstallPathsTests.Register(runner);
        PetRefillTests.Register(runner);
        PetSummonStopsTests.Register(runner);
        PetNotAnEssenceTests.Register(runner);
        PetSkillGateTests.Register(runner);
        MonsterSpeciesTests.Register(runner);
        PetSelectionTests.Register(runner);
        PetElementTests.Register(runner);
        AutoStackTests.Register(runner);
        AutoVendorSplitTests.Register(runner);
        AutoVendorZeroRateTests.Register(runner);
        AutoVendorZeroPayTests.Register(runner);
        AutoVendorFoldersTests.Register(runner);
        BackAwayTests.Register(runner);
        ServerPluginForwardTests.Register(runner);
        IgnoreMonsterTests.Register(runner);
        WorldCacheTypedTests.Register(runner);
        VendorFlagTests.Register(runner);
        LootByNameTests.Register(runner);
        NearbyChestTests.Register(runner);
        NavOverlayTests.Register(runner);
        NavMarkerBeaconTests.Register(runner);
        ActionPacingTests.Register(runner);
        FirstRunSetupTests.Register(runner);
        HazardEscapeTests.Register(runner);
        HazardFloorTests.Register(runner);
        ManaStoneChoiceTests.Register(runner);
        CustomDebuffTests.Register(runner);
        DebuffRenewTests.Register(runner);
        VoidDebuffTests.Register(runner);
        DebuffPassTests.Register(runner);
        RunawayTests.Register(runner);
        DebuffWandTests.Register(runner);
        ProfileLoadTests.Register(runner);
        SettingChangeLogTests.Register(runner);
        ActivityInterfaceTests.Register(runner);
        CastNoDamageTests.Register(runner);
        ManaReserveTests.Register(runner);
        DamageRowsTests.Register(runner);
        ShieldFacingTests.Register(runner);
        SharedNavSelectionTests.Register(runner);
        NavMapEditTests.Register(runner);
        NavPanelTests.Register(runner);
        LootSpeedTests.Register(runner);
        MeleeStallTests.Register(runner);
        NativeAttackTests.Register(runner);
        ServerMenuTests.Register(runner);
        MiniRemoteMoveTests.Register(runner);
        SessionDeathTests.Register(runner);
        SessionBankProfileTests.Register(runner);
        SectionsTests.Register(runner);
        ItemsCleanTests.Register(runner);
        DeathRecallTests.Register(runner);
        InventoryAttributeFilterTests.Register(runner);
        StuckCastTests.Register(runner);
        KillNoticeTests.Register(runner);
        PredictedKillReclaimTests.Register(runner);
        PacerEdgeTests.Register(runner);
        RecoveryRetryTests.Register(runner);
        HpFailsafeTests.Register(runner);
        PluginFixTests.Register(runner);
        BuffChainTests.Register(runner);
        ShieldBuffTests.Register(runner);
        HeldItemBuffTests.Register(runner);
        BuffTimerAgeTests.Register(runner);
        WeaponAuraTests.Register(runner);
        RebuffWhenIdleTests.Register(runner);
        LootPacingTests.Register(runner);
        LootJumpTests.Register(runner);
        CorpseCloseTests.Register(runner);
        VTankHotkeyTests.Register(runner);
        FightSelectedTests.Register(runner);
        OneTouchHealTests.Register(runner);
        ItemHudCountTests.Register(runner);
        SaveFailureTests.Register(runner);
        EnvironmentImpactTests.Register(runner);
        SkCombatAddonTests.Register(runner);
        DirtyFightingRotationTests.Register(runner);
        DoorTests.Register(runner);
        DoorLosTests.Register(runner);
        ServerPolicyTests.Register(runner);
        PatrolModeTests.Register(runner);
        BlankLoadTests.Register(runner);
        CallStateRepairTests.Register(runner);
        ProfileButtonTests.Register(runner);
        MonsterProfileTests.Register(runner);
        ProfileLockTests.Register(runner);
        ServerFolderTests.Register(runner);
        ProfileStartTests.Register(runner);
        NamedLayoutRowTests.Register(runner);
        GiveProfileTests.Register(runner);
        TinkerTests.Register(runner);
        KitRunnerTests.Register(runner);
        KitAutoPluginTests.Register(runner);
AmmoAutoPluginTests.Register(runner);
        LauncherSwapTests.Register(runner);
        MissileCraftingTests.Register(runner);
        SelfRatingsTests.Register(runner);
        ServerHubClientLookupTests.Register(runner);
        UbMtSafetyTests.Register(runner);
        DifficultyTierTests.Register(runner);
        MobLocationTests.Register(runner);
        TickIsolationTests.Register(runner);
        ChoresInFightTests.Register(runner);
        AetheriaUnboxTests.Register(runner);
        AutoConfirmCraftTests.Register(runner);
        CommandReplyTests.Register(runner);
        MonsterStatsTests.Register(runner);
        MetaSaveTests.Register(runner);
        MetaEmbedNavTests.Register(runner);
        MetaResumeTests.Register(runner);
        FellowOpenTests.Register(runner);
        WieldBanTests.Register(runner);
        ActiveGearTests.Register(runner);
        TradeShopPluginTests.Register(runner);
        LosWallTests.Register(runner);
        LastLookTests.Register(runner);
        BuffBotTests.Register(runner);
        FeatureSearchTests.Register(runner);
        FeatureCatalogTests.Register(runner);
        AcMapsTests.Register(runner);
        LootProfilePickerTests.Register(runner);
        RechargeHoldTests.Register(runner);
        LosLineTests.Register(runner);
        SceneryPrecisionTests.Register(runner);
        EditorWindowsTests.Register(runner);
        FloorPatrolTests.Register(runner);
        return runner.Run("RynthAi host tests", args.Length > 0 ? args[0] : null);
    }
}
