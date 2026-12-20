/*
name: Champion Drakath LW
description: Four-player CoreLoneWolf Army script for Champion Drakath.
tags: ultra, champion drakath, weekly, army, corelonewolf
*/

//cs_include Scripts/CoreBots.cs
//cs_include Scripts/CoreAdvanced.cs
//cs_include Scripts/UltrasLW/CoreLoneWolf.cs
using System;
using System.Collections.Generic;
using Skua.Core.Interfaces;
using Skua.Core.Options;

#nullable enable

public class UltraDrakath_LW
{
    public enum ArmyComposition
    {
        Default,
        Stable,
        Reliable,
        Optimized,
        Pay2Win,
        Pay2Win2,
        Pay2Win3,
        Test,
        Test2,
        Test3,
        Test4,
        Test5,
        Test6,
    }

    private enum FightResult
    {
        Defeated,
        Reset,
        Stopped,
    }

    private IScriptInterface Bot => IScriptInterface.Instance;
    private CoreBots Core => CoreBots.Instance;
    private static readonly CoreLoneWolf LoneWolf = new();

    private static readonly int[] StoneCrusherTauntThresholds =
    {
        16_500_000,
        12_500_000,
        6_200_000,
    };

    private static readonly int[] ArchPaladinTauntThresholds =
    {
        18_500_000,
        14_500_000,
        8_200_000,
        4_200_000,
    };

    private static readonly int[] AdjustedStoneCrusherTauntThresholds =
    {
        16_500_000,
        12_500_000,
        6_500_000,
    };

    private static readonly int[] AdjustedArchPaladinTauntThresholds =
    {
        18_500_000,
        14_500_000,
        8_500_000,
        4_500_000,
    };

    private static readonly int[] Pay2WinLegionRevenantTauntThresholds =
    {
        18_500_000,
        14_500_000,
    };

    private static readonly int[] Pay2WinArchPaladinTauntThresholds =
    {
        16_500_000,
        12_500_000,
        8_500_000,
        6_500_000,
        4_500_000,
    };

    private static readonly int[] Pay2Win2PaladinChronomancerTauntThresholds =
    {
        18_500_000,
        14_500_000,
        8_500_000,
        6_500_000,
        4_500_000,
    };

    private static readonly int[] Pay2Win2LordOfOrderTauntThresholds =
    {
        16_500_000,
        12_500_000,
    };

    private const string LogPrefix = "Champion Drakath LW";
    private const string SyncFileName = "UltraDrakath_LW.sync";
    private const string MapName = "championdrakath";
    private const string SafeCell = "Enter";
    private const string SafePad = "Spawn";
    private const string BossCell = "r2";
    private const string BossPad = "Left";
    private const string EnrageScroll = "Scroll of Enrage";
    private const int UltraQuestId = 8300;
    private const int PrerequisiteQuestId = 3881;
    private const string PrerequisiteQuestName = "The Final Showdown!";
    private const int MinimumLevel = 80;
    private const int BossMapId = 1;
    private const int FightPollDelay = 150;
    private const int RespawnPollDelay = 500;
    private const int MaxFightAttempts = 3;

    private string playerAlias = string.Empty;
    private bool isTaunter;
    private int privateRoomNumber;
    private ArmyComposition armyComposition;
    private bool autoComposition;
    private bool masterMode;
    private UltraRunResult runResult = UltraRunResult.Failed;
    private bool UsesApLooTestRules =>
        armyComposition is ArmyComposition.Test3 or ArmyComposition.Test4
            or ArmyComposition.Test5 or ArmyComposition.Test6;
    private bool IsTestKingsEcho =>
        (armyComposition is ArmyComposition.Test or ArmyComposition.Test3)
        && LoneWolf.IsArmyPlayer(1);

