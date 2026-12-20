/*
name: All Ultras LW
description: Runs selected LoneWolf four-player Ultra scripts in order.
tags: ultra, army, corelonewolf, master
*/

//cs_include Scripts/CoreBots.cs
//cs_include Scripts/UltrasLW/CoreLoneWolf.cs
//cs_include Scripts/UltrasLW/Dailies/UltraEzrajal_LW.cs
//cs_include Scripts/UltrasLW/Dailies/UltraWarden_LW.cs
//cs_include Scripts/UltrasLW/Dailies/UltraEngineer_LW.cs
//cs_include Scripts/UltrasLW/Dailies/UltraTyndarius_LW.cs
//cs_include Scripts/UltrasLW/UltraDrakath_LW.cs
//cs_include Scripts/UltrasLW/UltraDrago_LW.cs
//cs_include Scripts/UltrasLW/UltraNulgath_LW.cs
//cs_include Scripts/UltrasLW/UltraDage_LW.cs
//cs_include Scripts/UltrasLW/UltraDarkon_LW.cs
//cs_include Scripts/UltrasLW/UltraGramiel_LW.cs
//cs_include Scripts/UltrasLW/UltraSpeaker_LW.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Skua.Core.Interfaces;
using Skua.Core.Options;

#nullable enable

public class AllUltras_LW
{
    private IScriptInterface Bot => IScriptInterface.Instance;
    private CoreBots Core => CoreBots.Instance;
    private static readonly CoreLoneWolf LoneWolf = new();

    private const string LogPrefix = "All Ultras LW";
    private const string CompletionSyncFileName = "0AllUltras_Completion.sync";
    private const string CompletionSignalPrefix = "ULTRA_REQUIRED_";
    private const int EzrajalBit = 1 << 0;
    private const int WardenBit = 1 << 1;
    private const int EngineerBit = 1 << 2;
    private const int TyndariusBit = 1 << 3;
    private const int DrakathBit = 1 << 4;
    private const int DragoBit = 1 << 5;
    private const int NulgathBit = 1 << 6;
    private const int DageBit = 1 << 7;
    private const int DarkonBit = 1 << 8;
    private const int GramielBit = 1 << 9;
    private const int SpeakerBit = 1 << 10;

    private static readonly int[] UltraBits =
    {
        EzrajalBit,
        WardenBit,
        EngineerBit,
        TyndariusBit,
        DrakathBit,
        DragoBit,
        NulgathBit,
        DageBit,
        DarkonBit,
        GramielBit,
        SpeakerBit,
    };

    private bool skipCompletedUltras;
    private int partyRequiredMask;
    private int actualRunMask;
    private int remainingUltras;
    private int totalUltras;
    private int processedUltras;

    public string OptionsStorage = "0AllUltras_LW";
    public bool DontPreconfigure = true;
    public string[] MultiOptions = { "Setup", "Daily_Ultras", "Weekly_Ultras" };

    public List<IOption> Setup = new()
    {
        LoneWolf.player1,
        LoneWolf.player2,
        LoneWolf.player3,
        LoneWolf.player4,
        new Option<bool>(
            "AutoComposition",
            "Automatic Composition",
            "Automatically assign the best supported class composition for each Ultra, overriding each manual Army Composition setting.",
            false
        ),
        new Option<int>(
            "PrivateRoomNumber",
            "Private Room Number",
            "Private room number from 1001 through 99999.",
            0
        ),
        new Option<bool>(
            "UseEnhancements",
            "Use Enhancements",
            "Prepare the assigned enhancement loadouts.",
            true
        ),
        new Option<bool>(
            "UsePotions",
            "Use Potions",
            "Prepare and use the assigned potion loadouts.",
            true
        ),
        new Option<bool>(
            "SkipCompletedUltras",
            "Skip Completed Ultras?",
            "Skip an Ultra when all four accounts completed its quest.",
            true
        ),
        CoreBots.Instance.SkipOptions,
    };