    public string OptionsStorage = "UltraDrakath_LW";
    public bool DontPreconfigure = true;
    public List<IOption> Options = new()
    {
        LoneWolf.player1,
        LoneWolf.player2,
        LoneWolf.player3,
        LoneWolf.player4,
        new Option<ArmyComposition>(
            "ArmyComposition",
            "Army Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nOptimized: Chaos Slayer / SC / AP / LOO\nPay2Win: Guardian / AP / LR / LOO\nPay2Win2: Guardian / PCM / LR / LOO\nPay2Win3: Martial Artist / PCM / LR / LOO\nTest: KE / SoF / LR / AP\nTest2: AI / SoF / LR / AP\nTest3: KE / SoF / AP / LOO\nTest4: AI / SoF / AP / LOO\nTest5: Chaos Slayer / SoF / AP / LOO\nTest6: PhCM / SoF / AP / LOO",
            ArmyComposition.Default
        ),
        new Option<bool>(
            "AutoComposition",
            "Automatic Composition",
            "Automatically select a supported composition and assign available classes across the configured accounts. Overrides the manual Army Composition selection.",
            false
        ),
        new Option<int>(
            "PrivateRoomNumber",
            "Private Room Number",
            "Private room number from 1001 through 99999.",
            0
        ),
        new Option<bool>(
            "UsePotions",
            "Use Potions",
            "Prepare and use the assigned potion loadout.",
            true
        ),
        new Option<bool>(
            "UseEnhancements",
            "Use Enhancements",
            "Prepare the assigned enhancement loadout.",
            true
        ),
        CoreBots.Instance.SkipOptions,
    };

    public void ScriptMain(IScriptInterface Bot)
    {
        Bot.Skills.Stop();
        Bot.Options.InfiniteRange = true;
        LoneWolf.SetAntiLag();
        Bot.Config?.Configure();

        try
        {
            Run();
        }
        finally
        {
            LoneWolf.StopSkillEngine();
        }
    }

    public UltraRunResult RunFromMaster()
    {
        masterMode = true;
        runResult = UltraRunResult.Failed;
        Bot.Skills.Stop();
        Bot.Options.InfiniteRange = true;

        try
        {
            Run();
        }
        finally
        {
            LoneWolf.StopSkillEngine();
            masterMode = false;
        }

        return runResult;
    }

    private void Run()
    {
        if (!ValidateOptions())
            return;

        if (!LoneWolf.StartArmySync(SyncFileName, 4, masterMode ? "Setup" : null))
            return;

        if (autoComposition && !TryAutoSelectComposition())
            return;

        if (
            !LoneWolf.ValidateUltraAccess(
                UltraQuestId,
                PrerequisiteQuestId,
                PrerequisiteQuestName,
                MinimumLevel,
                LogPrefix,
                GetClassPreset().ClassName
            )
        )
            return;

        playerAlias = GetPlayerAlias();
        isTaunter = armyComposition switch
        {
            _ when UsesApLooTestRules
                || armyComposition is ArmyComposition.Test or ArmyComposition.Test2 =>
                LoneWolf.IsArmyPlayer(3) || LoneWolf.IsArmyPlayer(4),
            ArmyComposition.Pay2Win2 or ArmyComposition.Pay2Win3 =>
                LoneWolf.IsArmyPlayer(2) || LoneWolf.IsArmyPlayer(4),
            _ => LoneWolf.IsArmyPlayer(2) || LoneWolf.IsArmyPlayer(3),
        };

        ClassPreset preset = GetClassPreset();
        if (
            LoneWolf.IsArmyPlayer(1)
            && (
                armyComposition is ArmyComposition.Pay2Win3
            )
        )
            preset.CapeEnhancement = CapeSpecial.Lament;

        if (UsesApLooTestRules)
        {
            if (LoneWolf.IsArmyPlayer(2))
            {
                preset.CapeEnhancement = CapeSpecial.Absolution;
                preset.HelmEnhancement = HelmSpecial.None;
            }
            else if (LoneWolf.IsArmyPlayer(1) || LoneWolf.IsArmyPlayer(3))
                preset.CapeEnhancement = CapeSpecial.Lament;
        }
        else if (armyComposition is ArmyComposition.Test or ArmyComposition.Test2)
        {
            preset.CapeEnhancement = armyComposition == ArmyComposition.Test2 && LoneWolf.IsArmyPlayer(2)
                ? CapeSpecial.Absolution
                : CapeSpecial.Lament;
            if (LoneWolf.IsArmyPlayer(2) || LoneWolf.IsArmyPlayer(3))
                preset.HelmEnhancement = HelmSpecial.None;
        }
        else if (
            armyComposition == ArmyComposition.Pay2Win2
            || armyComposition == ArmyComposition.Pay2Win3
        )
        {
            if (LoneWolf.IsArmyPlayer(2))
                preset.CapeEnhancement = CapeSpecial.Lament;
            else if (LoneWolf.IsArmyPlayer(3))
            {
                preset.WeaponEnhancement = WeaponSpecial.Ravenous;
                preset.HelmEnhancement = HelmSpecial.None;
                preset.CapeEnhancement = CapeSpecial.Lament;
                preset.CombatPotion = "Felicitous Philtre";
            }
            else if (LoneWolf.IsArmyPlayer(4))
                preset.HelmEnhancement = HelmSpecial.Forge;
        }
        else if (
            armyComposition is ArmyComposition.Pay2Win
        )
        {
            if (LoneWolf.IsArmyPlayer(2))
            {
                preset.WeaponEnhancement = WeaponSpecial.Valiance;
                preset.CapeEnhancement = CapeSpecial.Lament;
            }
            else if (LoneWolf.IsArmyPlayer(3))
            {
                preset.WeaponEnhancement = WeaponSpecial.Ravenous;
                preset.HelmEnhancement = HelmSpecial.None;
                preset.CapeEnhancement = CapeSpecial.Lament;
                preset.Tonic = "Fate Tonic";
            }
            else if (LoneWolf.IsArmyPlayer(4))
                preset.CombatPotion = "Felicitous Philtre";
        }
        else
        {
            if (
                LoneWolf.IsArmyPlayer(3)
                || (
                    (
                        armyComposition == ArmyComposition.Default
                        || armyComposition == ArmyComposition.Reliable
                    )
                    && LoneWolf.IsArmyPlayer(1)
                )
            )
                preset.CapeEnhancement = CapeSpecial.Penitence;
            else if (preset.CapeEnhancement == CapeSpecial.Vainglory)
                preset.CapeEnhancement = CapeSpecial.Lament;
        }

        if (isTaunter)
            preset.CombatPotion = null;

        Core.Logger($"{LogPrefix} started as {playerAlias} using {armyComposition} composition.");

        LoneWolf.AcceptUltraQuest(UltraQuestId);

        if (!Prepare(preset) || !Sync("SETUP_DONE"))
            return;

        if (!RunFightAttempts(preset) || !Sync("BOSS_DEFEATED"))
            return;

        Core.Jump(SafeCell, SafePad);

        LoneWolf.CompleteUltraQuest(UltraQuestId);

        if (Bot.ShouldExit || !Sync("FINISH"))
            return;

        StopArmy();
        runResult = UltraRunResult.Completed;
    }

    private bool RunFightAttempts(ClassPreset preset)
    {
        for (
            int fightAttempt = 1;
            fightAttempt <= MaxFightAttempts && !Bot.ShouldExit;
            fightAttempt++
        )
        {
            Core.Join($"{MapName}-{privateRoomNumber}", SafeCell, SafePad);

            if (!PrepareSafeRoom(preset) || !Sync("FIGHT_READY"))
                return false;

            Core.Jump(BossCell, BossPad);

            if (Bot.ShouldExit || !Sync("START_FIGHT"))
                return false;

            FightResult result = Fight(preset, fightAttempt);
            if (result == FightResult.Defeated)
                return true;

            if (result != FightResult.Reset || !HandleFightReset(fightAttempt))
                return false;

            if (fightAttempt >= MaxFightAttempts)
            {
                StopArmyAfterFailedAttempts();
                runResult = UltraRunResult.AttemptsExhausted;
                return false;
            }
        }

        return false;
    }