    public List<IOption> Daily_Ultras = new()
    {
        new Option<bool>(
            "RunUltraEzrajal",
            "Run Ultra Ezrajal",
            "Run Ultra Ezrajal.",
            true
        ),
        new Option<UltraEzrajal_LW.ArmyComposition>(
            "UltraEzrajalComposition",
            "→ Ultra Ezrajal Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nPay2Win: Guardian / AP / LR / LOO\nAbyssal: Kathool Adept / SC / AP / LOO",
            UltraEzrajal_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "UltraEzrajalSkipManaLock",
            "→ Skip Mana Lock?",
            "Skip the Battle Oracle Battlestaff Mana Lock preparation.",
            true
        ),
        new Option<bool>(
            "RunUltraWarden",
            "Run Ultra Warden",
            "Run Ultra Warden.",
            true
        ),
        new Option<UltraWarden_LW.ArmyComposition>(
            "UltraWardenComposition",
            "→ Ultra Warden Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nPay2Win: Guardian / AP / LR / LOO\nAbyssal: Kathool Adept / SC / AP / LOO",
            UltraWarden_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraEngineer",
            "Run Ultra Engineer",
            "Run Ultra Engineer.",
            true
        ),
        new Option<UltraEngineer_LW.ArmyComposition>(
            "UltraEngineerComposition",
            "→ Ultra Engineer Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nPay2Win: Guardian / AP / LR / LOO\nAbyssal: Kathool Adept / SC / AP / LOO",
            UltraEngineer_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraTyndarius",
            "Run Ultra Tyndarius",
            "Run Ultra Tyndarius.",
            true
        ),
        new Option<UltraTyndarius_LW.ArmyComposition>(
            "UltraTyndariusComposition",
            "→ Ultra Tyndarius Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nFast: AI / AP / LR / LOO\nPay2Win: Guardian / AP / LR / LOO\nTest: LR / SC / AP / LOO\nAbyssal: Kathool Adept / SC / AP / LOO",
            UltraTyndarius_LW.ArmyComposition.Default
        ),
        CoreBots.Instance.SkipOptions,
    };

    public List<IOption> Weekly_Ultras = new()
    {
        new Option<bool>(
            "RunChampionDrakath",
            "Run Champion Drakath",
            "Run Champion Drakath.",
            true
        ),
        new Option<UltraDrakath_LW.ArmyComposition>(
            "ChampionDrakathComposition",
            "→ Champion Drakath Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nOptimized: Chaos Slayer / SC / AP / LOO\nPay2Win: Guardian / AP / LR / LOO\nPay2Win2: Guardian / PCM / LR / LOO\nPay2Win3: Martial Artist / PCM / LR / LOO\nTest: KE / SoF / LR / AP\nTest2: AI / SoF / LR / AP\nTest3: KE / SoF / AP / LOO\nTest4: AI / SoF / AP / LOO\nTest5: Chaos Slayer / SoF / AP / LOO\nTest6: PhCM / SoF / AP / LOO",
            UltraDrakath_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraDrago",
            "Run Ultra Drago",
            "Run Ultra Drago.",
            true
        ),
        new Option<UltraDrago_LW.ArmyComposition>(
            "UltraDragoComposition",
            "→ Ultra Drago Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nPay2Win: Guardian / SC / AP / LOO\nAbyssal: Kathool Adept / SC / AP / LOO",
            UltraDrago_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraNulgath",
            "Run Ultra Nulgath",
            "Run Ultra Nulgath.",
            true
        ),
        new Option<UltraNulgath_LW.ArmyComposition>(
            "UltraNulgathComposition",
            "→ Ultra Nulgath Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nOptimized: DOT / DOT / LR / LOO\nPay2Win: Guardian / VDK / LR / LOO\nFast: AI / VDK / LR / LOO",
            UltraNulgath_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraDage",
            "Run Ultra Dage",
            "Run Ultra Dage.",
            true
        ),
        new Option<UltraDage_LW.ArmyComposition>(
            "UltraDageComposition",
            "→ Ultra Dage Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nPay2Win: CSS / AP / VDK / AF",
            UltraDage_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraDarkon",
            "Run Ultra Darkon",
            "Run Ultra Darkon.",
            true
        ),
        new Option<UltraDarkon_LW.ArmyComposition>(
            "UltraDarkonComposition",
            "→ Ultra Darkon Composition",
            "Default: LR / SC / AP / LOO\nStable: KE / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nOptimized: LC / SC / AP / LOO\nPay2Win: Guardian / SC / AP / LOO\nTest: Lich / SoF / LR / LOO\nTest2: PhCM / SoF / LR / LOO\nTest3: AI / SoF / LR / LOO",
            UltraDarkon_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraGramiel",
            "Run Ultra Gramiel",
            "Run Ultra Gramiel.",
            true
        ),
        new Option<UltraGramiel_LW.ArmyComposition>(
            "UltraGramielComposition",
            "→ Ultra Gramiel Composition",
            "Default: LR / SC / AP / LOO\nOptimized: Shaman / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nPay2Win: Guardian / SC / AP / LOO\nAbyssal: Kathool Adept / SC / AP / LOO",
            UltraGramiel_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "RunUltraSpeaker",
            "Run Ultra Speaker",
            "Run Ultra Speaker.",
            true
        ),
        new Option<UltraSpeaker_LW.ArmyComposition>(
            "UltraSpeakerComposition",
            "→ Ultra Speaker Composition",
            "Default: LR / SC / AP / LOO\nReliable: VDK / SC / AP / LOO\nPay2Win: Guardian / SC / LR / AP\nFast: Martial Artist / SC / LR / AP",
            UltraSpeaker_LW.ArmyComposition.Default
        ),
        new Option<bool>(
            "UltraSpeakerBruteForceMethod",
            "→ Brute Force Method",
            "Keep everyone in the safe zone and skip Equalize movement.",
            false
        ),
        CoreBots.Instance.SkipOptions,
    };