    private bool ValidateOptions()
    {
        armyComposition = GetUltraOption<ArmyComposition>(
            "ChampionDrakathComposition",
            "ArmyComposition"
        );
        autoComposition = GetSetupOption<bool>("AutoComposition");
        privateRoomNumber = GetSetupOption<int>("PrivateRoomNumber");
        return LoneWolf.ValidatePrivateRoomNumber(privateRoomNumber);
    }

    private bool Prepare(ClassPreset preset)
    {
        Core.Logger($"{LogPrefix} {playerAlias} starting setup.");

        LoneWolf.EquipClass(preset);
        if (Bot.ShouldExit)
            return false;

        if (GetSetupOption<bool>("UseEnhancements"))
            LoneWolf.PrepareEnhancements(
                preset.BaseEnhancement,
                preset.CapeEnhancement,
                preset.HelmEnhancement,
                preset.WeaponEnhancement,
                weaponFallbacks: preset.WeaponEnhancementFallbacks
            );

        if (GetSetupOption<bool>("UsePotions"))
        {
            if (
                (
                    UsesApLooTestRules
                    || armyComposition == ArmyComposition.Pay2Win2
                    || armyComposition == ArmyComposition.Pay2Win3
                )
                && LoneWolf.IsArmyPlayer(2)
            )
                preset.Elixir = LoneWolf.GetDivineElixir(
                    preset,
                    playerAlias,
                    LogPrefix
                );

            LoneWolf.PreparePotions(preset.Tonic, preset.Elixir, preset.CombatPotion);
        }

        if (isTaunter)
            LoneWolf.PrepareScrolls(EnrageScroll);

        if (Bot.ShouldExit)
            return false;

        Core.Logger($"{LogPrefix} {playerAlias} finished setup.");
        return true;
    }

    private bool PrepareSafeRoom(ClassPreset preset)
    {
        if (GetSetupOption<bool>("UsePotions"))
            LoneWolf.UsePotions(preset.Tonic, preset.Elixir, preset.CombatPotion);

        if (isTaunter)
            LoneWolf.EquipScroll(EnrageScroll);

        if (IsTestKingsEcho)
        {
            Bot.Sleep(750);
            Bot.Skills.UseSkill(2);
            Bot.Sleep(750);
            Bot.Skills.UseSkill(1);
            Bot.Sleep(750);
        }
        else if (
            (
                armyComposition != ArmyComposition.Pay2Win2
                && armyComposition != ArmyComposition.Pay2Win3
            )
            || !LoneWolf.IsArmyPlayer(2)
        )
            LoneWolf.GenericPrebuff();

        return !Bot.ShouldExit;
    }