    public void ScriptMain(IScriptInterface Bot)
    {
        Bot.Skills.Stop();
        Bot.Options.InfiniteRange = true;
        LoneWolf.SetAntiLag();
        Bot.Config?.Configure();

        Run();
    }

    private void Run()
    {
        int privateRoomNumber = Bot.Config!.Get<int>("Setup", "PrivateRoomNumber");
        if (!LoneWolf.ValidatePrivateRoomNumber(privateRoomNumber))
            return;

        int selectedMask = BuildSelectedMask();
        if (selectedMask == 0)
        {
            Core.Logger("No Ultras were selected.", LogPrefix);
            return;
        }

        skipCompletedUltras = Bot.Config.Get<bool>(
            "Setup",
            "SkipCompletedUltras"
        );
        totalUltras = CountUltras(selectedMask);
        processedUltras = 0;
        Stopwatch totalTimer = Stopwatch.StartNew();
        if (skipCompletedUltras && !BuildPartyRequiredMask())
        {
            totalTimer.Stop();
            LogSequenceStopped(totalTimer.Elapsed);
            return;
        }

        actualRunMask = skipCompletedUltras
            ? selectedMask & partyRequiredMask
            : selectedMask;
        remainingUltras = CountUltras(actualRunMask);
        if (remainingUltras == 0)
        {
            totalTimer.Stop();
            Core.Logger(
                "All selected Ultras are already completed by the party. Nothing to run.",
                LogPrefix
            );
            return;
        }

        totalUltras = remainingUltras;

        if (remainingUltras > 1 && !PrepareOracle())
        {
            totalTimer.Stop();
            LogSequenceStopped(totalTimer.Elapsed);
            return;
        }

        if (
            !RunSelectedUltra(
                "Daily_Ultras",
                "RunUltraEzrajal",
                "Ultra Ezrajal",
                EzrajalBit,
                () => new UltraEzrajal_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Daily_Ultras",
                "RunUltraWarden",
                "Ultra Warden",
                WardenBit,
                () => new UltraWarden_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Daily_Ultras",
                "RunUltraEngineer",
                "Ultra Engineer",
                EngineerBit,
                () => new UltraEngineer_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Daily_Ultras",
                "RunUltraTyndarius",
                "Ultra Tyndarius",
                TyndariusBit,
                () => new UltraTyndarius_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Weekly_Ultras",
                "RunChampionDrakath",
                "Champion Drakath",
                DrakathBit,
                () => new UltraDrakath_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Weekly_Ultras",
                "RunUltraDrago",
                "Ultra Drago",
                DragoBit,
                () => new UltraDrago_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Weekly_Ultras",
                "RunUltraNulgath",
                "Ultra Nulgath",
                NulgathBit,
                () => new UltraNulgath_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Weekly_Ultras",
                "RunUltraDage",
                "Ultra Dage",
                DageBit,
                () => new UltraDage_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Weekly_Ultras",
                "RunUltraDarkon",
                "Ultra Darkon",
                DarkonBit,
                () => new UltraDarkon_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Weekly_Ultras",
                "RunUltraGramiel",
                "Ultra Gramiel",
                GramielBit,
                () => new UltraGramiel_LW().RunFromMaster()
            )
            || !RunSelectedUltra(
                "Weekly_Ultras",
                "RunUltraSpeaker",
                "Ultra Speaker",
                SpeakerBit,
                () => new UltraSpeaker_LW().RunFromMaster()
            )
        )
        {
            totalTimer.Stop();
            LogSequenceStopped(totalTimer.Elapsed);
            return;
        }

        totalTimer.Stop();
        Core.Logger(
            $"All selected Ultras finished in {FormatDuration(totalTimer.Elapsed)} ({processedUltras}/{totalUltras}).",
            LogPrefix
        );
    }