    private FightResult Fight(ClassPreset preset, int fightAttempt)
    {
        int[] tauntThresholds = GetTauntThresholds();
        int tauntIndex = 0;
        bool hasTauntCutoff = UsesApLooTestRules
            ? LoneWolf.IsArmyPlayer(4)
            : (armyComposition is ArmyComposition.Test or ArmyComposition.Test2)
                && LoneWolf.IsArmyPlayer(3);

        LoneWolf.StartSkillEngine(
            preset.Skills,
            playerAlias,
            isTaunter,
            LogPrefix,
            preset.SkillMode,
            useSurvivalSkill: !IsTestKingsEcho,
            maintainedPotion: !isTaunter
                && GetSetupOption<bool>("UsePotions")
                    ? preset.CombatPotion
                    : null
        );
        Core.Logger($"{LogPrefix} {playerAlias} started fighting.");

        while (!Bot.ShouldExit)
        {
            if (!LoneWolf.IsMonsterAlive(BossMapId))
                break;

            if (LoneWolf.ShouldResetFight(fightAttempt))
            {
                LoneWolf.StopSkillEngine();
                return FightResult.Reset;
            }

            if (!Bot.Player.Alive)
            {
                Core.Logger($"{LogPrefix} {playerAlias} died.");

                while (!Bot.ShouldExit && !Bot.Player.Alive)
                {
                    if (LoneWolf.ShouldResetFight(fightAttempt))
                    {
                        LoneWolf.StopSkillEngine();
                        return FightResult.Reset;
                    }

                    Bot.Sleep(RespawnPollDelay);
                }

                if (Bot.ShouldExit)
                    break;

                if (!LoneWolf.IsMonsterAlive(BossMapId))
                    break;

                if (LoneWolf.ShouldResetFight(fightAttempt))
                {
                    LoneWolf.StopSkillEngine();
                    return FightResult.Reset;
                }

                Core.Logger($"{LogPrefix} {playerAlias} respawned.");

                if (
                    LoneWolf.IsMonsterAlive(BossMapId)
                    && (Bot.Player.Cell != BossCell || Bot.Player.Pad != BossPad)
                )
                    Core.Jump(BossCell, BossPad);

                continue;
            }

            int bossHealth = LoneWolf.GetMonsterHP(BossMapId);
            LoneWolf.MaintainTarget(BossMapId);

            if (
                tauntIndex < tauntThresholds.Length
                && bossHealth > 0
                && (!hasTauntCutoff || bossHealth >= 10_000_000)
                && bossHealth <= tauntThresholds[tauntIndex]
            )
            {
                int threshold = tauntThresholds[tauntIndex];
                LoneWolf.RequestAbsolutePriorityTaunt(BossMapId);
                tauntIndex++;
                Core.Logger(
                    $"{LogPrefix} {playerAlias} requested taunt at {threshold} HP."
                );
            }

            Bot.Sleep(FightPollDelay);
        }

        LoneWolf.StopSkillEngine();

        if (Bot.ShouldExit)
            return FightResult.Stopped;

        Core.Logger($"{LogPrefix} {playerAlias} confirmed Champion Drakath defeated.");
        return FightResult.Defeated;
    }

    private bool HandleFightReset(int fightAttempt)
    {
        LoneWolf.StopSkillEngine();
        Bot.Combat.CancelTarget();

        while (!Bot.ShouldExit && !Bot.Player.Alive)
        {
            LoneWolf.ShouldResetFight(fightAttempt);
            Bot.Sleep(RespawnPollDelay);
        }

        if (Bot.ShouldExit)
            return false;

        LoneWolf.ShouldResetFight(fightAttempt);
        Core.Jump(SafeCell, SafePad);

        if (!IsInSafeRoom())
        {
            Core.Logger(
                $"{LogPrefix} {playerAlias} could not reach the safe room after reset.",
                "HandleFightReset",
                messageBox: true,
                stopBot: true
            );
            return false;
        }

        return Sync($"FIGHT_RESET_{fightAttempt}_SAFE");
    }

    private void StopArmyAfterFailedAttempts()
    {
        if (masterMode)
        {
            if (LoneWolf.IsArmyAccount(1))
                LoneWolf.StopArmySync("ATTEMPTS_EXHAUSTED");
            else
                LoneWolf.SyncArmy("STOP_CHECK");

            Core.Logger(
                $"{LogPrefix} failed after {MaxFightAttempts} fight attempts.",
                "RunFightAttempts"
            );
            return;
        }

        if (LoneWolf.IsArmyAccount(1))
            LoneWolf.StopArmySync("ATTEMPTS_EXHAUSTED");
        else
            LoneWolf.SyncArmy("STOP_CHECK");

        Core.Logger(
            $"{LogPrefix} failed after {MaxFightAttempts} fight attempts.",
            "RunFightAttempts",
            messageBox: true,
            stopBot: true
        );
    }

    private bool IsInSafeRoom() =>
        string.Equals(Bot.Player.Cell, SafeCell, StringComparison.OrdinalIgnoreCase);

    private T GetSetupOption<T>(string optionName)
        where T : IConvertible =>
        (masterMode
            ? Bot.Config!.Get<T>("Setup", optionName)
            : Bot.Config!.Get<T>(optionName))!;

    private T GetUltraOption<T>(string masterOptionName, string standaloneOptionName)
        where T : IConvertible =>
        (masterMode
            ? Bot.Config!.Get<T>("Weekly_Ultras", masterOptionName)
            : Bot.Config!.Get<T>(standaloneOptionName))!;

    private int[] GetTauntThresholds()
    {
        if (armyComposition is ArmyComposition.Test or ArmyComposition.Test2)
        {
            if (LoneWolf.IsArmyPlayer(4))
                return Pay2WinArchPaladinTauntThresholds;

            return LoneWolf.IsArmyPlayer(3)
                ? Pay2WinLegionRevenantTauntThresholds
                : Array.Empty<int>();
        }

        if (
            armyComposition is ArmyComposition.Pay2Win
        )
        {
            if (LoneWolf.IsArmyPlayer(2))
                return Pay2WinArchPaladinTauntThresholds;

            return LoneWolf.IsArmyPlayer(3)
                ? Pay2WinLegionRevenantTauntThresholds
                : Array.Empty<int>();
        }

        if (
            UsesApLooTestRules
            || armyComposition is ArmyComposition.Pay2Win2 or ArmyComposition.Pay2Win3
        )
        {
            if (LoneWolf.IsArmyPlayer(UsesApLooTestRules ? 3 : 2))
                return Pay2Win2PaladinChronomancerTauntThresholds;

            return LoneWolf.IsArmyPlayer(4)
                ? Pay2Win2LordOfOrderTauntThresholds
                : Array.Empty<int>();
        }

        if (LoneWolf.IsArmyPlayer(2))
            return armyComposition == ArmyComposition.Stable
                ? AdjustedStoneCrusherTauntThresholds
                : StoneCrusherTauntThresholds;

        if (LoneWolf.IsArmyPlayer(3))
            return armyComposition == ArmyComposition.Stable
                ? AdjustedArchPaladinTauntThresholds
                : ArchPaladinTauntThresholds;

        return Array.Empty<int>();
    }

    private bool TryAutoSelectComposition()
    {
        ArmyComposition[] compositionOrder = new[]
        {
            ArmyComposition.Default,
            ArmyComposition.Stable,
            ArmyComposition.Reliable,
            ArmyComposition.Optimized,
            ArmyComposition.Pay2Win,
            ArmyComposition.Pay2Win2,
            ArmyComposition.Pay2Win3,
            ArmyComposition.Test,
            ArmyComposition.Test2,
            ArmyComposition.Test3,
            ArmyComposition.Test4,
            ArmyComposition.Test5,
            ArmyComposition.Test6,
        };
        string[] compositionNames = compositionOrder.Select(composition => composition.ToString()).ToArray();
        ClassPreset[][] compositions = new ClassPreset[compositionOrder.Length][];

        for (int index = 0; index < compositionOrder.Length; index++)
            compositions[index] = GetClassPresetsForComposition(compositionOrder[index]);

        if (!LoneWolf.TryAutoComposeArmy(compositionNames, compositions, out int selectedCompositionIndex))
            return false;

        armyComposition = compositionOrder[selectedCompositionIndex];
        return true;
    }

    private ClassPreset[] GetClassPresetsForComposition(ArmyComposition composition)
    {
        ArmyComposition previousComposition = armyComposition;
        try
        {
            armyComposition = composition;
            ClassPreset[] presets = new ClassPreset[4];
            for (int roleNumber = 1; roleNumber <= presets.Length; roleNumber++)
            {
                using (LoneWolf.PreviewArmyPlayer(roleNumber))
                    presets[roleNumber - 1] = GetClassPreset();
            }

            return presets;
        }
        finally
        {
            armyComposition = previousComposition;
        }
    }