    private int BuildSelectedMask()
    {
        int mask = 0;

        if (GetUltraOption("Daily_Ultras", "RunUltraEzrajal"))
            mask |= EzrajalBit;
        if (GetUltraOption("Daily_Ultras", "RunUltraWarden"))
            mask |= WardenBit;
        if (GetUltraOption("Daily_Ultras", "RunUltraEngineer"))
            mask |= EngineerBit;
        if (GetUltraOption("Daily_Ultras", "RunUltraTyndarius"))
            mask |= TyndariusBit;
        if (GetUltraOption("Weekly_Ultras", "RunChampionDrakath"))
            mask |= DrakathBit;
        if (GetUltraOption("Weekly_Ultras", "RunUltraDrago"))
            mask |= DragoBit;
        if (GetUltraOption("Weekly_Ultras", "RunUltraNulgath"))
            mask |= NulgathBit;
        if (GetUltraOption("Weekly_Ultras", "RunUltraDage"))
            mask |= DageBit;
        if (GetUltraOption("Weekly_Ultras", "RunUltraDarkon"))
            mask |= DarkonBit;
        if (GetUltraOption("Weekly_Ultras", "RunUltraGramiel"))
            mask |= GramielBit;
        if (GetUltraOption("Weekly_Ultras", "RunUltraSpeaker"))
            mask |= SpeakerBit;

        return mask;
    }

    private static int CountUltras(int mask)
    {
        int count = 0;

        foreach (int ultraBit in UltraBits)
        {
            if ((mask & ultraBit) != 0)
                count++;
        }

        return count;
    }

    private bool GetUltraOption(string category, string optionName) =>
        Bot.Config!.Get<bool>(category, optionName);

    private bool BuildPartyRequiredMask()
    {
        if (!LoneWolf.StartArmySync(CompletionSyncFileName, 4, "Setup"))
            return false;

        if (!LoneWolf.ValidateHouseRequirements())
            return false;

        int localRequiredMask = BuildLocalRequiredMask();
        foreach (int ultraBit in UltraBits)
        {
            if (
                (localRequiredMask & ultraBit) != 0
                && !LoneWolf.SendArmySignal(GetCompletionSignal(ultraBit))
            )
                return false;
        }

        if (!LoneWolf.SyncArmy("COMPLETION_MASK_READY"))
            return false;

        partyRequiredMask = 0;
        foreach (int ultraBit in UltraBits)
        {
            string signal = GetCompletionSignal(ultraBit);
            for (int playerNumber = 1; playerNumber <= 4; playerNumber++)
            {
                if (!LoneWolf.HasArmyAccountSignal(signal, playerNumber))
                    continue;

                partyRequiredMask |= ultraBit;
                break;
            }
        }

        Core.Logger("Ultra completion check finished.", LogPrefix);
        return true;
    }

    private int BuildLocalRequiredMask()
    {
        int mask = 0;

        if (NeedsUltra("Daily_Ultras", "RunUltraEzrajal", 8152))
            mask |= EzrajalBit;
        if (NeedsUltra("Daily_Ultras", "RunUltraWarden", 8153))
            mask |= WardenBit;
        if (NeedsUltra("Daily_Ultras", "RunUltraEngineer", 8154))
            mask |= EngineerBit;
        if (NeedsUltra("Daily_Ultras", "RunUltraTyndarius", 8245))
            mask |= TyndariusBit;
        if (NeedsUltra("Weekly_Ultras", "RunChampionDrakath", 8300))
            mask |= DrakathBit;
        if (NeedsUltra("Weekly_Ultras", "RunUltraDrago", 8397))
            mask |= DragoBit;
        if (NeedsUltra("Weekly_Ultras", "RunUltraNulgath", 8692))
            mask |= NulgathBit;
        if (NeedsUltra("Weekly_Ultras", "RunUltraDage", 8547))
            mask |= DageBit;
        if (NeedsUltra("Weekly_Ultras", "RunUltraDarkon", 8746))
            mask |= DarkonBit;
        if (NeedsUltra("Weekly_Ultras", "RunUltraGramiel", 10301))
            mask |= GramielBit;
        if (NeedsUltra("Weekly_Ultras", "RunUltraSpeaker", 9173))
            mask |= SpeakerBit;

        return mask;
    }

    private bool NeedsUltra(string category, string optionName, int questId) =>
        GetUltraOption(category, optionName)
        && !Bot.Quests.IsDailyComplete(questId);

    private static string GetCompletionSignal(int ultraBit) =>
        $"{CompletionSignalPrefix}{ultraBit}";

    private bool RunSelectedUltra(
        string category,
        string optionName,
        string ultraName,
        int ultraBit,
        Func<UltraRunResult> runUltra
    )
    {
        if (!GetUltraOption(category, optionName))
            return true;

        if (Bot.ShouldExit)
            return false;

        if ((actualRunMask & ultraBit) == 0)
        {
            Core.Logger(
                $"{ultraName} is completed on all four accounts. Skipping.",
                LogPrefix
            );
            return true;
        }

        Core.Logger(
            $"Starting {ultraName} ({processedUltras + 1}/{totalUltras}).",
            LogPrefix
        );

        Stopwatch timer = Stopwatch.StartNew();
        UltraRunResult result = runUltra();
        timer.Stop();

        string duration = FormatDuration(timer.Elapsed);
        int remainingAfterCurrent = Math.Max(remainingUltras - 1, 0);

        if (result == UltraRunResult.Completed)
        {
            processedUltras++;
            Core.Logger(
                $"{ultraName} completed in {duration}. [{processedUltras}/{totalUltras}] {remainingAfterCurrent} remaining.",
                LogPrefix
            );
            return ContinueAfterUltra();
        }

        if (result == UltraRunResult.AttemptsExhausted)
        {
            processedUltras++;
            Core.Logger(
                $"{ultraName} exhausted all fight attempts after {duration}. [{processedUltras}/{totalUltras}] {remainingAfterCurrent} remaining. Continuing.",
                LogPrefix
            );
            return ContinueAfterUltra();
        }

        if (Bot.ShouldExit)
            Core.Logger(
                $"{ultraName} failed after {duration} with {processedUltras}/{totalUltras} processed. Stopping the Ultra sequence.",
                LogPrefix
            );
        else
            Core.Logger(
                $"{ultraName} failed after {duration} with {processedUltras}/{totalUltras} processed. Stopping the Ultra sequence.",
                LogPrefix,
                messageBox: true,
                stopBot: true
            );
        return false;
    }