    private ClassPreset GetClassPreset()
    {
        if (LoneWolf.IsArmyPlayer(1))
            return armyComposition switch
            {
                ArmyComposition.Stable => LoneWolf.KingsEcho(),
                ArmyComposition.Reliable => LoneWolf.VerusDoomKnight(),
                ArmyComposition.Optimized or ArmyComposition.Test5 => LoneWolf.ChaosSlayer(),
                ArmyComposition.Pay2Win => LoneWolf.Guardian(),
                ArmyComposition.Pay2Win2 => LoneWolf.Guardian(),
                ArmyComposition.Pay2Win3 => LoneWolf.MartialArtist(),
                ArmyComposition.Test or ArmyComposition.Test3 => LoneWolf.KingsEcho(),
                ArmyComposition.Test2 or ArmyComposition.Test4 => LoneWolf.ArcanaInvoker(),
                ArmyComposition.Test6 => LoneWolf.PhantomChronomancer(),
                _ => LoneWolf.LegionRevenant(),
            };

        if (UsesApLooTestRules)
        {
            if (LoneWolf.IsArmyPlayer(2))
                return LoneWolf.ScionOfFlames(healerMode: true);

            return LoneWolf.IsArmyPlayer(3) ? LoneWolf.ArchPaladin() : LoneWolf.LordOfOrder();
        }

        if (LoneWolf.IsArmyPlayer(2))
            return armyComposition switch
            {
                ArmyComposition.Pay2Win => LoneWolf.ArchPaladin(),
                ArmyComposition.Pay2Win2 => LoneWolf.PaladinChronomancer(),
                ArmyComposition.Pay2Win3 => LoneWolf.PaladinChronomancer(),
                ArmyComposition.Test => LoneWolf.ScionOfFlames(),
                ArmyComposition.Test2 => LoneWolf.ScionOfFlames(healerMode: true),
                _ => LoneWolf.StoneCrusher(),
            };

        if (LoneWolf.IsArmyPlayer(3))
            return armyComposition == ArmyComposition.Pay2Win
                || armyComposition == ArmyComposition.Pay2Win2
                || armyComposition == ArmyComposition.Pay2Win3
                || armyComposition == ArmyComposition.Test
                || armyComposition == ArmyComposition.Test2
                ? LoneWolf.LegionRevenant()
                : LoneWolf.ArchPaladin();

        return armyComposition is ArmyComposition.Test or ArmyComposition.Test2
            ? LoneWolf.ArchPaladin()
            : LoneWolf.LordOfOrder();
    }

    private string GetPlayerAlias()
    {
        if (LoneWolf.IsArmyPlayer(1))
            return "playerOne";

        if (LoneWolf.IsArmyPlayer(2))
            return "playerTwo";

        if (LoneWolf.IsArmyPlayer(3))
            return "playerThree";

        return "playerFour";
    }

    private bool Sync(string step)
    {
        Core.Logger($"{LogPrefix} {playerAlias} entering {step}.");

        if (!LoneWolf.SyncArmy(step))
            return false;

        Core.Logger($"{LogPrefix} {playerAlias} continued from {step}.");
        return true;
    }

    private void StopArmy()
    {
        if (LoneWolf.IsArmyAccount(1))
        {
            Bot.Sleep(2000);

            if (Bot.ShouldExit)
                return;

            if (LoneWolf.StopArmySync("COMPLETE"))
                Core.Logger($"{LogPrefix} Army coordinator published COMPLETE.");
            else
                Core.Logger($"{LogPrefix} Army coordinator could not publish COMPLETE.");

            return;
        }

        if (LoneWolf.SyncArmy("STOP_CHECK"))
            Core.Logger($"{LogPrefix} {playerAlias} unexpectedly passed STOP_CHECK.");
        else
            Core.Logger($"{LogPrefix} {playerAlias} detected COMPLETE.");
    }
}