    private void LogSequenceStopped(TimeSpan elapsed) =>
        Core.Logger(
            $"Ultra sequence stopped after {FormatDuration(elapsed)} with {processedUltras}/{totalUltras} processed.",
            LogPrefix
        );

    private static string FormatDuration(TimeSpan elapsed)
    {
        int totalHours = (int)elapsed.TotalHours;
        return $"{totalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private bool PrepareOracle()
    {
        const string oracleName = "Oracle";

        if (Bot.Inventory.Contains(oracleName))
            return true;

        if (Bot.Flash.GetGameObject("ui.mcPopup.currentLabel") != "\"Bank\"")
            Bot.Bank.Open();

        Bot.Bank.Load(waitForLoad: false);
        Bot.Wait.ForBankLoad(20);

        if (Bot.Bank.Contains(oracleName))
        {
            if (!Core.HasSpaceFor(Bot.Bank.GetItem(oracleName)))
                return OracleFailure(
                    "Oracle could not be moved from bank because no inventory slot is available."
                );

            Bot.Bank.EnsureToInventory(oracleName);
            Bot.Wait.ForTrue(() => Bot.Inventory.Contains(oracleName), 14);

            if (!Bot.Inventory.Contains(oracleName))
                return OracleFailure(LoneWolf.ExplainFailure("Oracle could not be moved from bank."));

            Core.Logger("Oracle moved from bank.", LogPrefix);
            return true;
        }

        if (!Core.HasSpaceFor(Core.parseShopItem(
            Core.GetShopItems("classhalla", 759), 759, oracleName
        )))
            return OracleFailure(
                "Oracle could not be purchased because no inventory slot is available."
            );

        Core.BuyItem("classhalla", 759, oracleName);
        if (!Bot.Inventory.Contains(oracleName))
            return OracleFailure(LoneWolf.ExplainFailure("Oracle could not be purchased."));

        Core.Logger("Oracle purchased.", LogPrefix);
        return true;
    }

    private bool ContinueAfterUltra()
    {
        remainingUltras--;
        if (remainingUltras <= 0)
            return true;

        return ResetBetweenUltras();
    }

    private string GetConfiguredPlayerAlias()
    {
        string username = Core.Username().Trim();
        if (username.Length == 0)
            return "unknownPlayer";

        string[] playerAliases = { "playerOne", "playerTwo", "playerThree", "playerFour" };
        for (int index = 0; index < playerAliases.Length; index++)
        {
            string? configuredPlayer = Bot.Config?.Get<string>("Setup", $"player{index + 1}");
            if (string.Equals(configuredPlayer?.Trim(), username, StringComparison.OrdinalIgnoreCase))
                return playerAliases[index];
        }

        return "unknownPlayer";
    }

    private bool ResetBetweenUltras()
    {
        if (!LoneWolf.MoveToHouse(LogPrefix, playerAlias: GetConfiguredPlayerAlias()))
            return false;

        Bot.Sleep(1_000);
        LoneWolf.EquipClass(LoneWolf.Oracle());
        if (Bot.ShouldExit)
            return false;

        if (
            !string.Equals(
                Bot.Player.CurrentClass?.Name,
                "Oracle",
                StringComparison.OrdinalIgnoreCase
            )
        )
            return OracleFailure(LoneWolf.ExplainFailure("Oracle could not be equipped.", includeCombat: true));

        Bot.Sleep(1_000);
        return !Bot.ShouldExit;
    }

    private bool OracleFailure(string message)
    {
        Core.Logger(
            message + "\nThis class is required in order to reset the auras in between Ultra fights",
            LogPrefix,
            messageBox: true,
            stopBot: true
        );
        return false;
    }
}
