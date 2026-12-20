/*
name: Core LoneWolf
description: Shared combat mechanics for LoneWolf Ultra scripts.
tags: core, lonewolf, ultra
*/

//cs_include Scripts/CoreBots.cs
//cs_include Scripts/CoreAdvanced.cs
using CommunityToolkit.Mvvm.DependencyInjection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Core.Models.Items;
using Skua.Core.Models.Quests;
using Skua.Core.Models.Shops;
using Skua.Core.Options;

#nullable enable

public class CoreLoneWolf
{
    private const string ArchFiendsMarkAura = "ArchFiend's Mark";

    private IScriptInterface Bot => IScriptInterface.Instance;
    private CoreBots Core => CoreBots.Instance;

    // Fixed skill-worker polling; Gunslinger retains its faster firing cadence.
    private const int SkillPollDelay = 100;
    private const int CSSGunslingerFirePollDelay = 50;

    #region UNUSED ON PURPOSE - Event-assisted scheduler state
    // Retained for future single-call AS3 helper integration. No live worker/request
    // calls or packet subscriptions use this state. Reconnection requires approval.
    // After a packet wakes the engine: give the game this long to apply it before reading its state.
    private const int SkillPacketSettleDelay = 10;
    // Packets alone never make the engine run more often than this.
    private const int SkillPacketPassGap = 25;
    private static readonly string[] SkillWakePacketMarkers =
    {
        "\"cmd\":\"ct\"",
        "\"cmd\":\"uotls\"",
        "\"cmd\":\"stu\"",
        "\"cmd\":\"sAct\"",
        "\"cmd\":\"seia\"",
    };
    private readonly AutoResetEvent skillWake = new(false);
    private int skillWakeFromRequest;
    private int skillWakeFromPacket;
    private long skillPassStartedAt = 0;
    private bool skillTimingFailureLogged;
    #endregion

    private const string ArmyProtocolVersion = "1";
    private const int ArmyPollDelay = 500;
    private const int ArmyFileRetryDelay = 100;
    private const string PotionShopMap = "alchemyacademy";
    private const int PotionShopId = 2036;
    private const int PotionAuraCheckDelay = 1500;
    private const int PotionSuccessDelay = 2000;
    private const string EnrageScroll = "Scroll of Enrage";
    private const string DecayScroll = "Scroll of Decay";
    private const string MystifyScroll = "Scroll of Mystify";
    private const string SpellcraftMap = "spellcraft";
    private const int ArcaneQuillShopId = 693;
    private const int ArcaneQuillShopItemId = 7686;
    private const int SpellInkShopId = 549;
    private const int EnrageQuestId = 2330;
    private const int EnrageThreshold = 80;
    private const int EnrageMaxStack = 1000;
    private const int EnrageRewardQuantity = 40;
    private const int DecayQuestId = 2331;
    private const int MystifyQuestId = 2344;
    private const int OptionalScrollThreshold = 10;
    private const string ArcanaInvokerFoolAura = "0 - The Fool";
    private const string ArcanaInvokerJudgementAura = "Judgement Day";
    private const string ArcanaInvokerWorldAura = "XXI - The World";
    private const string ShamanElementalEmbraceAura = "Elemental Embrace";
    private const string ChronoShadowHunterRoundsEmptyAura = "Rounds Empty";
    private const string ChronoShadowHunterGunslingerAura = "Gunslinger Stance";
    private const string GuardianSpiritAura = "Guardian Spirit";
    private static readonly int[] SSOTLoopSkills = { 4, 2, 3, 1, 2, 1 };
    private static readonly int[] ArchivistLoopSkills =
    {
        0, 1, 3, 0, 3, 2, 0, 3, 1, 0, 3, 3, 0, 2, 2, 0, 2, 1, 0, 2, 3, 0, 2, 2, 4,
    };
    private static readonly int[] DracoKnightLoopSkills = { 2, 1, 3, 2, 1, 4, 1, 2, 3 };
    private static readonly int[] MartialArtistLoopSkills = { 4, 2, 3, 2, 1, 2, 1, 2, 3, 1, 2 };
    private static readonly int[] ChaosShaperUnitySkills = { 2 };
    private static readonly int[] ChaosShaperChaosSkills = { 3, 2 };

    private enum PotionCategory
    {
        Tonic,
        Elixir,
        CombatPotion,
    }

    private enum EnhancementSlot
    {
        Class,
        Cape,
        Helm,
        Weapon,
    }

    private sealed class TargetedPrioritySkillRequest
    {
        public TargetedPrioritySkillRequest(
            int skill,
            int targetMapId,
            int returnMapId
        )
        {
            Skill = skill;
            TargetMapId = targetMapId;
            ReturnMapId = returnMapId;
        }

        public int Skill { get; }
        public int TargetMapId { get; }
        public int ReturnMapId { get; }
    }

    private sealed class LimitedPrioritySkillRequest
    {
        public LimitedPrioritySkillRequest(int skill, int remainingUses)
        {
            Skill = skill;
            RemainingUses = remainingUses;
        }

        public int Skill { get; }
        public int RemainingUses { get; }
    }

    private static readonly string[] ArmyAliases =
    {
        "playerOne",
        "playerTwo",
        "playerThree",
        "playerFour",
        "playerFive",
        "playerSix",
        "playerSeven",
    };

    private Thread? skillThread;
    private volatile bool skillEngineRunning;
    private int skillEnginePaused;
    private int ordinarySkillsSuppressed;
    private int pendingAbsolutePriorityTauntMapId;
    private int pendingTauntMapId;
    private int pendingImmediateTauntMapId;
    private int pendingSkillFiveMapId;
    private int pendingImmediateSkillFiveMapId;
    private int pendingAbsolutePrioritySkill;
    private int pendingPrioritySkill;
    private TargetedPrioritySkillRequest? pendingTargetedPrioritySkill;
    private LimitedPrioritySkillRequest? pendingLimitedPrioritySkill;
    private int skillIndex;
    private int[] skillList = Array.Empty<int>();
    private string role = string.Empty;
    private bool isTaunter;
    private string LogPrefix = string.Empty;
    private SkillEngineMode skillEngineMode;
    private bool useSurvivalSkill = true;
    private string? maintainedPotion;
    private int kingsEchoManaThreshold = 12;
    private bool lichOpeningComplete;
    private int lichPendingSkill;
    private int lichNextFallbackSkill = 2;
    private bool ssotOpeningComplete;
    private bool archivistOpeningComplete;
    private bool dracoKnightOpeningComplete;
    private bool martialArtistOpeningComplete;
    private int blockedStrictSkill;
    private string blockedStrictSkillSelfAura = string.Empty;
    private string blockedStrictSkillTargetAura = string.Empty;
    private int blockedSimpleSkill;
    private string blockedSimpleSkillTargetAura = string.Empty;
    private bool shamanSkillThreeEnabled = true;
    private bool cssNormalInitialManaCheck;
    private bool cssNormalNeedsRegeneration;
    private bool cssGunslingerInitialManaCheck;
    private bool cssGunslingerWaitingForStance;
    private bool cssGunslingerFiring;
    private bool cssGunslingerNeedsRegeneration;
    private readonly object packetDetectorLock = new();
    private FlashCallHandler? packetDetectorHandler;
    private long packetDetectorRunId;
    private string[] packetCommands = Array.Empty<string>();
    private string packetSelectedCommand = string.Empty;
    private string[] packetTexts = Array.Empty<string>();
    private Queue<string>? packetMatches;
    private bool packetChoiceMode;
    private string packetSkillPauseChoice = string.Empty;
    private bool packetPauseEveryChoice;
    private int packetDetectionCount;
    private int bypassedUltraQuestID;

    // Keep configured account order stable for the Army sync protocol and its physical leader.
    // Combat roles map onto these accounts independently after Auto Composition completes.
    private string[] armyPlayers = Array.Empty<string>();
    private string armyUsername = string.Empty;
    private string armySyncPath = string.Empty;
    private string armyLaunchToken = string.Empty;
    private string armySessionId = string.Empty;
    private int armyPlayerIndex = -1;
    // Maps combat role index (Player 1-7) to the original configured account index.
    private int[] armyRoleToAccountIndices = Array.Empty<int>();
    private int armyRolePreviewIndex = -1;
    private long nextArmyStepId = 1;
    private long lastArmyStepId;
    private bool armyInitialized;
    private bool armySessionStarted;
    private bool armySessionFailureLogged;
    private bool armyStopLogged;
    private bool armyTransportFailed;
    private bool armyTransportFailureLogged;
    private int reportedFightAttempt;
    private bool? reportedFightAlive;

    public Option<string> player1 = new(
        "player1",
        "Player 1",
        "Player 1 is the sync boss.",
        string.Empty
    );

    public Option<string> player2 = new(
        "player2",
        "Player 2",
        "Player 2 account name.",
        string.Empty
    );

    public Option<string> player3 = new(
        "player3",
        "Player 3",
        "Player 3 account name.",
        string.Empty
    );

    public Option<string> player4 = new(
        "player4",
        "Player 4",
        "Player 4 account name.",
        string.Empty
    );

    public Option<string> player5 = new(
        "player5",
        "Player 5",
        "Player 5 account name.",
        string.Empty
    );

    public Option<string> player6 = new(
        "player6",
        "Player 6",
        "Player 6 account name.",
        string.Empty
    );

    public Option<string> player7 = new(
        "player7",
        "Player 7",
        "Player 7 account name.",
        string.Empty
    );

    public void ScriptMain(IScriptInterface Bot)
    {
        Core.RunCore();
    }

    public void SetAntiLag()
    {
        if (Core.IsVibeSkuaAvalonia())
        {
            try
            {
                var streamerMode = Bot.Options.GetType().GetProperty("StreamerMode");
                if (streamerMode == null || streamerMode.PropertyType != typeof(bool)
                    || streamerMode.SetMethod?.IsPublic != true)
                    Core.Logger("VibeSkua Streamer Mode option is unavailable.", "SetAntiLag");
                else
                {
                    streamerMode.SetValue(Bot.Options, false);
                    if (Bot.Map.Loaded)
                        Bot.Flash.CallGameFunction("updateAreaName");
                }
            }
            catch
            {
                Core.Logger("VibeSkua Streamer Mode setup could not be completed.", "SetAntiLag");
            }

            try
            {
                var options = Bot.Options;
                var watchdog = options.GetType().GetProperty(
                    "EnableScriptWatchdog",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
                );
                if (watchdog?.PropertyType == typeof(bool) && watchdog.SetMethod?.IsPublic == true
                    && watchdog.GetIndexParameters().Length == 0)
                    watchdog.SetValue(options, false);
            }
            catch
            {
                Core.Logger("VibeSkua script watchdog could not be disabled.", "SetAntiLag");
            }
        }

        Bot.Options.HidePlayers = true;
        Bot.Lite.DisableSelfAnimation = true;
        Bot.Lite.DisableMonsterAnimation = true;
        Bot.Lite.DisableSkillAnimation = true;
        Bot.Lite.DisableDamageStrobe = true;

        bool monstersHidden = Bot.Flash.GetGameObject<bool>(
            "ui.monsterIcon.redX.visible"
        );
        if (!monstersHidden)
            Bot.Flash.CallGameFunction("world.toggleMonsters");
    }

    public ClassPreset LegionRevenant() =>
        new()
        {
            ClassName = "Legion Revenant",
            Skills = new[] { 3, 4, 2, 1 },
            BaseEnhancement = EnhancementType.Wizard,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Arcanas_Concerto,
            WeaponEnhancementFallbacks = new[]
            {
                WeaponSpecial.Ravenous,
                WeaponSpecial.Valiance,
                WeaponSpecial.Health_Vamp,
            },
            Tonic = "Sage Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset LightCaster(bool healingMode = false) =>
        new()
        {
            ClassName = "LightCaster",
            Skills = healingMode
                ? new[] { 2, 1, 4 }
                : new[] { 2, 1, 3, 4 },
            SkillMode = healingMode
                ? SkillEngineMode.LightCasterHealing
                : SkillEngineMode.Simple,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Lament,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ArchFiend() =>
        new()
        {
            ClassName = "ArchFiend",
            Skills = new[] { 3, 4, 1, 2 },
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset Arachnomancer() =>
        new()
        {
            ClassName = "Arachnomancer",
            Skills = new[] { 1, 3, 2, 4 },
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            WeaponEnhancementFallbacks = new[]
            {
                WeaponSpecial.Praxis,
                WeaponSpecial.Lacerate,
                WeaponSpecial.Health_Vamp,
            },
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset GreatThief() =>
        new()
        {
            ClassName = "Great Thief",
            Skills = new[] { 4, 1, 3 },
            SkillMode = SkillEngineMode.GreatThief,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Arcanas_Concerto,
            WeaponEnhancementFallbacks = new[]
            {
                WeaponSpecial.Praxis,
                WeaponSpecial.Health_Vamp,
            },
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset GlaceranWarlord(bool healingMode = false) =>
        new()
        {
            ClassName = "Glaceran Warlord",
            AlternateClassNames = new[]
            {
                "Glacial Warlord",
                "Dark Glaceran Warlord",
                "Savage Glaceran Warlord",
            },
            Skills = healingMode
                ? new[] { 1, 2, 1, 1, 3, 1, 4 }
                : new[] { 1, 2, 1, 1, 3, 1, 1, 4, 2, 1 },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = healingMode ? CapeSpecial.Penitence : CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Might Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ArchivistOfTime() =>
        new()
        {
            ClassName = "Archivist of Time",
            AlternateClassNames = new[] { "Archivist of Temporis" },
            Skills = new[]
            {
                0, 1, 3, 0, 3, 2, 0, 3, 1, 0, 2, 2, 0, 2, 1, 0, 2, 3, 0, 3, 3, 0, 2, 2, 4,
            },
            SkillMode = SkillEngineMode.ArchivistOfTime,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset DracoKnight() =>
        new()
        {
            ClassName = "Draco Knight",
            AlternateClassNames = new[] { "Dragon Knight", "Drakkar Knight" },
            Skills = new[] { 2, 3, 1, 4, 2, 1, 2, 3, 1, 4, 2, 1, 2, 3, 1, 4, 2, 1 },
            SkillMode = SkillEngineMode.DracoKnight,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Sage Tonic",
            Elixir = "Potent Destruction Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset PhantomChronomancer() =>
        new()
        {
            ClassName = "Phantom Chronomancer",
            AlternateClassNames = new[] { "Phantasm Chronomancer" },
            Skills = new[] { 3, 1, 2, 1, 2, 3, 2, 1, 2, 1, 2, 3, 1, 3, 2, 1, 2, 1, 3, 4 },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Examen,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset InterstellarKnight() =>
        new()
        {
            ClassName = "Interstellar Knight",
            AlternateClassNames = new[] { "Infinity Knight" },
            Skills = new[] { 2, 4, 1, 2, 1, 4, 1, 1, 2, 1, 1, 2, 3 },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Wizard,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Pneuma,
            WeaponEnhancement = WeaponSpecial.Acheron,
            WeaponEnhancementFallbacks = new[]
            {
                WeaponSpecial.Ravenous, WeaponSpecial.Valiance, WeaponSpecial.Health_Vamp,
            },
            Tonic = "Sage Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset MartialArtist() =>
        new()
        {
            ClassName = "Martial Artist",
            AlternateClassNames = new[] { "Master Martial Artist" },
            Skills = new[] { 1, 2, 1, 2, 2, 3, 2, 1 },
            SkillMode = SkillEngineMode.MartialArtist,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ChaosShaper() =>
        new()
        {
            ClassName = "Chaos Shaper",
            Skills = new[] { 1 },
            SkillMode = SkillEngineMode.ChaosShaper,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ImperialChunin() =>
        new()
        {
            ClassName = "Imperial Chunin",
            AlternateClassNames = new[] { "Chunin" },
            Skills = new[] { 2, 3, 1, 4 },
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Lament,
            HelmEnhancement = HelmSpecial.Vim,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset SSOT() =>
        new()
        {
            ClassName = "ShadowStalker of Time",
            AlternateClassNames = new[]
            {
                "ShadowWalker of Time",
                "ShadowWeaver of Time",
            },
            Skills = new[] { 3, 2, 1, 4, 2, 1, 2, 1 },
            SkillMode = SkillEngineMode.ShadowStalkerOfTime,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Vim,
            WeaponEnhancement = WeaponSpecial.Elysium,
            Tonic = "Fate Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset PaladinChronomancer() =>
        new()
        {
            ClassName = "Paladin Chronomancer",
            AlternateClassNames = new[] { "Obsidian Paladin Chronomancer" },
            Skills = new[] { 2, 1, 1, 3, 1, 1, 1, 4, 2, 1, 1, 1, 1, 1, 4 },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Fighter,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Hearty,
            WeaponEnhancement = WeaponSpecial.Mana_Vamp,
            WeaponEnhancementFallbacks = Array.Empty<WeaponSpecial>(),
            Tonic = "Might Tonic",
            Elixir = "Divine Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset VoidHighlord() =>
        new()
        {
            ClassName = "Void Highlord",
            AlternateClassNames = new[] { "Debris Highlord", "Void Highlord (IoDA)" },
            Skills = new[] { 1, 2, 4 },
            SkillMode = SkillEngineMode.VoidHighlord,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset HollowbornVindicator() =>
        new()
        {
            ClassName = "Hollowborn Vindicator",
            Skills = new[] { 3, 4, 1, 4, 1, 3, 1, 3, 1, 2 },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Penitence,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset VerusDoomKnight() =>
        new()
        {
            ClassName = "Verus DoomKnight",
            Skills = new[]
            {
                1, 2, 3, 4,
                1, 2, 3,
                1, 2, 3,
                4, 1, 2, 3,
                1, 2, 4, 3,
                1, 2, 3,
            },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset DragonOfTime() =>
        new()
        {
            ClassName = "Dragon of Time",
            Skills = new[] { 3, 2, 1, 2, 4, 2 },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Wizard,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Pneuma,
            WeaponEnhancement = WeaponSpecial.Elysium,
            Tonic = "Sage Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset KathoolAdept(bool optimizedMode = false) =>
        new()
        {
            ClassName = "Kathool Adept",
            Skills = optimizedMode
                ? new[] { 3, 3, 1, 2, 4 }
                : new[] { 3, 1, 2, 3, 1, 3, 1, 3, 1, 2, 4 },
            SkillMode = optimizedMode
                ? SkillEngineMode.KathoolAdeptOptimized
                : SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Wizard,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Pneuma,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Sage Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset Lich(bool optimizedMode = false) =>
        new()
        {
            ClassName = "Lich",
            Skills = new[] { 4, 3, 4, 2, 4, 1, 3, 2, 4, 1 },
            SkillMode = optimizedMode
                ? SkillEngineMode.LichOptimized
                : SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset Bard() =>
        new()
        {
            ClassName = "Bard",
            AlternateClassNames = new[] { "Troubador of Love" },
            Skills = new[] { 1, 4, 2, 3, 1, 2, 3, 4, 1, 3, 4, 2 },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Wizard,
            CapeEnhancement = CapeSpecial.Absolution,
            HelmEnhancement = HelmSpecial.Pneuma,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Sage Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset KingsEcho() =>
        new()
        {
            ClassName = "King's Echo",
            Skills = new[] { 1, 2 },
            SkillMode = SkillEngineMode.KingsEcho,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Examen,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            WeaponEnhancementFallbacks = new[]
            {
                WeaponSpecial.Elysium,
                WeaponSpecial.Valiance,
                WeaponSpecial.Health_Vamp,
            },
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ArcanaInvoker() =>
        new()
        {
            ClassName = "Arcana Invoker",
            Skills = new[] { 2, 3, 4 },
            SkillMode = SkillEngineMode.ArcanaInvoker,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Examen,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ChronoShadowHunter(bool gunslingerMode = false) =>
        new()
        {
            ClassName = "Chrono ShadowHunter",
            AlternateClassNames = new[] { "Chrono ShadowSlayer" },
            SkillMode = gunslingerMode
                ? SkillEngineMode.ChronoShadowHunterGunslinger
                : SkillEngineMode.ChronoShadowHunterStable,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Arcanas_Concerto,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ChaosSlayer() =>
        new()
        {
            ClassName = "Chaos Slayer Berserker",
            AlternateClassNames = new[]
            {
                "Chaos Slayer Mystic",
                "Chaos Slayer Cleric",
                "Chaos Slayer Thief",
                "Chaos Champion Prime",
                "Dark Chaos Berserker",
            },
            Skills = new[] { 3, 2, 4, 1 },
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ChaosAvenger(bool optimizedMode = false) =>
        new()
        {
            ClassName = "Chaos Avenger",
            Skills = new[] { 3, 4, 1, 2 },
            SkillMode = optimizedMode
                ? SkillEngineMode.ChaosAvengerOptimized
                : SkillEngineMode.Simple,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset ScionOfFlames(bool healerMode = false) =>
        new()
        {
            ClassName = "Scion of Flames",
            Skills = healerMode
                ? new[]
                {
                    4, 3, 2, 1, 1, 1, 2, 1, 0,
                    3, 4, 2, 1, 1, 1, 2, 1, 0
                }
                : new[]
                {
                    4, 3, 1, 2, 1,
                    1, 1, 1, 0, 2, 3,
                    1, 4, 1, 2, 1, 1, 1,
                    0, 3, 1, 2, 1, 1, 1, 2, 1,
                    0
                },
            SkillMode = SkillEngineMode.Strict,
            BaseEnhancement = EnhancementType.Wizard,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Sage Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset Shaman(bool farmMode = false) =>
        new()
        {
            ClassName = "Shaman",
            Skills = new[] { 1, 2 },
            SkillMode = farmMode ? SkillEngineMode.Simple : SkillEngineMode.Shaman,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            WeaponEnhancementFallbacks = new[]
            {
                WeaponSpecial.Elysium,
                WeaponSpecial.Valiance,
                WeaponSpecial.Health_Vamp,
            },
            Tonic = "Fate Tonic",
            Elixir = "Potent Malevolence Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset StoneCrusher() =>
        new()
        {
            ClassName = "StoneCrusher",
            AlternateClassNames = new[] { "Infinity Titan" },
            Skills = new[] { 3, 2, 4, 1 },
            BaseEnhancement = EnhancementType.Fighter,
            CapeEnhancement = CapeSpecial.Absolution,
            HelmEnhancement = HelmSpecial.None,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Might Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset ArchPaladin() =>
        new()
        {
            ClassName = "ArchPaladin",
            Skills = new[] { 3, 2, 1, 4 },
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Vainglory,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public ClassPreset LordOfOrder() =>
        new()
        {
            ClassName = "Lord of Order",
            AlternateClassNames = new[] { "Lord Of Order" },
            Skills = new[] { 2, 3, 1, 4 },
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Penitence,
            HelmEnhancement = HelmSpecial.None,
            WeaponEnhancement = WeaponSpecial.Awe_Blast,
            Tonic = "Fate Tonic",
            Elixir = "Potent Destruction Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset Oracle() =>
        new()
        {
            ClassName = "Oracle",
            Skills = new[] { 4, 2, 3, 1 },
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Penitence,
            HelmEnhancement = HelmSpecial.Forge,
            WeaponEnhancement = WeaponSpecial.Valiance,
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Potent Honor Potion",
        };

    public ClassPreset Guardian() =>
        new()
        {
            ClassName = "Guardian",
            Skills = new[] { 1, 2 },
            SkillMode = SkillEngineMode.Guardian,
            BaseEnhancement = EnhancementType.Lucky,
            CapeEnhancement = CapeSpecial.Lament,
            HelmEnhancement = HelmSpecial.Vim,
            WeaponEnhancement = WeaponSpecial.Ravenous,
            WeaponEnhancementFallbacks = new[] { WeaponSpecial.Spiral_Carve },
            Tonic = "Fate Tonic",
            Elixir = "Potent Battle Elixir",
            CombatPotion = "Felicitous Philtre",
        };

    public string ExplainFailure(string message, bool includeCombat = false)
    {
        if (Bot.ShouldExit)
            return message;

        try
        {
            string? detail = Bot.Player.Kicked ? "Kicked from the server."
                : !Bot.Player.LoggedIn ? "Disconnected."
                : !Bot.Player.Alive ? "The player is dead."
                : Bot.Map.Loading ? "The map is still loading."
                : !Bot.Map.Loaded ? "The map is not fully loaded."
                : !Bot.Player.Loaded ? "Player data is not loaded."
                : includeCombat && Bot.Player.InCombat ? "Still in combat."
                : null;
            return detail == null ? message : $"{message} {detail}";
        }
        catch
        {
            return message;
        }
    }

    public bool MoveToHouse(string logPrefix = "CoreLoneWolf", string? playerAlias = null)
    {
        if (Bot.ShouldExit)
            return false;

        playerAlias ??= LogArmyName(Bot.Player.Username);
        string? failure = Bot.Player.Kicked
            ? $"{playerAlias} cannot move to the house because the account was kicked."
            : !Bot.Player.LoggedIn
                ? $"{playerAlias} cannot move to the house because the account is disconnected."
                : null;
        long startedAt = Environment.TickCount64;
        int attempts = 0;

        if (failure == null)
        {
            while (!Bot.ShouldExit && attempts < 2)
            {
                if (Bot.Player.Kicked)
                {
                    failure = $"{playerAlias} was kicked while waiting for the house.";
                    break;
                }
                if (!Bot.Player.LoggedIn)
                {
                    failure = $"{playerAlias} disconnected while waiting for the house.";
                    break;
                }
                if (attempts > 0 && !Bot.Player.Alive)
                    break;

                long attemptStartedAt = Environment.TickCount64;
                attempts++;
                Bot.Send.Packet($"%xt%zm%house%1%{Bot.Player.Username}%");
                while (!Bot.ShouldExit)
                {
                    if (Bot.Player.Kicked)
                    {
                        failure = $"{playerAlias} was kicked while waiting for the house.";
                        break;
                    }
                    if (!Bot.Player.LoggedIn)
                    {
                        failure = $"{playerAlias} disconnected while waiting for the house.";
                        break;
                    }
                    if (string.Equals(Bot.Map.Name, "house", StringComparison.OrdinalIgnoreCase)
                        && Bot.Map.Loaded)
                    {
                        if (Bot.ShouldExit)
                            return false;
                        Core.Logger($"{playerAlias} reached the loaded house map after {Environment.TickCount64 - startedAt} ms.", logPrefix);
                        return true;
                    }
                    if (Environment.TickCount64 - attemptStartedAt >= 10_000)
                        break;
                    Bot.Sleep(100);
                }

                if (Bot.ShouldExit || failure != null)
                    break;
                if (string.Equals(Bot.Map.Name, "house", StringComparison.OrdinalIgnoreCase)
                    && Bot.Map.Loaded)
                {
                    if (Bot.ShouldExit)
                        return false;
                    Core.Logger($"{playerAlias} reached the loaded house map after {Environment.TickCount64 - startedAt} ms.", logPrefix);
                    return true;
                }
                if (attempts == 2)
                    break;

                const int maxRefreshes = 3;
                bool retryHouse = false;
                for (int refreshes = 0; !Bot.ShouldExit; refreshes++)
                {
                    try
                    {
                        string mapName = Bot.Map.Name;
                        if (string.IsNullOrEmpty(mapName)
                            || string.Equals(mapName, "house", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(mapName, "buyhouse", StringComparison.OrdinalIgnoreCase)
                            || Bot.Player.Kicked || !Bot.Player.LoggedIn || !Bot.Player.Alive
                            || Bot.Map.Loading || !Bot.Map.Loaded)
                            break;

                        string cell = Bot.Player.Cell;
                        string pad = Bot.Player.Pad;
                        if (string.IsNullOrEmpty(cell) || string.IsNullOrEmpty(pad) || Bot.ShouldExit)
                            break;

                        if (refreshes > 0)
                        {
                            if (!Bot.Player.InCombat)
                            {
                                retryHouse = true;
                                break;
                            }
                            if (refreshes == maxRefreshes)
                            {
                                failure = $"{playerAlias} did not reach the house. Still in combat after {maxRefreshes} cell refresh attempts.";
                                break;
                            }
                        }

                        Bot.Options.AggroMonsters = false;
                        // Call the movement bridge without the map wrapper's configurable action delay.
                        Bot.Flash.Call("jumpCorrectRoom", cell, pad, false, false);
                        Bot.Sleep(2_000);
                    }
                    catch
                    {
                        failure = $"{playerAlias} could not refresh the current cell before retrying the house.";
                        break;
                    }
                }
                if (!retryHouse)
                    break;
            }
        }

        if (Bot.ShouldExit)
            return false;

        if (failure == null)
        {
            if (Bot.Player.Kicked)
                failure = $"{playerAlias} was kicked while waiting for the house.";
            else if (!Bot.Player.LoggedIn)
                failure = $"{playerAlias} disconnected while waiting for the house.";
            else if (string.Equals(Bot.Map.Name, "house", StringComparison.OrdinalIgnoreCase)
                && Bot.Map.Loaded)
            {
                if (Bot.ShouldExit)
                    return false;
                Core.Logger($"{playerAlias} reached the loaded house map after {Environment.TickCount64 - startedAt} ms.", logPrefix);
                return true;
            }
            else
            {
                string mapName = Bot.Map.Name;
                failure = string.Equals(mapName, "buyhouse", StringComparison.OrdinalIgnoreCase)
                    ? $"{playerAlias} reached buyhouse instead of house."
                    : string.Equals(mapName, "house", StringComparison.OrdinalIgnoreCase)
                        ? attempts == 2
                            ? $"{playerAlias} reached the house map, but loading did not finish within 10 seconds on the retry."
                            : $"{playerAlias} reached the house map, but loading did not finish within 10 seconds."
                        : attempts == 2
                            ? $"{playerAlias} did not reach the house after 2 attempts."
                            : $"{playerAlias} did not reach the house within 10 seconds.";

                if (!string.Equals(mapName, "buyhouse", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(mapName, "house", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (!Bot.Player.Alive)
                            failure += " The player is dead.";
                        else if (Bot.Player.InCombat)
                            failure += " Still in combat.";
                    }
                    catch
                    {
                        // A diagnostic read must not replace the arrival failure.
                    }
                }
            }
        }

        Core.Logger(failure, logPrefix, messageBox: true, stopBot: true);
        return false;
    }

    public void EquipClass(ClassPreset preset)
    {
        if (Bot.ShouldExit)
            return;

        if (preset == null || string.IsNullOrWhiteSpace(preset.ClassName))
        {
            Core.Logger(
                "Class preset is invalid.",
                "EquipClass",
                messageBox: true,
                stopBot: true
            );
            return;
        }

        string? className = ResolveClassName(preset);
        if (className == null)
        {
            Core.Logger(
                $"{string.Join(" or ", new[] { preset.ClassName }.Concat(preset.AlternateClassNames))} is not in inventory or bank.",
                "EquipClass",
                messageBox: true,
                stopBot: true
            );
            return;
        }

        if (
            string.Equals(
                Bot.Player.CurrentClass?.Name,
                className,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            Core.Logger($"{className} already equipped.", "EquipClass");
            return;
        }

        if (!Bot.Inventory.Contains(className))
        {
            if (Bot.Flash.GetGameObject("ui.mcPopup.currentLabel") != "\"Bank\"")
                Bot.Bank.Open();

            Bot.Bank.Load(waitForLoad: false);
            Bot.Wait.ForTrue(() => Bot.Bank.Contains(className), 20);

            if (!Bot.Bank.Contains(className))
            {
                Core.Logger(
                    $"{className} is not in inventory or bank.",
                    "EquipClass",
                    messageBox: true,
                    stopBot: true
                );
                return;
            }

            if (!Core.HasSpaceFor(Bot.Bank.GetItem(className)))
            {
                Core.Logger(
                    $"{className} could not be moved from bank because no inventory slot is available.",
                    "EquipClass",
                    messageBox: true,
                    stopBot: true
                );
                return;
            }

            Bot.Bank.EnsureToInventory(className);
            Bot.Wait.ForTrue(() => Bot.Inventory.Contains(className), 14);

            if (!Bot.Inventory.Contains(className))
            {
                Core.Logger(
                    ExplainFailure($"{className} could not be moved from bank."),
                    "EquipClass",
                    messageBox: true,
                    stopBot: true
                );
                return;
            }
        }

        Core.Equip(className);
        Bot.Wait.ForTrue(
            () =>
                string.Equals(
                    Bot.Player.CurrentClass?.Name,
                    className,
                    StringComparison.OrdinalIgnoreCase
                ),
            40
        );

        if (
            string.Equals(
                Bot.Player.CurrentClass?.Name,
                className,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            Core.Logger($"{className} equipped.", "EquipClass");
            return;
        }

        Core.Logger(
            ExplainFailure($"{className} could not be equipped.", includeCombat: true),
            "EquipClass",
            messageBox: true,
            stopBot: true
        );
    }

    private string? ResolveClassName(ClassPreset preset)
    {
        string primaryClassName = preset.ClassName;
        string[] alternateClassNames = preset.AlternateClassNames;

        if (alternateClassNames.Length == 0)
            return primaryClassName;

        if (
            string.Equals(
                Bot.Player.CurrentClass?.Name,
                primaryClassName,
                StringComparison.OrdinalIgnoreCase
            )
            || Bot.Inventory.Contains(primaryClassName)
        )
            return primaryClassName;

        if (Bot.Flash.GetGameObject("ui.mcPopup.currentLabel") != "\"Bank\"")
            Bot.Bank.Open();

        Bot.Bank.Load(waitForLoad: false);
        Bot.Wait.ForTrue(
            () =>
                Bot.Bank.Contains(primaryClassName)
                || alternateClassNames.Any(name => Bot.Bank.Contains(name)),
            20
        );

        if (Bot.Bank.Contains(primaryClassName))
            return primaryClassName;

        foreach (string alternateClassName in alternateClassNames)
        {
            if (
                string.Equals(
                    Bot.Player.CurrentClass?.Name,
                    alternateClassName,
                    StringComparison.OrdinalIgnoreCase
                )
                || Bot.Inventory.Contains(alternateClassName)
                || Bot.Bank.Contains(alternateClassName)
            )
                return alternateClassName;
        }

        return null;
    }

    public void StartSkillEngine(
        int[] skills,
        string roleName,
        bool taunter,
        string logPrefix,
        SkillEngineMode mode = SkillEngineMode.Simple,
        bool useSurvivalSkill = true,
        string? maintainedPotion = null,
        int kingsEchoManaThreshold = 12,
        int blockedStrictSkill = 0,
        string blockedStrictSkillSelfAura = "",
        int blockedSimpleSkill = 0,
        string blockedSimpleSkillTargetAura = "",
        string blockedStrictSkillTargetAura = ""
    )
    {
        if (!ValidateFunctionBasedSkillsDisabled())
            return;

        if (skillEngineRunning)
            return;

        skillList = skills;
        role = roleName;
        isTaunter = taunter;
        LogPrefix = logPrefix;
        skillEngineMode = mode;
        this.useSurvivalSkill = useSurvivalSkill;
        this.maintainedPotion = maintainedPotion;
        this.kingsEchoManaThreshold = kingsEchoManaThreshold;
        this.blockedStrictSkill = blockedStrictSkill;
        this.blockedStrictSkillSelfAura = blockedStrictSkillSelfAura;
        this.blockedStrictSkillTargetAura = blockedStrictSkillTargetAura;
        this.blockedSimpleSkill = blockedSimpleSkill;
        this.blockedSimpleSkillTargetAura = blockedSimpleSkillTargetAura;
        skillIndex = 0;
        if (mode == SkillEngineMode.LichOptimized)
            ResetLich();
        if (mode == SkillEngineMode.ShadowStalkerOfTime)
            ResetSSOT();
        if (mode == SkillEngineMode.ArchivistOfTime)
            ResetArchivist();
        if (mode == SkillEngineMode.DracoKnight)
            ResetDracoKnight();
        if (mode == SkillEngineMode.MartialArtist)
            ResetMartialArtist();
        if (mode == SkillEngineMode.ChronoShadowHunterStable)
            ResetCSSNormalMode();
        if (mode == SkillEngineMode.ChronoShadowHunterGunslinger)
            ResetCSSGunslingerMode();
        skillEnginePaused = 0;
        ordinarySkillsSuppressed = 0;
        pendingAbsolutePriorityTauntMapId = 0;
        pendingTauntMapId = 0;
        pendingImmediateTauntMapId = 0;
        pendingSkillFiveMapId = 0;
        pendingImmediateSkillFiveMapId = 0;
        pendingAbsolutePrioritySkill = 0;
        pendingPrioritySkill = 0;
        pendingTargetedPrioritySkill = null;
        pendingLimitedPrioritySkill = null;
        shamanSkillThreeEnabled = true;
        skillEngineRunning = true;

        Bot.Events.ScriptStopping -= OnScriptStopping;
        Bot.Events.ScriptStopping += OnScriptStopping;

        skillThread = new Thread(SkillEngineLoop)
        {
            Name = "LoneWolf Skill Engine",
            IsBackground = true,
        };
        skillThread.Start();
    }

    public void StopSkillEngine()
    {
        skillEngineRunning = false;
        Bot.Events.ScriptStopping -= OnScriptStopping;

        Thread? thread = skillThread;
        if (thread != null && thread.IsAlive && Thread.CurrentThread != thread)
            thread.Join(2000);

        skillThread = null;
        skillEnginePaused = 0;
        ordinarySkillsSuppressed = 0;
        pendingAbsolutePriorityTauntMapId = 0;
        pendingTauntMapId = 0;
        pendingImmediateTauntMapId = 0;
        pendingSkillFiveMapId = 0;
        pendingImmediateSkillFiveMapId = 0;
        pendingAbsolutePrioritySkill = 0;
        pendingPrioritySkill = 0;
        pendingTargetedPrioritySkill = null;
        pendingLimitedPrioritySkill = null;
        shamanSkillThreeEnabled = true;
        maintainedPotion = null;
        blockedStrictSkill = 0;
        blockedStrictSkillSelfAura = string.Empty;
        blockedStrictSkillTargetAura = string.Empty;
        blockedSimpleSkill = 0;
        blockedSimpleSkillTargetAura = string.Empty;
    }

    public void SetSkillEngineSkills(int[] skills)
    {
        if (skills.Length == 0)
            return;

        skillList = skills;
        skillIndex = 0;
    }

    public bool StartPacketDetector(string command, string text)
        => StartPacketDetector(new[] { command }, new[] { text });

    public bool StartPacketDetector(string command, string text, bool queueMatches)
        => StartPacketDetector(
            new[] { command },
            new[] { text },
            choiceMode: false,
            queueMatches: queueMatches
        );

    public bool StartPacketDetector(string[] commands, string text)
        => StartPacketDetector(commands, new[] { text });

    public bool StartPacketDetector(string command, string[] texts)
        => StartPacketDetector(new[] { command }, texts);

    public bool StartPacketDetector(string[] commands, string[] texts)
        => StartPacketDetector(commands, texts, choiceMode: false);

    public bool StartPacketChoiceDetector(
        string command,
        string[] choices,
        string pauseSkillChoice = "",
        bool pauseEveryChoice = false
    ) => StartPacketChoiceDetector(
        command,
        choices,
        pauseSkillChoice,
        pauseEveryChoice,
        queueMatches: false
    );

    public bool StartPacketChoiceDetector(
        string command,
        string[] choices,
        string pauseSkillChoice,
        bool pauseEveryChoice,
        bool queueMatches
    ) => StartPacketDetector(
        new[] { command },
        choices,
        choiceMode: true,
        pauseSkillChoice: pauseSkillChoice,
        pauseEveryChoice: pauseEveryChoice,
        queueMatches: queueMatches
    );

    private bool StartPacketDetector(
        string[] commands,
        string[] texts,
        bool choiceMode,
        string pauseSkillChoice = "",
        bool pauseEveryChoice = false,
        bool queueMatches = false
    )
    {
        lock (packetDetectorLock)
        {
            StopPacketDetector();

            string[] validCommands = commands?
                .Where(command => !string.IsNullOrWhiteSpace(command))
                .Select(command => command.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? Array.Empty<string>();

            string[] validTexts = texts?
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? Array.Empty<string>();

            if (validCommands.Length == 0 || validTexts.Length == 0)
            {
                Core.Logger(
                    "Packet detector command and text are required.",
                    "CoreLoneWolf"
                );
                return false;
            }

            packetCommands = validCommands;
            packetTexts = validTexts;
            packetMatches = queueMatches ? new Queue<string>() : null;
            packetChoiceMode = choiceMode;
            packetSkillPauseChoice = choiceMode
                && validTexts.Contains(pauseSkillChoice, StringComparer.Ordinal)
                    ? pauseSkillChoice
                    : string.Empty;
            packetPauseEveryChoice = choiceMode && pauseEveryChoice;

            long runId = ++packetDetectorRunId;
            packetDetectorHandler = (function, args) => PacketDetectorFlashCall(runId, function, args);
            Bot.Flash.FlashCall += packetDetectorHandler;
            Bot.Events.ScriptStopping += OnPacketDetectorStopping;
            return true;
        }
    }

    public bool HasPacketDetection(int detectionNumber)
    {
        lock (packetDetectorLock)
            return detectionNumber > 0 && packetDetectionCount >= detectionNumber;
    }

    public string GetPacketDetectorCommand()
    {
        lock (packetDetectorLock)
            return packetSelectedCommand;
    }

    public string GetPacketDetectorPacket() =>
        ReadPacketDetectorMatch(choiceMode: false);

    public string GetPacketDetectorChoice() =>
        ReadPacketDetectorMatch(choiceMode: true);

    private string ReadPacketDetectorMatch(bool choiceMode)
    {
        lock (packetDetectorLock)
        {
            return packetChoiceMode == choiceMode
                && packetMatches != null
                && packetMatches.TryDequeue(out string? match)
                ? match
                : string.Empty;
        }
    }

    public void StopPacketDetector()
    {
        lock (packetDetectorLock)
        {
            if (packetDetectorHandler != null)
                Bot.Flash.FlashCall -= packetDetectorHandler;
            packetDetectorHandler = null;
            Bot.Events.ScriptStopping -= OnPacketDetectorStopping;
            packetCommands = Array.Empty<string>();
            packetSelectedCommand = string.Empty;
            packetTexts = Array.Empty<string>();
            packetMatches = null;
            packetChoiceMode = false;
            packetSkillPauseChoice = string.Empty;
            packetPauseEveryChoice = false;
            Volatile.Write(ref skillEnginePaused, 0);
            packetDetectionCount = 0;
        }
    }

    public void ResumeSkillEngine()
    {
        Volatile.Write(ref skillEnginePaused, 0);
    }

    public void SetOrdinarySkillsSuppressed(bool suppressed)
    {
        Volatile.Write(ref ordinarySkillsSuppressed, suppressed ? 1 : 0);
    }

    public void RequestTaunt(int mapId)
    {
        if (mapId > 0)
        {
            Volatile.Write(ref pendingTauntMapId, mapId);
        }
    }

    public void RequestAbsolutePriorityTaunt(int mapId)
    {
        if (mapId > 0)
        {
            Volatile.Write(ref pendingAbsolutePriorityTauntMapId, mapId);
        }
    }

    public bool HasPendingAbsolutePriorityTaunt() =>
        Volatile.Read(ref pendingAbsolutePriorityTauntMapId) > 0;

    public bool RequestImmediateTaunt(int mapId)
    {
        if (
            !Bot.Player.Alive
            || !IsTaunterRole()
            || mapId <= 0
            || GetMonsterHP(mapId) <= 0
            || !Bot.Skills.CanUseSkill(5)
        )
            return false;

        Volatile.Write(ref pendingImmediateTauntMapId, mapId);
        return true;
    }

    public void RequestSkillFive(int mapId)
    {
        if (mapId > 0)
        {
            Volatile.Write(ref pendingSkillFiveMapId, mapId);
        }
    }

    public void RequestAbsolutePrioritySkill(int skill)
    {
        if (skill is >= 1 and <= 5)
        {
            Volatile.Write(ref pendingAbsolutePrioritySkill, skill);
        }
    }

    public bool HasPendingAbsolutePrioritySkill() =>
        Volatile.Read(ref pendingAbsolutePrioritySkill) > 0;

    public void RequestPrioritySkill(int skill)
    {
        if (skill is >= 1 and <= 4)
        {
            Volatile.Write(ref pendingPrioritySkill, skill);
        }
    }

    public bool HasPendingPrioritySkill() =>
        Volatile.Read(ref pendingPrioritySkill) > 0;

    public void RequestLimitedPrioritySkill(int skill, int uses)
    {
        if (skill is < 1 or > 4 || uses <= 0)
            return;

        Volatile.Write(
            ref pendingLimitedPrioritySkill,
            new LimitedPrioritySkillRequest(skill, uses)
        );
    }

    public bool HasPendingLimitedPrioritySkill() =>
        Volatile.Read(ref pendingLimitedPrioritySkill) != null;

    public bool RequestTargetedPrioritySkill(
        int skill,
        int targetMapId,
        int returnMapId
    )
    {
        if (
            skill is < 1 or > 4
            || targetMapId <= 0
            || returnMapId <= 0
        )
            return false;

        TargetedPrioritySkillRequest request = new(
            skill,
            targetMapId,
            returnMapId
        );
        bool accepted = Interlocked.CompareExchange(
            ref pendingTargetedPrioritySkill,
            request,
            null
        ) == null;
        return accepted;
    }

    public bool HasPendingTargetedPrioritySkill() =>
        Volatile.Read(ref pendingTargetedPrioritySkill) != null;

    public void SetShamanSkillThreeEnabled(bool enabled)
    {
        Volatile.Write(ref shamanSkillThreeEnabled, enabled);
    }

    public bool RequestImmediateSkillFive(int mapId)
    {
        if (
            !Bot.Player.Alive
            || mapId <= 0
            || GetMonsterHP(mapId) <= 0
            || !Bot.Skills.CanUseSkill(5)
        )
            return false;

        Volatile.Write(ref pendingImmediateSkillFiveMapId, mapId);
        return true;
    }

    private bool OnScriptStopping(Exception? exception)
    {
        StopSkillEngine();
        return true;
    }

    private bool OnPacketDetectorStopping(Exception? exception)
    {
        StopPacketDetector();
        return true;
    }

    #region UNUSED ON PURPOSE - Event-assisted scheduler helpers
    // Dormant until Skua supplies a single-call AS3 cooldown helper. These methods
    // are deliberately not called by the active worker or request/lifecycle paths,
    // and SkillWakeFlashCall is not subscribed. The current four-read predictor
    // remains reference code, not an enabled optimization.
    // Future integration must restore start/stop resets, request notifications,
    // packet subscription/cleanup, and per-pass timing before reconnecting waits.
    private static long SkillClockNow() =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void WakeSkillEngine()
    {
        Volatile.Write(ref skillWakeFromRequest, 1);
        skillWake.Set();
    }

    private void ResetSkillWake()
    {
        skillWake.Reset();
        Volatile.Write(ref skillWakeFromRequest, 0);
        Volatile.Write(ref skillWakeFromPacket, 0);
    }

    private bool SkillWaitInterrupted()
    {
        if (!skillEngineRunning || Bot.ShouldExit)
            return true;

        if (Interlocked.Exchange(ref skillWakeFromRequest, 0) == 0)
            return false;

        // Consume this notification, not the pending request: a cooldown-blocked request still waits.
        skillWake.WaitOne(0);
        return true;
    }

    // Combat packets (auras, health, mana, stats) can make a skill usable before any cooldown ends.
    private void SkillWakeFlashCall(string function, object[] args)
    {
        if (
            !skillEngineRunning
            || !string.Equals(function, "pext", StringComparison.Ordinal)
            || args.Length == 0
            || args[0] is not string packet
        )
            return;

        foreach (string marker in SkillWakePacketMarkers)
        {
            if (!packet.Contains(marker, StringComparison.Ordinal))
                continue;

            Volatile.Write(ref skillWakeFromPacket, 1);
            skillWake.Set();
            return;
        }
    }

    // Only predict the lanes the worker can reach; this never decides whether to cast a skill.
    private int GetSkillWakeMask()
    {
        if (Volatile.Read(ref pendingAbsolutePriorityTauntMapId) > 0)
            return 1 << 5;

        if (Volatile.Read(ref skillEnginePaused) > 0)
            return 0;

        int absoluteSkill = Volatile.Read(ref pendingAbsolutePrioritySkill);
        if (absoluteSkill > 0)
            return 1 << absoluteSkill;

        if (
            Volatile.Read(ref pendingTauntMapId) > 0
            || Volatile.Read(ref pendingImmediateTauntMapId) > 0
        )
            return 1 << 5;

        if (Volatile.Read(ref ordinarySkillsSuppressed) > 0)
            return 0;

        if (
            Volatile.Read(ref pendingSkillFiveMapId) > 0
            || Volatile.Read(ref pendingImmediateSkillFiveMapId) > 0
        )
            return 1 << 5;

        TargetedPrioritySkillRequest? targeted = Volatile.Read(ref pendingTargetedPrioritySkill);
        if (targeted != null)
            return 1 << targeted.Skill;

        int prioritySkill = Volatile.Read(ref pendingPrioritySkill);
        if (prioritySkill > 0)
            return 1 << prioritySkill;

        int mask = 0;
        int[] skills = Volatile.Read(ref skillList);
        if (
            skillEngineMode is SkillEngineMode.Strict
                or SkillEngineMode.ShadowStalkerOfTime
        )
        {
            if (skillEngineMode == SkillEngineMode.ShadowStalkerOfTime && ssotOpeningComplete)
                skills = SSOTLoopSkills;

            int index = skillIndex;
            if (index >= 0 && index < skills.Length && skills[index] is >= 0 and <= 5)
                mask = 1 << skills[index];
        }
        else if (
            skillEngineMode is SkillEngineMode.ChronoShadowHunterStable
                or SkillEngineMode.ChronoShadowHunterGunslinger
        )
        {
            mask = (1 << 1) | (1 << 3) | (1 << 4);
            if (skillEngineMode == SkillEngineMode.ChronoShadowHunterGunslinger && cssGunslingerFiring)
                mask |= 1 << 0;
        }
        else
        {
            foreach (int skill in skills)
            {
                if (skill is >= 0 and <= 5)
                    mask |= 1 << skill;
            }

            // Conservative unions avoid extra aura/health/mana reads in the scheduler.
            switch (skillEngineMode)
            {
                case SkillEngineMode.Guardian:
                case SkillEngineMode.ScionOfFlames:
                    mask |= 1 << 4;
                    break;
                case SkillEngineMode.Shaman:
                    mask |= 1 << 4;
                    if (Volatile.Read(ref shamanSkillThreeEnabled))
                        mask |= 1 << 3;
                    break;
                case SkillEngineMode.LightCasterHealing:
                case SkillEngineMode.ArchFiendNoHealing:
                case SkillEngineMode.VoidHighlord:
                    mask |= 1 << 3;
                    break;
                case SkillEngineMode.ArcanaInvoker:
                    mask |= 1 << 1;
                    break;
                case SkillEngineMode.KingsEcho:
                    mask |= 1 << 4;
                    if (useSurvivalSkill)
                        mask |= 1 << 3;
                    break;
            }
        }

        LimitedPrioritySkillRequest? limited = Volatile.Read(ref pendingLimitedPrioritySkill);
        if (limited != null)
            mask |= 1 << limited.Skill;

        if (!string.IsNullOrWhiteSpace(maintainedPotion))
            mask |= 1 << 5;

        return mask;
    }

    // When the next relevant skill comes off cooldown, on the game's clock (the PC's, in milliseconds); 0 when
    // none is waiting on one or the game could not be read. The same rule as the game's own check:
    // the global cooldown, then the skill's cooldown shortened by haste.
    private long NextSkillReadyAt()
    {
        int mask = GetSkillWakeMask();
        if (mask == 0)
            return 0;

        try
        {
            string? json = Bot.Flash.GetGameObject("world.actions.active");
            if (string.IsNullOrWhiteSpace(json) || json == "null")
                return 0;

            JArray skills = JArray.Parse(json);
            double globalEnd =
                Bot.Flash.GetGameObject<double>("world.GCDTS")
                + Bot.Flash.GetGameObject<double>("world.GCD");
            double haste = Bot.Flash.GetGameObject<double>(
                "world.myAvatar.dataLeaf.sta.$tha"
            );
            double cooldownFactor = 1 - Math.Min(Math.Max(haste, -1), 0.5);
            long now = SkillClockNow();
            long next = 0;

            // Include manual skill 0 only when the selected mode/rotation actually uses it.
            for (int index = 0; index < skills.Count && index <= 5; index++)
            {
                if ((mask & (1 << index)) == 0 || skills[index] is not JObject skill)
                    continue;

                double cooldown =
                    (double?)skill["OldCD"] ?? (double?)skill["cd"] ?? 0;
                double lastUsed = (double?)skill["ts"] ?? 0;
                long readyAt = (long)Math.Ceiling(
                    Math.Max(
                        globalEnd,
                        lastUsed + Math.Round(cooldown * cooldownFactor)
                    )
                );

                if (readyAt > now && (next == 0 || readyAt < next))
                    next = readyAt;
            }

            return next;
        }
        catch (Exception ex)
        {
            if (!skillTimingFailureLogged)
            {
                skillTimingFailureLogged = true;
                Core.Logger(
                    $"{LogPrefix} skill cooldowns could not be read ({ex.Message}); checking every {SkillPollDelay} ms instead."
                );
            }

            return 0;
        }
    }

    // Sleeps until the next skill comes off cooldown, a packet changes the fight, or a request comes in;
    // never longer than maxWait.
    private void WaitForSkillChange(int maxWait)
    {
        if (SkillWaitInterrupted())
            return;

        long readyAt = NextSkillReadyAt();
        if (SkillWaitInterrupted())
            return;

        int wait = maxWait;
        if (readyAt > 0)
            wait = (int)Math.Clamp(readyAt - SkillClockNow() + 1, 1, maxWait);

        if (!skillWake.WaitOne(wait))
            return;

        if (SkillWaitInterrupted())
            return;

        if (Interlocked.Exchange(ref skillWakeFromPacket, 0) == 0)
            return;

        // A packet: let the game apply it, and keep a burst of packets to one pass. Not past the
        // moment a skill is ready, though.
        long now = SkillClockNow();
        long settle = Math.Max(
            SkillPacketSettleDelay,
            SkillPacketPassGap - (now - skillPassStartedAt)
        );
        if (readyAt > 0)
            settle = Math.Min(settle, Math.Max(readyAt - now + 1, 0));
        long settleEnd = now + settle;
        while (settle > 0)
        {
            if (SkillWaitInterrupted())
                return;

            // Requests interrupt settling; packet bursts keep the original bounded deadline.
            skillWake.WaitOne((int)settle);
            if (SkillWaitInterrupted())
                return;

            settle = settleEnd - SkillClockNow();
        }
    }

    #endregion

    private void PacketDetectorFlashCall(long runId, string function, object[] args)
    {
        if (
            !string.Equals(function, "pext", StringComparison.Ordinal)
            || args.Length == 0
            || args[0] is not string packet
        )
            return;

        lock (packetDetectorLock)
        {
            if (packetDetectorHandler == null || packetDetectorRunId != runId)
                return;

            string selectedChoice = string.Empty;
            if (packetChoiceMode)
            {
                foreach (string text in packetTexts)
                {
                    if (!packet.Contains(text, StringComparison.Ordinal))
                        continue;

                    selectedChoice = text;
                    break;
                }

                if (selectedChoice.Length == 0)
                    return;
            }
            else if (packetTexts.Any(text => !packet.Contains(text, StringComparison.Ordinal)))
                return;

            if (packetSelectedCommand.Length == 0)
            {
                foreach (string command in packetCommands)
                {
                    string commandMarker = $"\"cmd\":\"{command}\"";
                    if (!packet.Contains(commandMarker, StringComparison.Ordinal))
                        continue;

                    packetSelectedCommand = command;
                    break;
                }
            }

            if (
                packetSelectedCommand.Length == 0
                || !packet.Contains(
                    $"\"cmd\":\"{packetSelectedCommand}\"",
                    StringComparison.Ordinal
                )
            )
                return;

            if (
                packetChoiceMode
                && (packetPauseEveryChoice
                    || string.Equals(selectedChoice, packetSkillPauseChoice, StringComparison.Ordinal))
            )
                Volatile.Write(ref skillEnginePaused, 1);

            packetMatches?.Enqueue(packetChoiceMode ? selectedChoice : packet);
            packetDetectionCount++;
        }
    }

    private void SkillEngineLoop()
    {
        try
        {
            while (skillEngineRunning && !Bot.ShouldExit)
            {
                if (!Bot.Player.Alive)
                {
                    if (skillEngineMode == SkillEngineMode.LichOptimized)
                        ResetLich();
                    if (skillEngineMode == SkillEngineMode.ShadowStalkerOfTime)
                        ResetSSOT();
                    if (skillEngineMode == SkillEngineMode.ArchivistOfTime)
                        ResetArchivist();
                    if (skillEngineMode == SkillEngineMode.DracoKnight)
                        ResetDracoKnight();
                    if (skillEngineMode == SkillEngineMode.MartialArtist)
                        ResetMartialArtist();

                    if (
                        skillEngineMode is SkillEngineMode.Simple
                            or SkillEngineMode.LightCasterHealing
                            or SkillEngineMode.ArchFiendNoHealing
                            or SkillEngineMode.VoidHighlord
                            or SkillEngineMode.ChaosAvengerOptimized
                            or SkillEngineMode.ScionOfFlames
                            or SkillEngineMode.GreatThief
                            or SkillEngineMode.ChaosShaper
                            or SkillEngineMode.KathoolAdeptOptimized
                    )
                        skillIndex = 0;

                    Volatile.Write(ref pendingAbsolutePrioritySkill, 0);
                    Volatile.Write(ref pendingPrioritySkill, 0);
                    Volatile.Write(ref pendingLimitedPrioritySkill, null);
                }

                int absolutePriorityTauntMapId = Volatile.Read(
                    ref pendingAbsolutePriorityTauntMapId
                );
                if (absolutePriorityTauntMapId > 0)
                {
                    if (
                        !Bot.Player.Alive
                        || !IsTaunterRole()
                        || GetMonsterHP(absolutePriorityTauntMapId) <= 0
                    )
                    {
                        Interlocked.CompareExchange(
                            ref pendingAbsolutePriorityTauntMapId,
                            0,
                            absolutePriorityTauntMapId
                        );
                        Volatile.Write(ref skillEnginePaused, 0);
                    }
                    else
                    {
                        var target = Bot.Player.Target;
                        if (
                            !Bot.Player.HasTarget
                            || target?.MapID != absolutePriorityTauntMapId
                            || target?.HP <= 0
                        )
                            Bot.Combat.Attack(absolutePriorityTauntMapId);
                        else if (
                            Bot.Skills.CanUseSkill(5)
                            && Bot.Skills.UseSkill(5)
                        )
                        {
                            Interlocked.CompareExchange(
                                ref pendingAbsolutePriorityTauntMapId,
                                0,
                                absolutePriorityTauntMapId
                            );
                            Volatile.Write(ref skillEnginePaused, 0);
                            Core.Logger(
                                $"{LogPrefix} {role} used absolute priority taunt."
                            );
                        }
                    }

                    Bot.Sleep(SkillPollDelay);
                    continue;
                }

                if (Volatile.Read(ref skillEnginePaused) > 0)
                {
                    Bot.Sleep(SkillPollDelay);
                    continue;
                }

                if (Bot.Combat.StopAttacking)
                {
                    Bot.Sleep(SkillPollDelay);
                    continue;
                }

                int absolutePrioritySkill = Volatile.Read(
                    ref pendingAbsolutePrioritySkill
                );
                bool absolutePrioritySkillPending = absolutePrioritySkill > 0;
                bool absolutePrioritySkillUsed = absolutePrioritySkillPending
                    && Bot.Skills.CanUseSkill(absolutePrioritySkill)
                    && Bot.Skills.UseSkill(absolutePrioritySkill);

                if (absolutePrioritySkillUsed)
                {
                    Interlocked.CompareExchange(
                        ref pendingAbsolutePrioritySkill,
                        0,
                        absolutePrioritySkill
                    );
                    Core.Logger($"{LogPrefix} {role} used absolute priority skill {absolutePrioritySkill}.");
                }

                if (absolutePrioritySkillPending)
                {
                    Bot.Sleep(SkillPollDelay);
                    continue;
                }

                int tauntMapId = Interlocked.Exchange(ref pendingTauntMapId, 0);

                if (tauntMapId > 0)
                    TauntMonster(tauntMapId);
                else
                {
                    int immediateTauntMapId = Interlocked.Exchange(
                        ref pendingImmediateTauntMapId,
                        0
                    );
                    bool immediateTauntUsed = immediateTauntMapId > 0
                        && ImmediateTaunt(immediateTauntMapId);

                    if (Volatile.Read(ref ordinarySkillsSuppressed) > 0)
                    {
                        Bot.Sleep(SkillPollDelay);
                        continue;
                    }

                    int skillFiveMapId = immediateTauntUsed
                        ? 0
                        : Interlocked.Exchange(ref pendingSkillFiveMapId, 0);
                    bool skillFiveUsed = !immediateTauntUsed
                        && skillFiveMapId > 0
                        && UseSkillFive(skillFiveMapId);

                    int immediateSkillFiveMapId = immediateTauntUsed || skillFiveUsed
                        ? 0
                        : Interlocked.Exchange(
                            ref pendingImmediateSkillFiveMapId,
                            0
                        );
                    bool immediateSkillFiveUsed = !immediateTauntUsed
                        && !skillFiveUsed
                        && immediateSkillFiveMapId > 0
                        && ImmediateSkillFive(immediateSkillFiveMapId);

                    TargetedPrioritySkillRequest? targetedPrioritySkill =
                        Volatile.Read(ref pendingTargetedPrioritySkill);
                    bool targetedPrioritySkillPending =
                        targetedPrioritySkill != null;
                    bool targetedPrioritySkillUsed = !immediateTauntUsed
                        && !skillFiveUsed
                        && !immediateSkillFiveUsed
                        && targetedPrioritySkill != null
                        && UseTargetedPrioritySkill(targetedPrioritySkill);

                    if (targetedPrioritySkillUsed)
                    {
                        Interlocked.CompareExchange(
                            ref pendingTargetedPrioritySkill,
                            null,
                            targetedPrioritySkill
                        );
                    }

                    int prioritySkill = Volatile.Read(ref pendingPrioritySkill);
                    bool prioritySkillPending = prioritySkill > 0;
                    bool prioritySkillUsed = !immediateTauntUsed
                        && !skillFiveUsed
                        && !immediateSkillFiveUsed
                        && !targetedPrioritySkillPending
                        && prioritySkillPending
                        && Bot.Skills.CanUseSkill(prioritySkill)
                        && Bot.Skills.UseSkill(prioritySkill);

                    if (prioritySkillUsed)
                    {
                        Interlocked.CompareExchange(
                            ref pendingPrioritySkill,
                            0,
                            prioritySkill
                        );
                        Core.Logger($"{LogPrefix} {role} used priority skill {prioritySkill}.");
                    }

                    LimitedPrioritySkillRequest? limitedPrioritySkill =
                        Volatile.Read(ref pendingLimitedPrioritySkill);
                    bool limitedPrioritySkillUsed = !immediateTauntUsed
                        && !skillFiveUsed
                        && !immediateSkillFiveUsed
                        && !targetedPrioritySkillPending
                        && !prioritySkillPending
                        && limitedPrioritySkill != null
                        && Bot.Skills.CanUseSkill(limitedPrioritySkill.Skill)
                        && Bot.Skills.UseSkill(limitedPrioritySkill.Skill);

                    if (limitedPrioritySkillUsed && limitedPrioritySkill != null)
                    {
                        LimitedPrioritySkillRequest? replacement =
                            limitedPrioritySkill.RemainingUses > 1
                                ? new LimitedPrioritySkillRequest(
                                    limitedPrioritySkill.Skill,
                                    limitedPrioritySkill.RemainingUses - 1
                                )
                                : null;
                        LimitedPrioritySkillRequest? observed =
                            Interlocked.CompareExchange(
                                ref pendingLimitedPrioritySkill,
                                replacement,
                                limitedPrioritySkill
                            );
                        int remainingUses = observed == limitedPrioritySkill
                            ? replacement?.RemainingUses ?? 0
                            : Volatile.Read(ref pendingLimitedPrioritySkill)
                                ?.RemainingUses ?? 0;
                        Core.Logger(
                            $"{LogPrefix} {role} used limited priority skill {limitedPrioritySkill.Skill}. {remainingUses} uses remain."
                        );
                    }

                    bool potionUsed = !immediateTauntUsed
                        && !skillFiveUsed
                        && !immediateSkillFiveUsed
                        && !targetedPrioritySkillPending
                        && !prioritySkillPending
                        && !limitedPrioritySkillUsed
                        && !string.IsNullOrWhiteSpace(maintainedPotion)
                        && MaintainPotion(maintainedPotion);

                    if (
                        !immediateTauntUsed
                        && !skillFiveUsed
                        && !immediateSkillFiveUsed
                        && !targetedPrioritySkillPending
                        && !prioritySkillPending
                        && !limitedPrioritySkillUsed
                        && !potionUsed
                    )
                    {
                        if (skillEngineMode == SkillEngineMode.Strict)
                            StrictSkillEngine(skillList, ref skillIndex);
                        else if (skillEngineMode == SkillEngineMode.KingsEcho)
                            KingsEchoSkillEngine(useSurvivalSkill);
                        else if (skillEngineMode == SkillEngineMode.ArcanaInvoker)
                            ArcanaInvokerSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.ChronoShadowHunterStable)
                            CSSNormalMode();
                        else if (
                            skillEngineMode == SkillEngineMode.ChronoShadowHunterGunslinger
                        )
                            CSSGunslingerMode();
                        else if (skillEngineMode == SkillEngineMode.Shaman)
                            ShamanSkillEngine();
                        else if (
                            skillEngineMode == SkillEngineMode.LightCasterHealing
                        )
                            LightCasterHealingSkillEngine();
                        else if (
                            skillEngineMode == SkillEngineMode.ArchFiendNoHealing
                        )
                            ArchFiendNoHealingSkillEngine();
                        else if (
                            skillEngineMode == SkillEngineMode.VoidHighlord
                        )
                            VoidHighlordSkillEngine();
                        else if (
                            skillEngineMode
                            == SkillEngineMode.ChaosAvengerOptimized
                        )
                            ChaosAvengerOptimizedSkillEngine();
                        else if (
                            skillEngineMode == SkillEngineMode.ScionOfFlames
                        )
                            ScionOfFlamesSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.Guardian)
                            GuardianSkillEngine();
                        else if (
                            skillEngineMode == SkillEngineMode.ShadowStalkerOfTime
                        )
                            SSOTSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.GreatThief)
                            GreatThiefSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.ArchivistOfTime)
                            ArchivistSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.DracoKnight)
                            DracoKnightSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.MartialArtist)
                            MartialArtistSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.ChaosShaper)
                            ChaosShaperSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.KathoolAdeptOptimized)
                            KathoolAdeptOptimizedSkillEngine();
                        else if (skillEngineMode == SkillEngineMode.LichOptimized)
                            LichOptimizedSkillEngine();
                        else if (
                            skillEngineMode == SkillEngineMode.Simple
                            && blockedSimpleSkill is >= 1 and <= 4
                            && !string.IsNullOrWhiteSpace(
                                blockedSimpleSkillTargetAura
                            )
                        )
                            AuraBlockedSimpleSkillEngine();
                        else
                            CustomSkillEngine();
                    }
                }

                Bot.Sleep(
                    skillEngineMode == SkillEngineMode.ChronoShadowHunterGunslinger
                        && cssGunslingerFiring
                        ? CSSGunslingerFirePollDelay
                        : SkillPollDelay
                );
            }
        }
        catch (Exception ex)
        {
            Core.Logger($"{LogPrefix} skill engine stopped: {ex.Message}");
        }
        finally
        {
            skillEngineRunning = false;
            skillEnginePaused = 0;
            ordinarySkillsSuppressed = 0;
            pendingAbsolutePriorityTauntMapId = 0;
            pendingTauntMapId = 0;
            pendingImmediateTauntMapId = 0;
            pendingSkillFiveMapId = 0;
            pendingImmediateSkillFiveMapId = 0;
            pendingAbsolutePrioritySkill = 0;
            pendingPrioritySkill = 0;
            pendingTargetedPrioritySkill = null;
            pendingLimitedPrioritySkill = null;
            shamanSkillThreeEnabled = true;
            maintainedPotion = null;
        }
    }

    private bool UseTargetedPrioritySkill(
        TargetedPrioritySkillRequest request
    )
    {
        if (
            !Bot.Player.Alive
            || request.TargetMapId <= 0
            || GetMonsterHP(request.TargetMapId) <= 0
        )
            return false;

        Bot.Combat.Attack(request.TargetMapId);
        Bot.Sleep(100);

        if (
            !Bot.Player.Alive
            || !Bot.Player.HasTarget
            || Bot.Player.Target?.MapID != request.TargetMapId
            || Bot.Player.Target?.HP <= 0
            || !Bot.Skills.CanUseSkill(request.Skill)
            || !Bot.Skills.UseSkill(request.Skill)
        )
            return false;

        Core.Logger(
            $"{LogPrefix} {role} used targeted priority skill {request.Skill} on MapID {request.TargetMapId}."
        );

        if (GetMonsterHP(request.ReturnMapId) > 0)
            Bot.Combat.Attack(request.ReturnMapId);

        return true;
    }

    private bool ImmediateTaunt(int mapId)
    {
        if (
            !Bot.Player.Alive
            || !IsTaunterRole()
            || mapId <= 0
            || GetMonsterHP(mapId) <= 0
            || !Bot.Skills.CanUseSkill(5)
        )
            return false;

        Bot.Combat.Attack(mapId);
        Bot.Sleep(100);

        if (
            !Bot.Player.HasTarget
            || Bot.Player.Target?.MapID != mapId
            || Bot.Player.Target?.HP <= 0
            || !Bot.Skills.CanUseSkill(5)
        )
            return false;

        if (!Bot.Skills.UseSkill(5))
            return false;

        Core.Logger($"{LogPrefix} {role} used immediate taunt.");
        return true;
    }

    private bool UseSkillFive(int mapId)
    {
        if (!Bot.Player.Alive || mapId <= 0 || GetMonsterHP(mapId) <= 0)
            return false;

        Bot.Combat.Attack(mapId);
        Bot.Sleep(100);

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return false;

        if (Bot.Skills.CanUseSkill(5))
        {
            Bot.Skills.UseSkill(5);
            Core.Logger($"{LogPrefix} {role} used skill 5 immediately.");
            Bot.Sleep(150);
            Bot.Combat.Attack(mapId);
            return true;
        }

        Core.Logger($"{LogPrefix} {role} waiting 750ms for skill 5.");
        Bot.Sleep(750);

        if (!Bot.Player.Alive || GetMonsterHP(mapId) <= 0)
            return false;

        Bot.Combat.Attack(mapId);
        Bot.Sleep(100);

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return false;

        if (Bot.Skills.CanUseSkill(5))
        {
            Bot.Skills.UseSkill(5);
            Core.Logger($"{LogPrefix} {role} used skill 5 after 750ms.");
            Bot.Sleep(150);
            Bot.Combat.Attack(mapId);
            return true;
        }

        Core.Logger($"{LogPrefix} {role} could not use skill 5 after 750ms.");
        Bot.Combat.Attack(mapId);
        return false;
    }

    private bool ImmediateSkillFive(int mapId)
    {
        if (
            !Bot.Player.Alive
            || mapId <= 0
            || GetMonsterHP(mapId) <= 0
            || !Bot.Skills.CanUseSkill(5)
        )
            return false;

        Bot.Combat.Attack(mapId);
        Bot.Sleep(100);

        if (
            !Bot.Player.HasTarget
            || Bot.Player.Target?.MapID != mapId
            || Bot.Player.Target?.HP <= 0
            || !Bot.Skills.CanUseSkill(5)
        )
            return false;

        if (!Bot.Skills.UseSkill(5))
            return false;

        Core.Logger($"{LogPrefix} {role} used immediate skill 5.");
        return true;
    }

    public bool TauntMonster(int mapId)
    {
        if (!Bot.Player.Alive || !IsTaunterRole() || mapId <= 0 || GetMonsterHP(mapId) <= 0)
        {
            return false;
        }

        Bot.Combat.Attack(mapId);
        Bot.Sleep(100);

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return false;

        if (Bot.Skills.CanUseSkill(5))
        {
            Bot.Skills.UseSkill(5);
            Core.Logger($"{LogPrefix} {role} used taunt immediately.");
            Bot.Sleep(150);
            Bot.Combat.Attack(mapId);
            return true;
        }

        Core.Logger($"{LogPrefix} {role} waiting 750ms for skill 5.");
        Bot.Sleep(750);

        if (!Bot.Player.Alive || GetMonsterHP(mapId) <= 0)
            return false;

        Bot.Combat.Attack(mapId);
        Bot.Sleep(100);

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return false;

        if (Bot.Skills.CanUseSkill(5))
        {
            Bot.Skills.UseSkill(5);
            Core.Logger($"{LogPrefix} {role} used taunt after 750ms.");
            Bot.Sleep(150);
            Bot.Combat.Attack(mapId);
            return true;
        }

        Core.Logger($"{LogPrefix} {role} could not use skill 5 after 750ms.");
        Bot.Combat.Attack(mapId);
        return false;
    }

    public void CustomSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        int[] skillList = GetSkillList();

        if (skillList.Length == 0)
            return;

        for (int offset = 0; offset < skillList.Length; offset++)
        {
            int index = (skillIndex + offset) % skillList.Length;
            int skill = skillList[index];

            if (!Bot.Skills.CanUseSkill(skill))
                continue;

            Bot.Skills.UseSkill(skill);
            skillIndex = (index + 1) % skillList.Length;
            return;
        }
    }

    private void KathoolAdeptOptimizedSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        int[] skills = GetSkillList();

        if (skills.Length == 0)
            return;

        int feedingStacks = Bot.Self.GetAuraStacks("Feeding");

        for (int offset = 0; offset < skills.Length; offset++)
        {
            int index = (skillIndex + offset) % skills.Length;
            int skill = skills[index];

            if ((index == 0 && feedingStacks > 0) || (index == 1 && feedingStacks < 10))
                continue;

            if (!Bot.Skills.CanUseSkill(skill))
                continue;

            Bot.Skills.UseSkill(skill);
            skillIndex = (index + 1) % skills.Length;
            return;
        }
    }

    private void AuraBlockedSimpleSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        int[] skills = GetSkillList();

        if (skills.Length == 0)
            return;

        bool blockSkill = Bot.Target.GetAura(blockedSimpleSkillTargetAura) != null;

        for (int offset = 0; offset < skills.Length; offset++)
        {
            int index = (skillIndex + offset) % skills.Length;
            int skill = skills[index];

            if (blockSkill && skill == blockedSimpleSkill)
                continue;

            if (!Bot.Skills.CanUseSkill(skill))
                continue;

            Bot.Skills.UseSkill(skill);
            skillIndex = (index + 1) % skills.Length;
            return;
        }
    }

    private void GuardianSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        float guardianSpirit = Bot.Self.Auras
            .Where(aura =>
                aura.Name.Equals(
                    GuardianSpiritAura,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .Select(aura => aura.Value)
            .DefaultIfEmpty(0)
            .Max();
        bool skillFourBlocked =
            blockedSimpleSkill == 4
            && !string.IsNullOrWhiteSpace(blockedSimpleSkillTargetAura)
            && Bot.Target.GetAura(blockedSimpleSkillTargetAura) != null;

        if (guardianSpirit >= 15 && !skillFourBlocked)
        {
            if (Bot.Skills.CanUseSkill(4))
                Bot.Skills.UseSkill(4);

            return;
        }

        CustomSkillEngine();
    }

    private void ChaosAvengerOptimizedSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (Bot.Target.GetAura("Branded") != null)
            return;

        CustomSkillEngine();
    }

    private void ScionOfFlamesSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (Bot.Self.HasActiveAura("Fuel The Flame"))
        {
            if (Bot.Skills.CanUseSkill(4))
                Bot.Skills.UseSkill(4);

            return;
        }

        CustomSkillEngine();
    }

    private void GreatThiefSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        var stealth = Bot.Self.GetAuraSnapshot("Stealth");
        if (
            stealth == null
            || stealth.RemainingTime <= 1
        )
        {
            if (Bot.Skills.CanUseSkill(2))
                Bot.Skills.UseSkill(2);

            return;
        }

        CustomSkillEngine();
    }

    private void LightCasterHealingSkillEngine()
    {
        if (Bot.Skills.CanUseSkill(3))
        {
            Bot.Skills.UseSkill(3);
            return;
        }

        CustomSkillEngine();
    }

    private void ArchFiendNoHealingSkillEngine()
    {
        if (
            !Bot.Self.HasActiveAura(ArchFiendsMarkAura)
            && Bot.Skills.CanUseSkill(3)
        )
        {
            Bot.Skills.UseSkill(3);
            return;
        }

        CustomSkillEngine();
    }

    private void VoidHighlordSkillEngine()
    {
        double healthPercentage =
            Bot.Player.MaxHealth > 0
                ? (double)Bot.Player.Health / Bot.Player.MaxHealth * 100
                : 0;

        if (
            healthPercentage > 90
            && Bot.Skills.CanUseSkill(3)
            && Bot.Skills.UseSkill(3)
        )
            return;

        CustomSkillEngine();
    }

    public void DirectSkillEngine()
    {
        if (!Bot.Player.Alive)
            return;

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        int[] skillList = GetSkillList();

        if (skillList.Length == 0)
            return;

        for (int offset = 0; offset < skillList.Length; offset++)
        {
            int index = (skillIndex + offset) % skillList.Length;

            if (!Bot.Skills.UseSkill(skillList[index]))
                continue;

            skillIndex = (index + 1) % skillList.Length;
            return;
        }
    }

    public void StrictSkillEngine(int[] skills, ref int index)
    {
        if (!Bot.Player.Alive)
        {
            index = 0;
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (skills.Length == 0)
            return;

        int skill = skills[index];

        if (
            skill == blockedStrictSkill
            && (
                (
                    !string.IsNullOrWhiteSpace(blockedStrictSkillSelfAura)
                    && Bot.Self.HasActiveAura(blockedStrictSkillSelfAura)
                )
                || (
                    !string.IsNullOrWhiteSpace(blockedStrictSkillTargetAura)
                    && Bot.Target.GetAura(blockedStrictSkillTargetAura) != null
                )
            )
        )
        {
            index = (index + 1) % skills.Length;
            return;
        }

        if (!Bot.Skills.CanUseSkill(skill))
            return;

        if (!Bot.Skills.UseSkill(skill))
            return;

        index = (index + 1) % skills.Length;
    }

    private void ResetLich()
    {
        lichOpeningComplete = false;
        skillIndex = 0;
        lichPendingSkill = 0;
        lichNextFallbackSkill = 2;
    }

    private bool CanUseLichSkillThree()
    {
        int health = Bot.Player.Health;
        int maxHealth = Bot.Player.MaxHealth;
        return maxHealth > 0
            && (double)health / maxHealth * 100 > 80
            && !Bot.Self.HasActiveAura("Necrotic Edge");
    }

    private void LichOptimizedSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            ResetLich();
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        int[] skills = GetSkillList();
        if (skills.Length == 0)
            return;

        if (!lichOpeningComplete)
        {
            bool finalOpeningSkill = skillIndex == skills.Length - 1;
            StrictSkillEngine(skills, ref skillIndex);
            if (finalOpeningSkill && skillIndex == 0)
                lichOpeningComplete = true;
            return;
        }

        if (lichPendingSkill == 0)
        {
            if (!Bot.Skills.CanUseSkill(4))
                return;

            int nextSkill = CanUseLichSkillThree() ? 3 : lichNextFallbackSkill;
            if (Bot.Skills.UseSkill(4))
                lichPendingSkill = nextSkill;
            return;
        }

        if (lichPendingSkill == 3 && !CanUseLichSkillThree())
            lichPendingSkill = lichNextFallbackSkill;

        if (!Bot.Skills.CanUseSkill(lichPendingSkill))
            return;

        if (!Bot.Skills.UseSkill(lichPendingSkill))
            return;

        if (lichPendingSkill != 3)
            lichNextFallbackSkill = lichPendingSkill == 2 ? 1 : 2;
        lichPendingSkill = 0;
    }

    private void ResetSSOT()
    {
        ssotOpeningComplete = false;
        skillIndex = 0;
    }

    private void SSOTSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            ResetSSOT();
            return;
        }

        if (ssotOpeningComplete)
        {
            StrictSkillEngine(SSOTLoopSkills, ref skillIndex);
            return;
        }

        if (skillList.Length == 0)
            return;

        bool finalOpeningSkill = skillIndex == skillList.Length - 1;
        StrictSkillEngine(skillList, ref skillIndex);

        if (finalOpeningSkill && skillIndex == 0)
            ssotOpeningComplete = true;
    }

    private void ResetArchivist()
    {
        archivistOpeningComplete = false;
        skillIndex = 0;
    }

    private void ArchivistSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            ResetArchivist();
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (archivistOpeningComplete)
        {
            // Repeat the final full spell only at a spell boundary while Rewrite Time is unavailable.
            if (
                skillIndex == ArchivistLoopSkills.Length - 1
                && !Bot.Skills.CanUseSkill(4)
            )
            {
                if (!Bot.Skills.CanUseSkill(0))
                    return;

                skillIndex = ArchivistLoopSkills.Length - 4;
            }

            StrictSkillEngine(ArchivistLoopSkills, ref skillIndex);
            return;
        }

        if (skillList.Length == 0)
            return;

        bool finalOpeningSkill = skillIndex == skillList.Length - 1;
        StrictSkillEngine(skillList, ref skillIndex);

        if (finalOpeningSkill && skillIndex == 0)
            archivistOpeningComplete = true;
    }

    private void ResetDracoKnight()
    {
        dracoKnightOpeningComplete = false;
        skillIndex = 0;
    }

    private void DracoKnightSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            ResetDracoKnight();
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (dracoKnightOpeningComplete)
        {
            StrictSkillEngine(DracoKnightLoopSkills, ref skillIndex);
            return;
        }

        if (skillList.Length == 0)
            return;

        bool finalOpeningSkill = skillIndex == skillList.Length - 1;
        StrictSkillEngine(skillList, ref skillIndex);

        if (finalOpeningSkill && skillIndex == 0)
            dracoKnightOpeningComplete = true;
    }

    private void ResetMartialArtist()
    {
        martialArtistOpeningComplete = false;
        skillIndex = 0;
    }

    private bool HasMartialArtistMana(int skill)
    {
        try
        {
            JObject? action = Bot.Flash.GetGameObject<JObject>(
                $"world.actions.active[{skill}]"
            );
            JObject? player = Bot.Flash.GetGameObject<JObject>("world.myAvatar.dataLeaf");
            JToken? costToken = action?["mp"];
            JToken? manaToken = player?["intMP"];
            JToken? modifierToken = player?["sta"]?["$cmc"];
            if (
                costToken?.Type is not (JTokenType.Integer or JTokenType.Float)
                || manaToken?.Type is not (JTokenType.Integer or JTokenType.Float)
                || modifierToken?.Type is not (JTokenType.Integer or JTokenType.Float)
            )
                return false;

            double cost = (double)costToken!;
            double mana = (double)manaToken!;
            double modifier = (double)modifierToken!;
            // AS3 Math.round resolves half ties toward positive infinity.
            double requiredMana = Math.Floor(cost * modifier + 0.5);
            return double.IsFinite(cost)
                && double.IsFinite(mana)
                && double.IsFinite(modifier)
                && double.IsFinite(requiredMana)
                && mana >= requiredMana;
        }
        catch
        {
            return false;
        }
    }

    private void MartialArtistSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            ResetMartialArtist();
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (martialArtistOpeningComplete)
        {
            if (skillIndex == 0 && !Bot.Skills.CanUseSkill(4))
            {
                if (Bot.Skills.CanUseSkill(2) && HasMartialArtistMana(2))
                    Bot.Skills.UseSkill(2);
                return;
            }

            int skill = MartialArtistLoopSkills[skillIndex];
            if (!Bot.Skills.CanUseSkill(skill) || !HasMartialArtistMana(skill))
                return;

            StrictSkillEngine(MartialArtistLoopSkills, ref skillIndex);
            return;
        }

        if (skillList.Length == 0)
            return;

        int openingSkill = skillList[skillIndex];
        if (!Bot.Skills.CanUseSkill(openingSkill) || !HasMartialArtistMana(openingSkill))
            return;

        bool finalOpeningSkill = skillIndex == skillList.Length - 1;
        StrictSkillEngine(skillList, ref skillIndex);

        if (finalOpeningSkill && skillIndex == 0)
            martialArtistOpeningComplete = true;
    }

    private void ChaosShaperSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            skillIndex = 0;
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (skillIndex > 0)
        {
            StrictSkillEngine(ChaosShaperChaosSkills, ref skillIndex);
            return;
        }

        var auras = Bot.Self.Auras;
        if (auras.Any(aura => string.Equals(aura.Name, "Unity", StringComparison.OrdinalIgnoreCase)))
            StrictSkillEngine(ChaosShaperUnitySkills, ref skillIndex);
        else if (auras.Any(aura => string.Equals(aura.Name, "Chaos", StringComparison.OrdinalIgnoreCase)))
            StrictSkillEngine(ChaosShaperChaosSkills, ref skillIndex);
        else
            StrictSkillEngine(skillList, ref skillIndex);
    }

    public void KingsEchoSkillEngine(bool useSurvivalSkill)
    {
        if (!Bot.Player.Alive)
        {
            skillIndex = 0;
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        float residualEnergy = Bot.Self.GetAura("Residual Energy")?.Value ?? 0;

        if (
            (residualEnergy >= 24 || Bot.Player.Mana < kingsEchoManaThreshold)
            && Bot.Skills.CanUseSkill(4)
            && Bot.Skills.UseSkill(4)
        )
            return;

        double healthPercentage =
            Bot.Player.MaxHealth > 0
                ? (double)Bot.Player.Health / Bot.Player.MaxHealth * 100
                : 0;
        double manaPercentage =
            Bot.Player.MaxMana > 0 ? (double)Bot.Player.Mana / Bot.Player.MaxMana * 100 : 0;

        if (
            useSurvivalSkill
            && healthPercentage < 50
            && manaPercentage > 24
            && Bot.Skills.CanUseSkill(3)
            && Bot.Skills.UseSkill(3)
        )
            return;

        CustomSkillEngine();
    }

    private void ArcanaInvokerSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            skillIndex = 0;
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        var worldAura = Bot.Self.GetAura(ArcanaInvokerWorldAura);
        if (worldAura != null)
        {
            if (worldAura.RemainingTime > 1)
                DirectSkillEngine();

            else
            {
                skillIndex = 0;
                if (Bot.Skills.CanUseSkill(1))
                    Bot.Skills.UseSkill(1);
            }

            return;
        }

        if (
            Bot.Self.HasActiveAura(ArcanaInvokerFoolAura)
            && !Bot.Self.HasActiveAura(ArcanaInvokerJudgementAura)
        )
        {
            DirectSkillEngine();
            return;
        }

        skillIndex = 0;
        if (Bot.Skills.CanUseSkill(1))
            Bot.Skills.UseSkill(1);
    }

    private void ShamanSkillEngine()
    {
        if (!Bot.Player.Alive)
        {
            skillIndex = 0;
            return;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        var elementalEmbrace = Bot.Target.GetAura(ShamanElementalEmbraceAura);
        if (
            (elementalEmbrace == null || elementalEmbrace.RemainingTime <= 30)
            && Bot.Skills.CanUseSkill(4)
            && Bot.Skills.UseSkill(4)
        )
            return;

        if (
            Volatile.Read(ref shamanSkillThreeEnabled)
            && Bot.Player.Mana > 70
            && Bot.Skills.CanUseSkill(3)
            && Bot.Skills.UseSkill(3)
        )
            return;

        CustomSkillEngine();
    }

    private void CSSNormalMode()
    {
        if (!Bot.Player.Alive)
        {
            ResetCSSNormalMode();
            return;
        }

        if (cssNormalInitialManaCheck)
        {
            if (Bot.Player.Mana < 100)
            {
                if (Bot.Skills.UseSkill(1))
                    cssNormalInitialManaCheck = false;
                return;
            }

            cssNormalInitialManaCheck = false;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (cssNormalNeedsRegeneration)
        {
            if (Bot.Skills.UseSkill(1))
                cssNormalNeedsRegeneration = false;
            return;
        }

        if (
            Bot.Player.Mana < 5
            || Bot.Self.HasActiveAura(ChronoShadowHunterRoundsEmptyAura)
        )
        {
            if (Bot.Skills.UseSkill(4))
                cssNormalNeedsRegeneration = true;
            return;
        }

        Bot.Skills.UseSkill(3);
    }

    private void ResetCSSNormalMode()
    {
        cssNormalInitialManaCheck = true;
        cssNormalNeedsRegeneration = false;
    }

    private void CSSGunslingerMode()
    {
        if (!Bot.Player.Alive)
        {
            ResetCSSGunslingerMode();
            return;
        }

        if (cssGunslingerInitialManaCheck)
        {
            if (Bot.Player.Mana < 100)
            {
                if (Bot.Skills.UseSkill(1))
                    cssGunslingerInitialManaCheck = false;
                return;
            }

            cssGunslingerInitialManaCheck = false;
        }

        if (!Bot.Player.HasTarget || Bot.Player.Target?.HP <= 0)
            return;

        if (cssGunslingerNeedsRegeneration)
        {
            if (Bot.Skills.UseSkill(1))
                cssGunslingerNeedsRegeneration = false;
            return;
        }

        if (cssGunslingerWaitingForStance)
        {
            if (!Bot.Self.HasActiveAura(ChronoShadowHunterGunslingerAura))
                return;

            cssGunslingerWaitingForStance = false;
            cssGunslingerFiring = true;
        }

        if (cssGunslingerFiring)
        {
            if (Bot.Player.Mana < 10)
            {
                if (Bot.Skills.UseSkill(4))
                {
                    cssGunslingerFiring = false;
                    cssGunslingerNeedsRegeneration = true;
                }
                return;
            }

            Bot.Skills.UseSkill(0);
            return;
        }

        if (
            Bot.Player.Mana < 5
            || Bot.Self.HasActiveAura(ChronoShadowHunterRoundsEmptyAura)
        )
        {
            if (Bot.Skills.UseSkill(1))
                cssGunslingerWaitingForStance = true;
            return;
        }

        Bot.Skills.UseSkill(3);
    }

    private void ResetCSSGunslingerMode()
    {
        cssGunslingerInitialManaCheck = true;
        cssGunslingerWaitingForStance = false;
        cssGunslingerFiring = false;
        cssGunslingerNeedsRegeneration = false;
    }

    private bool IsTaunterRole() => isTaunter;

    private int[] GetSkillList() => skillList;

    public int GetMonsterHP(int mapId)
    {
        var monsters = Bot.Monsters?.MapMonsters;
        if (mapId <= 0 || monsters == null)
            return 0;

        foreach (var monster in monsters)
        {
            if (monster != null && monster.MapID == mapId)
                return monster.HP;
        }

        return 0;
    }

    public bool IsMonsterAlive(int mapId) => GetMonsterHP(mapId) > 0;

    public void MaintainTarget(int mapId)
    {
        if (!Bot.Player.Alive || mapId <= 0 || !IsMonsterAlive(mapId))
            return;

        var target = Bot.Player.Target;
        if (
            !Bot.Player.HasTarget
            || target?.MapID != mapId
            || target?.HP <= 0
        )
            Bot.Combat.Attack(mapId);
    }

    public void GenericPrebuff()
    {
        if (
            string.Equals(
                Bot.Player.CurrentClass?.Name,
                "Guardian",
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            Bot.Sleep(2250);
            return;
        }

        Bot.Skills.UseSkill(3);
        Bot.Sleep(750);
        Bot.Skills.UseSkill(2);
        Bot.Sleep(750);
        Bot.Skills.UseSkill(1);
        Bot.Sleep(750);
    }

    public string GetDivineElixir(
        ClassPreset preset,
        string roleName,
        string logPrefix
    )
    {
        const string divineElixir = "Divine Elixir";
        const string unstableDivineElixir = "Unstable Divine Elixir";

        if (!Bot.Inventory.Contains(unstableDivineElixir))
        {
            if (!Bot.Bank.Loaded)
            {
                if (Bot.Flash.GetGameObject("ui.mcPopup.currentLabel") != "\"Bank\"")
                    Bot.Bank.Open();

                Bot.Bank.Load(waitForLoad: false);
                Bot.Wait.ForBankLoad(20);
            }

            if (Bot.Bank.Contains(unstableDivineElixir))
            {
                if (MoveBankItemToInventory(unstableDivineElixir))
                    Core.Logger(
                        $"{unstableDivineElixir} moved from bank.",
                        "GetDivineElixir"
                    );
                else
                    Core.Logger(
                        ExplainFailure($"{unstableDivineElixir} could not be moved from bank."),
                        "GetDivineElixir"
                    );
            }
        }

        if (Bot.Inventory.Contains(unstableDivineElixir))
        {
            Core.Logger(
                $"{unstableDivineElixir} already available.",
                "GetDivineElixir"
            );
            return unstableDivineElixir;
        }

        if (
            Bot.Inventory.Contains(divineElixir)
            || Bot.Bank.Contains(divineElixir)
        )
            return divineElixir;

        ItemBase? divineElixirItem = Core.EnsureLoad(1854)?.Rewards.FirstOrDefault(item =>
            item.Name.Equals(divineElixir, StringComparison.OrdinalIgnoreCase)
        );
        if (!Core.HasSpaceFor(divineElixirItem, 10))
        {
            Core.Logger(
                $"{divineElixir} skipped because no free inventory slot is available.",
                "GetDivineElixir"
            );
            return divineElixir;
        }

        bool dropGrabberWasEnabled = Bot.Drops.Enabled;

        try
        {
            if (!dropGrabberWasEnabled)
                Bot.Drops.Start();

            StartSkillEngine(
                preset.Skills,
                roleName,
                taunter: false,
                logPrefix,
                preset.SkillMode
            );

            Core.KillMonster(
                "poisonforest",
                "r15",
                "Left",
                41,
                divineElixir,
                10,
                isTemp: false
            );
        }
        finally
        {
            StopSkillEngine();

            if (!dropGrabberWasEnabled)
                Bot.Drops.Stop();
        }

        return divineElixir;
    }

    public void PreparePotions(
        string tonicName,
        string elixirName,
        string? potionName = null
    )
    {
        PreparePotion(tonicName, PotionCategory.Tonic);
        PreparePotion(elixirName, PotionCategory.Elixir);

        if (!string.IsNullOrWhiteSpace(potionName))
            PreparePotion(potionName, PotionCategory.CombatPotion);
    }

    public void UsePotions(
        string tonicName,
        string elixirName,
        string? potionName = null
    )
    {
        UsePotion(tonicName, PotionCategory.Tonic);
        UsePotion(elixirName, PotionCategory.Elixir);

        if (!string.IsNullOrWhiteSpace(potionName))
            UsePotion(potionName, PotionCategory.CombatPotion);
    }

    public bool MaintainPotion(string potionName)
    {
        if (
            !Bot.Player.Alive
            || !IsSupportedPotion(potionName, PotionCategory.CombatPotion)
            || !Bot.Inventory.IsEquipped(potionName)
            || !Bot.Skills.CanUseSkill(5)
        )
            return false;

        var aura = Bot.Self.GetAura(GetPotionAuraName(potionName));
        if (
            aura != null
            && aura.ExpiresAt - DateTimeOffset.Now > TimeSpan.FromSeconds(5)
        )
            return false;

        return Bot.Skills.UseSkill(5);
    }

    public void EquipScroll(string scrollName)
    {
        if (Bot.ShouldExit)
            return;

        if (string.IsNullOrWhiteSpace(scrollName))
        {
            Core.Logger(
                "Scroll equipping skipped because no scroll was specified.",
                "EquipScroll"
            );
            return;
        }

        bool required = string.Equals(
            scrollName,
            EnrageScroll,
            StringComparison.OrdinalIgnoreCase
        );

        try
        {
            if (!Bot.Inventory.Contains(scrollName))
            {
                Core.Logger(
                    $"{scrollName} is not in inventory.",
                    "EquipScroll",
                    messageBox: required,
                    stopBot: required
                );
                return;
            }

            if (Bot.Inventory.IsEquipped(scrollName))
            {
                Core.Logger($"{scrollName} already equipped.", "EquipScroll");
                return;
            }

            Bot.Inventory.EquipUsableItem(scrollName);
            Bot.Wait.ForItemEquip(scrollName);

            if (!Bot.Inventory.IsEquipped(scrollName))
            {
                Core.Logger(
                    ExplainFailure($"{scrollName} could not be equipped.", includeCombat: true),
                    "EquipScroll",
                    messageBox: required,
                    stopBot: required
                );
                return;
            }

            Bot.Sleep(2000);
            Core.Logger($"{scrollName} equipped.", "EquipScroll");
        }
        catch (Exception ex)
        {
            Bot.Log($"CoreLoneWolf scroll equip failed for {scrollName}: {ex}");
            Core.Logger(
                ExplainFailure($"{scrollName} could not be equipped.", includeCombat: true),
                "EquipScroll",
                messageBox: required,
                stopBot: required
            );
        }
    }

    private void PreparePotion(string itemName, PotionCategory category)
    {
        if (Bot.ShouldExit)
            return;

        if (!IsSupportedPotion(itemName, category))
        {
            Core.Logger(
                $"{itemName} is not supported as a {GetPotionCategoryName(category)}.",
                "PreparePotions"
            );
            return;
        }

        try
        {
            if (Bot.Inventory.Contains(itemName))
            {
                Core.Logger($"{itemName} already available.", "PreparePotions");
                return;
            }

            if (Bot.Bank.Contains(itemName))
            {
                if (!MoveBankItemToInventory(itemName))
                    Core.Logger(ExplainFailure($"{itemName} could not be moved from bank."), "PreparePotions");
                else
                    Core.Logger($"{itemName} moved from bank.", "PreparePotions");
                return;
            }

            if (
                !TryGetPotionRecipe(
                    itemName,
                    out string voucherName,
                    out int voucherQuantity,
                    out int voucherCost,
                    out int potionQuantity,
                    out string? factionName,
                    out int factionRank
                )
            )
            {
                Core.Logger(
                    $"{itemName} skipped because no purchase recipe is configured.",
                    "PreparePotions"
                );
                return;
            }

            if (
                factionName != null
                && !Bot.Reputation.HasRank(factionName, factionRank)
            )
            {
                Core.Logger(
                    $"{itemName} skipped because {factionName} rank {factionRank} is required.",
                    "PreparePotions"
                );
                return;
            }

            if (Bot.Bank.Contains(voucherName) && !MoveBankItemToInventory(voucherName))
            {
                Core.Logger(
                    ExplainFailure($"{itemName} skipped because {voucherName} could not be moved from bank."),
                    "PreparePotions"
                );
                return;
            }

            int missingVouchers = Math.Max(
                0,
                voucherQuantity - Bot.Inventory.GetQuantity(voucherName)
            );
            int requiredGold = missingVouchers * voucherCost;

            if (Bot.Player.Gold < requiredGold)
            {
                Core.Logger(
                    $"{itemName} skipped because {requiredGold} gold is required.",
                    "PreparePotions"
                );
                return;
            }

            if (missingVouchers > 0)
            {
                if (!HasPurchaseSpace(PotionShopMap, PotionShopId, voucherName, voucherQuantity))
                {
                    Core.Logger(
                        $"{itemName} skipped because no free inventory slot is available.",
                        "PreparePotions"
                    );
                    return;
                }

                Core.BuyItem(
                    PotionShopMap,
                    PotionShopId,
                    voucherName,
                    voucherQuantity
                );

                if (Bot.Inventory.GetQuantity(voucherName) < voucherQuantity)
                {
                    Core.Logger(
                        ExplainFailure($"{itemName} skipped because the required vouchers could not be obtained."),
                        "PreparePotions"
                    );
                    return;
                }
            }

            if (!HasPurchaseSpace(PotionShopMap, PotionShopId, itemName, potionQuantity))
            {
                Core.Logger(
                    $"{itemName} skipped because no free inventory slot is available.",
                    "PreparePotions"
                );
                return;
            }

            Core.BuyItem(
                PotionShopMap,
                PotionShopId,
                itemName,
                potionQuantity
            );

            if (!Bot.Inventory.Contains(itemName))
            {
                Core.Logger(ExplainFailure($"{itemName} could not be purchased."), "PreparePotions");
                return;
            }

            Core.Logger($"{itemName} purchased.", "PreparePotions");
        }
        catch (Exception ex)
        {
            Bot.Log($"CoreLoneWolf potion preparation failed for {itemName}: {ex}");
            Core.Logger(ExplainFailure($"{itemName} preparation failed."), "PreparePotions");
        }
    }

    private void UsePotion(string itemName, PotionCategory category)
    {
        if (Bot.ShouldExit)
            return;

        if (!IsSupportedPotion(itemName, category))
        {
            Core.Logger(
                $"{itemName} is not supported as a {GetPotionCategoryName(category)}.",
                "UsePotions"
            );
            return;
        }

        try
        {
            string auraName = GetPotionAuraName(itemName);
            bool auraActive = Bot.Self.HasActiveAura(auraName);

            if (auraActive && category != PotionCategory.CombatPotion)
            {
                Core.Logger($"{itemName} already active.", "UsePotions");
                return;
            }

            if (!Bot.Inventory.Contains(itemName))
            {
                Core.Logger(
                    $"{itemName} skipped because it is not in inventory.",
                    "UsePotions"
                );
                return;
            }

            if (!EquipPotion(itemName))
                return;

            Bot.Sleep(PotionSuccessDelay);

            if (auraActive)
            {
                Core.Logger(
                    $"{itemName} already active and equipped.",
                    "UsePotions"
                );
                return;
            }

            Bot.Skills.UseSkill(5);
            Bot.Sleep(PotionAuraCheckDelay);

            if (!Bot.Self.HasActiveAura(auraName))
            {
                Core.Logger(
                    ExplainFailure($"{itemName} was not verified after use.", includeCombat: true),
                    "UsePotions"
                );
                return;
            }

            Core.Logger($"{itemName} applied.", "UsePotions");
            Bot.Sleep(PotionSuccessDelay);
        }
        catch (Exception ex)
        {
            Bot.Log($"CoreLoneWolf potion use failed for {itemName}: {ex}");
            Core.Logger(ExplainFailure($"{itemName} use failed.", includeCombat: true), "UsePotions");
        }
    }

    private bool EquipPotion(string itemName)
    {
        if (Bot.Inventory.IsEquipped(itemName))
            return true;

        Bot.Inventory.EquipUsableItem(itemName);
        Bot.Wait.ForItemEquip(itemName);

        if (Bot.Inventory.IsEquipped(itemName))
            return true;

        Core.Logger(ExplainFailure($"{itemName} could not be equipped.", includeCombat: true), "UsePotions");
        return false;
    }

    private bool MoveBankItemToInventory(string itemName)
    {
        if (!Bot.Bank.Contains(itemName))
            return false;

        if (!Core.HasSpaceFor(Bot.Bank.GetItem(itemName)))
            return false;

        int inventoryQuantity = Bot.Inventory.GetQuantity(itemName);
        Bot.Bank.EnsureToInventory(itemName);
        Bot.Wait.ForTrue(
            () => Bot.Inventory.GetQuantity(itemName) > inventoryQuantity,
            14
        );
        return Bot.Inventory.GetQuantity(itemName) > inventoryQuantity;
    }

    private bool HasPurchaseSpace(
        string map,
        int shopId,
        string itemName,
        int quantity,
        int shopItemId = 0,
        int index = 0
    )
    {
        List<ShopItem> items = Core.GetShopItems(map, shopId);
        ShopItem? item = Core.parseShopItem(items, shopId, itemName, shopItemId);
        if (item == null)
            return false;

        // Match Core.BuyItem's final ItemID/index selection and purchase quantity.
        List<ShopItem> matches = items.Where(candidate => candidate.ID == item.ID).ToList();
        item = matches.Count > index ? matches[index] : matches.FirstOrDefault();
        return item != null && Core.HasSpaceFor(item, Core._CalcBuyQuantity(item, quantity));
    }

    private static bool IsSupportedPotion(
        string itemName,
        PotionCategory category
    ) =>
        category switch
        {
            PotionCategory.Tonic =>
                itemName is "Might Tonic" or "Sage Tonic" or "Fate Tonic" or "Body Tonic",
            PotionCategory.Elixir =>
                itemName
                    is "Potent Battle Elixir"
                    or "Potent Malevolence Elixir"
                    or "Potent Destruction Elixir"
                    or "Potent Revitalize Elixir"
                    or "Divine Elixir"
                    or "Unstable Divine Elixir",
            PotionCategory.CombatPotion =>
                itemName is "Potent Honor Potion" or "Felicitous Philtre",
            _ => false,
        };

    private static string GetPotionCategoryName(PotionCategory category) =>
        category switch
        {
            PotionCategory.Tonic => "tonic",
            PotionCategory.Elixir => "elixir",
            PotionCategory.CombatPotion => "combat potion",
            _ => "potion",
        };

    private static string GetPotionAuraName(string itemName) =>
        itemName switch
        {
            "Sage Tonic" => "Sage",
            "Might Tonic" => "Might",
            "Fate Tonic" => "Fate",
            "Body Tonic" => "Body",
            "Potent Honor Potion" => "Potent Honor Malice",
            "Felicitous Philtre" => "Felicitous Philtre",
            _ => itemName,
        };

    private static bool TryGetPotionRecipe(
        string itemName,
        out string voucherName,
        out int voucherQuantity,
        out int voucherCost,
        out int potionQuantity,
        out string? factionName,
        out int factionRank
    )
    {
        voucherName = "Gold Voucher 500k";
        voucherQuantity = 0;
        voucherCost = 500_000;
        potionQuantity = 0;
        factionName = null;
        factionRank = 0;

        switch (itemName)
        {
            case "Sage Tonic":
            case "Might Tonic":
            case "Body Tonic":
                voucherQuantity = 2;
                potionQuantity = 10;
                factionName = "Alchemy";
                factionRank = 8;
                return true;

            case "Fate Tonic":
                voucherQuantity = 4;
                potionQuantity = 10;
                factionName = "Alchemy";
                factionRank = 8;
                return true;

            case "Potent Battle Elixir":
            case "Potent Malevolence Elixir":
                voucherQuantity = 4;
                potionQuantity = 8;
                return true;

            case "Potent Destruction Elixir":
            case "Potent Revitalize Elixir":
                voucherQuantity = 2;
                potionQuantity = 8;
                return true;

            case "Potent Honor Potion":
                voucherQuantity = 1;
                potionQuantity = 5;
                factionName = "Good";
                factionRank = 10;
                return true;

            case "Felicitous Philtre":
                voucherName = "Gold Voucher 100k";
                voucherQuantity = 2;
                voucherCost = 100_000;
                potionQuantity = 25;
                return true;

            default:
                return false;
        }
    }

    public void PrepareScrolls(string scrollName)
    {
        if (Bot.ShouldExit)
            return;

        if (string.IsNullOrWhiteSpace(scrollName))
        {
            Core.Logger(
                "Scroll preparation skipped because no scroll was specified.",
                "PrepareScrolls"
            );
            return;
        }

        if (
            string.Equals(scrollName, DecayScroll, StringComparison.OrdinalIgnoreCase)
            || string.Equals(scrollName, MystifyScroll, StringComparison.OrdinalIgnoreCase)
        )
        {
            PrepareOptionalScroll(
                string.Equals(scrollName, DecayScroll, StringComparison.OrdinalIgnoreCase)
                    ? DecayScroll
                    : MystifyScroll
            );
            return;
        }

        if (!string.Equals(scrollName, EnrageScroll, StringComparison.OrdinalIgnoreCase))
        {
            Core.Logger(
                $"{scrollName} preparation skipped because it is not supported.",
                "PrepareScrolls"
            );
            return;
        }

        scrollName = EnrageScroll;

        try
        {
            if (!Bot.Reputation.HasRank("SpellCrafting", 5))
            {
                ScrollPreparationFailed(
                    scrollName,
                    "SpellCrafting rank 5 is required"
                );
                return;
            }

            if (Bot.Inventory.GetQuantity(scrollName) >= EnrageThreshold)
            {
                Core.Logger($"{scrollName} already available.", "PrepareScrolls");
                return;
            }

            if (!Bot.Bank.Loaded)
            {
                if (Bot.Flash.GetGameObject("ui.mcPopup.currentLabel") != "\"Bank\"")
                    Bot.Bank.Open();

                Bot.Bank.Load(waitForLoad: false);
                Bot.Wait.ForBankLoad(20);
            }

            bool scrollWasBanked = Bot.Bank.Contains(scrollName);
            if (
                scrollWasBanked
                && !MoveBankedScrollItem(
                    scrollName,
                    scrollName,
                    EnrageThreshold
                )
            )
                return;

            if (Bot.Inventory.GetQuantity(scrollName) >= EnrageThreshold)
            {
                Core.Logger($"{scrollName} moved from bank.", "PrepareScrolls");
                return;
            }

            bool useGold = Bot.Player.Gold >= 1_000_000;
            bool prepared = useGold
                ? PrepareEnrageWithGold()
                : PrepareEnrageByFarming();

            if (!prepared || Bot.ShouldExit)
                return;

            Core.Logger(
                $"{scrollName} prepared {(useGold ? "with gold" : "by farming")}.",
                "PrepareScrolls"
            );
        }
        catch (Exception ex)
        {
            Bot.Log($"CoreLoneWolf scroll preparation failed for {scrollName}: {ex}");
            ScrollPreparationFailed(scrollName, ExplainFailure("an unexpected error occurred.").TrimEnd('.'));
        }
    }

    private bool PrepareEnrageWithGold()
    {
        const string voucher = "Gold Voucher 500k";
        const string quill = "Arcane Quill";
        const string ink = "Zealous Ink";

        int requiredTurnIns =
            (EnrageMaxStack - Bot.Inventory.GetQuantity(EnrageScroll))
            / EnrageRewardQuantity;

        Core.Join(SpellcraftMap);

        if (Bot.ShouldExit)
            return false;

        if (
            !MoveBankedScrollItem(EnrageScroll, voucher, 2)
            || !MoveBankedScrollItem(EnrageScroll, quill, 10)
            || !MoveBankedScrollItem(EnrageScroll, ink, requiredTurnIns)
        )
            return false;

        if (
            !PrepareGoldScrollMaterial(voucher, 2)
            || !PrepareGoldScrollMaterial(
                quill,
                10,
                ArcaneQuillShopItemId,
                index: 1
            )
            || !PrepareGoldScrollMaterial(ink, requiredTurnIns)
        )
            return false;

        if (!CompleteEnrageQuest(requiredTurnIns))
            return false;

        return !Bot.ShouldExit
            && Bot.Inventory.GetQuantity(EnrageScroll) >= EnrageThreshold;
    }

    private bool PrepareEnrageByFarming()
    {
        const string parchment = "Mystic Parchment";
        const string ink = "Zealous Ink";

        Core.Join(SpellcraftMap);

        if (Bot.ShouldExit || !MoveBankedScrollItem(EnrageScroll, ink, 1))
            return false;

        if (Bot.Inventory.GetQuantity(ink) < 1)
        {
            if (!MoveBankedScrollItem(EnrageScroll, parchment, 2))
                return false;

            if (Bot.Inventory.GetQuantity(parchment) < 2)
            {
                ItemBase? parchmentItem = Core.EnsureLoad(2260)?.Rewards.FirstOrDefault(item =>
                    item.Name.Equals(parchment, StringComparison.OrdinalIgnoreCase)
                );
                if (!EnsureScrollOutputSpace(EnrageScroll, parchmentItem, 2))
                    return false;

                Core.AddDrop(parchment);
                Core.Join("underworld");
                Core.Jump("r2", "Up");
                Bot.Kill.ForItem("*", parchment, 2, false);

                if (Bot.ShouldExit)
                    return false;

                if (Bot.Inventory.GetQuantity(parchment) < 2)
                    return ScrollPreparationFailed(
                        EnrageScroll,
                        ExplainFailure($"2 {parchment} could not be obtained.").TrimEnd('.')
                    );
            }

            Core.Join(SpellcraftMap);

            if (!EnsureScrollPurchaseSpace(EnrageScroll, ink, SpellInkShopId, 5))
                return false;

            Core.BuyItem(SpellcraftMap, SpellInkShopId, ink, 5);

            if (Bot.ShouldExit)
                return false;

            if (Bot.Inventory.GetQuantity(ink) < 5)
                return ScrollPreparationFailed(
                    EnrageScroll,
                    ExplainFailure($"{ink} could not be crafted.").TrimEnd('.')
                );
        }

        return CompleteEnrageQuest(1);
    }

    private bool PrepareGoldScrollMaterial(
        string itemName,
        int quantity,
        int shopItemID = 0,
        int index = 0
    )
    {
        if (Bot.Inventory.GetQuantity(itemName) >= quantity)
            return true;

        if (!EnsureScrollPurchaseSpace(
            EnrageScroll,
            itemName,
            ArcaneQuillShopId,
            quantity,
            shopItemID,
            index
        ))
            return false;

        Core.BuyItem(
            SpellcraftMap,
            ArcaneQuillShopId,
            itemName,
            quantity,
            shopItemID: shopItemID,
            index: index
        );

        if (Bot.ShouldExit)
            return false;

        if (Bot.Inventory.GetQuantity(itemName) < quantity)
            return ScrollPreparationFailed(
                EnrageScroll,
                ExplainFailure($"{itemName} could not be obtained.").TrimEnd('.')
            );

        return true;
    }

    private bool CompleteEnrageQuest(int amount)
    {
        const string ink = "Zealous Ink";

        if (Bot.ShouldExit)
            return false;

        ItemBase? reward = Core.EnsureLoad(EnrageQuestId)?.Rewards.FirstOrDefault(item =>
            item.Name.Equals(EnrageScroll, StringComparison.OrdinalIgnoreCase)
        );
        if (!EnsureScrollOutputSpace(EnrageScroll, reward, amount * EnrageRewardQuantity))
            return false;

        int previousQuantity = Bot.Inventory.GetQuantity(EnrageScroll);
        int previousInkQuantity = Bot.Inventory.GetQuantity(ink);
        int expectedQuantity = Math.Min(
            EnrageMaxStack,
            previousQuantity + amount * EnrageRewardQuantity
        );

        if (previousQuantity == 0)
            Core.AddDrop(EnrageScroll);

        if (!PrepareScrollQuestTurnIn(EnrageQuestId))
            return ScrollPreparationFailed(
                EnrageScroll,
                ExplainFailure($"quest {EnrageQuestId} could not be prepared for completion.").TrimEnd('.')
            );

        int completed = Core.EnsureCompleteMulti(EnrageQuestId, amount);

        if (Bot.ShouldExit)
            return false;

        int ConfirmedTurnIns() =>
            Math.Min(
                amount,
                Math.Max(
                    completed,
                    Math.Max(0, previousInkQuantity - Bot.Inventory.GetQuantity(ink))
                )
            );

        bool HasCompletionEvidence() =>
            Bot.Inventory.GetQuantity(EnrageScroll) >= expectedQuantity
            || ConfirmedTurnIns() >= amount;

        if (completed < amount)
        {
            Bot.Wait.ForTrue(HasCompletionEvidence, 3);

            if (HasCompletionEvidence())
                completed = amount;
            else if (amount == 1)
            {
                Core.Logger(
                    $"{EnrageScroll} multi completion was not confirmed. Retrying one turn-in with normal completion.",
                    "PrepareScrolls"
                );

                if (!PrepareScrollQuestTurnIn(EnrageQuestId))
                    return ScrollPreparationFailed(
                        EnrageScroll,
                        ExplainFailure($"quest {EnrageQuestId} could not be prepared for the normal completion fallback.").TrimEnd('.')
                    );

                bool fallbackCompleted = Core.EnsureComplete(EnrageQuestId);
                Bot.Wait.ForTrue(HasCompletionEvidence, 3);

                if (fallbackCompleted || HasCompletionEvidence())
                    completed = amount;
            }
        }

        if (completed < amount && !HasCompletionEvidence())
        {
            int remainingTurnIns = amount - ConfirmedTurnIns();
            Core.Logger(
                $"{EnrageScroll} completion is still unconfirmed. Retrying {remainingTurnIns} remaining turn-in{(remainingTurnIns == 1 ? string.Empty : "s")} after stabilization.",
                "PrepareScrolls"
            );

            if (!PrepareScrollQuestTurnIn(EnrageQuestId))
                return ScrollPreparationFailed(
                    EnrageScroll,
                    ExplainFailure($"quest {EnrageQuestId} could not be prepared for the final completion fallback.").TrimEnd('.')
                );

            int finalCompleted = Core.EnsureCompleteMulti(EnrageQuestId, remainingTurnIns);
            Bot.Wait.ForTrue(HasCompletionEvidence, 3);

            if (finalCompleted >= remainingTurnIns || HasCompletionEvidence())
                completed = amount;
            else
                return ScrollPreparationFailed(
                    EnrageScroll,
                    ExplainFailure($"all bounded completion attempts failed; {ConfirmedTurnIns()} of {amount} requested turn-ins were confirmed.").TrimEnd('.')
                );
        }

        if (completed < amount)
            return ScrollPreparationFailed(
                EnrageScroll,
                ExplainFailure($"the quest completed {completed} of {amount} requested turn-ins.").TrimEnd('.')
            );

        if (previousQuantity == 0)
        {
            Bot.Wait.ForDrop(EnrageScroll, 10);
            Bot.Drops.Pickup(EnrageScroll);
            Bot.Wait.ForPickup(EnrageScroll, 10);
        }

        Bot.Wait.ForTrue(
            () => Bot.Inventory.GetQuantity(EnrageScroll) >= expectedQuantity,
            10
        );

        if (Bot.ShouldExit)
            return false;

        if (Bot.Inventory.GetQuantity(EnrageScroll) < expectedQuantity)
            return ScrollPreparationFailed(
                EnrageScroll,
                ExplainFailure($"the quest produced fewer than {expectedQuantity} total scrolls.").TrimEnd('.')
            );

        return true;
    }

    private bool PrepareScrollQuestTurnIn(int questId)
    {
        if (Bot.ShouldExit || !Core.EnsureAccept(questId))
            return false;

        Bot.Wait.ForTrue(() => Bot.Quests.IsInProgress(questId), 10);
        if (
            Bot.ShouldExit
            || !Bot.Quests.IsInProgress(questId)
            || !Bot.Wait.ForActionCooldown(GameActions.TryQuestComplete)
        )
            return false;

        Bot.Sleep(3_000);
        return !Bot.ShouldExit;
    }

    private void PrepareOptionalScroll(string scrollName)
    {
        int questId = string.Equals(
            scrollName,
            DecayScroll,
            StringComparison.OrdinalIgnoreCase
        )
            ? DecayQuestId
            : MystifyQuestId;
        int requiredRank = questId == DecayQuestId ? 5 : 8;
        int startingQuantity = Bot.Inventory.GetQuantity(scrollName);

        try
        {
            if (startingQuantity >= OptionalScrollThreshold)
            {
                Core.Logger($"{scrollName} already available.", "PrepareScrolls");
                return;
            }

            bool scrollWasBanked = Bot.Bank.Contains(scrollName);
            if (
                scrollWasBanked
                && !MoveBankedScrollItem(
                    scrollName,
                    scrollName,
                    OptionalScrollThreshold
                )
            )
                return;

            if (Bot.Inventory.GetQuantity(scrollName) >= OptionalScrollThreshold)
            {
                Core.Logger($"{scrollName} moved from bank.", "PrepareScrolls");
                return;
            }

            if (!Bot.Reputation.HasRank("SpellCrafting", requiredRank))
            {
                ScrollPreparationFailed(
                    scrollName,
                    $"SpellCrafting rank {requiredRank} is required"
                );
                return;
            }

            bool useGold = Bot.Player.Gold >= 1_000_000;
            if (!useGold && questId == MystifyQuestId)
            {
                ScrollPreparationFailed(
                    scrollName,
                    "the gold route requires at least 1,000,000 gold"
                );
                return;
            }

            Core.Join(SpellcraftMap);
            if (
                Bot.ShouldExit
                || !string.Equals(
                    Bot.Map.Name,
                    SpellcraftMap,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                ScrollPreparationFailed(scrollName, ExplainFailure($"{SpellcraftMap} could not be joined.", includeCombat: true).TrimEnd('.'));
                return;
            }

            Quest? quest = Core.InitializeWithRetries(() => Core.EnsureLoad(questId));
            ItemBase? requirement = quest?.Requirements.FirstOrDefault();
            ItemBase? reward = quest?.Rewards.FirstOrDefault();

            if (
                quest == null
                || requirement == null
                || reward == null
                || requirement.Quantity <= 0
                || reward.Quantity <= 0
                || reward.MaxStack <= 0
                || !string.Equals(
                    reward.Name,
                    scrollName,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                ScrollPreparationFailed(
                    scrollName,
                    ExplainFailure($"quest {questId} did not provide valid recipe data.").TrimEnd('.')
                );
                return;
            }

            int targetQuantity = useGold
                ? reward.MaxStack
                : OptionalScrollThreshold;
            int turnIns = (
                targetQuantity
                - Bot.Inventory.GetQuantity(scrollName)
                + reward.Quantity
                - 1
            ) / reward.Quantity;

            bool prepared = useGold
                ? PrepareOptionalScrollWithGold(
                    scrollName,
                    quest,
                    requirement,
                    reward,
                    turnIns
                )
                : PrepareDecayByFarming(
                    scrollName,
                    quest,
                    requirement,
                    reward,
                    turnIns
                );

            if (!prepared || Bot.ShouldExit)
                return;

            Core.Logger(
                $"{scrollName} prepared {(useGold ? "with gold" : "by farming")} ({startingQuantity} -> {Bot.Inventory.GetQuantity(scrollName)}).",
                "PrepareScrolls"
            );
        }
        catch (Exception ex)
        {
            Bot.Log($"CoreLoneWolf scroll preparation failed for {scrollName}: {ex}");
            ScrollPreparationFailed(scrollName, ExplainFailure("an unexpected error occurred.").TrimEnd('.'));
        }
    }

    private bool PrepareOptionalScrollWithGold(
        string scrollName,
        Quest quest,
        ItemBase requirement,
        ItemBase reward,
        int turnIns
    )
    {
        const string voucher = "Gold Voucher 500k";
        const string quill = "Arcane Quill";
        int requiredInk = turnIns * requirement.Quantity;

        if (
            !MoveBankedScrollItem(scrollName, voucher, 2)
            || !MoveBankedScrollItem(scrollName, quill, 10)
            || !MoveBankedScrollItem(scrollName, requirement.Name, requiredInk)
        )
            return false;

        if (
            !PrepareOptionalGoldScrollMaterial(scrollName, voucher, 2)
            || !PrepareOptionalGoldScrollMaterial(
                scrollName,
                quill,
                10,
                ArcaneQuillShopItemId,
                index: 1
            )
            || !PrepareOptionalGoldScrollMaterial(
                scrollName,
                requirement.Name,
                requiredInk
            )
        )
            return false;

        return CompleteOptionalScrollQuest(
            scrollName,
            quest,
            requirement,
            reward,
            turnIns,
            reward.MaxStack
        );
    }

    private bool PrepareDecayByFarming(
        string scrollName,
        Quest quest,
        ItemBase requirement,
        ItemBase reward,
        int turnIns
    )
    {
        const string parchment = "Mystic Parchment";
        int requiredInk = turnIns * requirement.Quantity;

        if (!MoveBankedScrollItem(scrollName, requirement.Name, requiredInk))
            return false;

        if (Bot.Inventory.GetQuantity(requirement.Name) < requiredInk)
        {
            if (!MoveBankedScrollItem(scrollName, parchment, 2))
                return false;

            if (Bot.Inventory.GetQuantity(parchment) < 2)
            {
                ItemBase? parchmentItem = Core.EnsureLoad(2260)?.Rewards.FirstOrDefault(item =>
                    item.Name.Equals(parchment, StringComparison.OrdinalIgnoreCase)
                );
                if (!EnsureScrollOutputSpace(scrollName, parchmentItem, 2))
                    return false;

                Core.AddDrop(parchment);
                Core.Join("underworld");
                Core.Jump("r2", "Up");
                Bot.Kill.ForItem("*", parchment, 2, false);

                if (Bot.ShouldExit)
                    return false;

                if (Bot.Inventory.GetQuantity(parchment) < 2)
                    return ScrollPreparationFailed(
                        scrollName,
                        ExplainFailure($"2 {parchment} could not be obtained.").TrimEnd('.')
                    );
            }

            Core.Join(SpellcraftMap);
            if (
                Bot.ShouldExit
                || !string.Equals(
                    Bot.Map.Name,
                    SpellcraftMap,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return ScrollPreparationFailed(
                    scrollName,
                    ExplainFailure($"{SpellcraftMap} could not be joined.", includeCombat: true).TrimEnd('.')
                );

            if (!EnsureScrollPurchaseSpace(scrollName, requirement.Name, SpellInkShopId, 5))
                return false;

            Core.BuyItem(SpellcraftMap, SpellInkShopId, requirement.Name, 5);

            if (Bot.ShouldExit)
                return false;

            if (Bot.Inventory.GetQuantity(requirement.Name) < requiredInk)
                return ScrollPreparationFailed(
                    scrollName,
                    ExplainFailure($"{requirement.Name} could not be crafted.").TrimEnd('.')
                );
        }

        return CompleteOptionalScrollQuest(
            scrollName,
            quest,
            requirement,
            reward,
            turnIns,
            OptionalScrollThreshold
        );
    }

    private bool PrepareOptionalGoldScrollMaterial(
        string scrollName,
        string itemName,
        int quantity,
        int shopItemID = 0,
        int index = 0
    )
    {
        if (Bot.Inventory.GetQuantity(itemName) >= quantity)
            return true;

        if (!EnsureScrollPurchaseSpace(
            scrollName,
            itemName,
            ArcaneQuillShopId,
            quantity,
            shopItemID,
            index
        ))
            return false;

        Core.BuyItem(
            SpellcraftMap,
            ArcaneQuillShopId,
            itemName,
            quantity,
            shopItemID: shopItemID,
            index: index
        );

        if (Bot.ShouldExit)
            return false;

        if (Bot.Inventory.GetQuantity(itemName) < quantity)
            return ScrollPreparationFailed(
                scrollName,
                ExplainFailure($"{itemName} could not be obtained.").TrimEnd('.')
            );

        return true;
    }

    private bool CompleteOptionalScrollQuest(
        string scrollName,
        Quest quest,
        ItemBase requirement,
        ItemBase reward,
        int amount,
        int targetQuantity
    )
    {
        if (Bot.ShouldExit || amount <= 0)
            return false;

        Core.Join(SpellcraftMap);
        if (
            Bot.ShouldExit
            || !string.Equals(
                Bot.Map.Name,
                SpellcraftMap,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return ScrollPreparationFailed(
                scrollName,
                ExplainFailure($"{SpellcraftMap} could not be joined.", includeCombat: true).TrimEnd('.')
            );

        if (!EnsureScrollOutputSpace(scrollName, reward, amount * reward.Quantity))
            return false;

        int previousQuantity = Bot.Inventory.GetQuantity(scrollName);
        int previousRequirementQuantity = Bot.Inventory.GetQuantity(requirement.Name);
        int expectedQuantity = Math.Min(
            reward.MaxStack,
            previousQuantity + amount * reward.Quantity
        );

        if (previousQuantity == 0)
            Core.AddDrop(scrollName);

        if (!PrepareScrollQuestTurnIn(quest.ID))
            return ScrollPreparationFailed(
                scrollName,
                ExplainFailure($"quest {quest.ID} could not be prepared for completion.").TrimEnd('.')
            );

        int completed = Core.EnsureCompleteMulti(quest.ID, amount);
        if (Bot.ShouldExit)
            return false;

        int ConfirmedTurnIns() =>
            Math.Min(
                amount,
                Math.Max(
                    completed,
                    Math.Max(
                        0,
                        previousRequirementQuantity
                            - Bot.Inventory.GetQuantity(requirement.Name)
                    ) / Math.Max(1, requirement.Quantity)
                )
            );

        bool HasCompletionEvidence() =>
            Bot.Inventory.GetQuantity(scrollName) >= expectedQuantity
            || ConfirmedTurnIns() >= amount;

        if (completed < amount)
        {
            Bot.Wait.ForTrue(HasCompletionEvidence, 3);

            if (HasCompletionEvidence())
                completed = amount;
            else if (amount == 1)
            {
                Core.Logger(
                    $"{scrollName} multi completion was not confirmed. Retrying one turn-in with normal completion.",
                    "PrepareScrolls"
                );

                if (!PrepareScrollQuestTurnIn(quest.ID))
                    return ScrollPreparationFailed(
                        scrollName,
                        ExplainFailure($"quest {quest.ID} could not be prepared for the normal completion fallback.").TrimEnd('.')
                    );

                bool fallbackCompleted = Core.EnsureComplete(quest.ID);
                Bot.Wait.ForTrue(HasCompletionEvidence, 3);

                if (fallbackCompleted || HasCompletionEvidence())
                    completed = amount;
            }
        }

        if (completed < amount && !HasCompletionEvidence())
        {
            int remainingTurnIns = amount - ConfirmedTurnIns();
            Core.Logger(
                $"{scrollName} completion is still unconfirmed. Retrying {remainingTurnIns} remaining turn-in{(remainingTurnIns == 1 ? string.Empty : "s")} after stabilization.",
                "PrepareScrolls"
            );

            if (!PrepareScrollQuestTurnIn(quest.ID))
                return ScrollPreparationFailed(
                    scrollName,
                    ExplainFailure($"quest {quest.ID} could not be prepared for the final completion fallback.").TrimEnd('.')
                );

            int finalCompleted = Core.EnsureCompleteMulti(quest.ID, remainingTurnIns);
            Bot.Wait.ForTrue(HasCompletionEvidence, 3);

            if (finalCompleted >= remainingTurnIns || HasCompletionEvidence())
                completed = amount;
            else
                return ScrollPreparationFailed(
                    scrollName,
                    ExplainFailure($"all bounded completion attempts failed; {ConfirmedTurnIns()} of {amount} requested turn-ins were confirmed.").TrimEnd('.')
                );
        }

        if (completed < amount)
            return ScrollPreparationFailed(
                scrollName,
                ExplainFailure($"the quest completed {completed} of {amount} requested turn-ins.").TrimEnd('.')
            );

        if (previousQuantity == 0)
        {
            Bot.Wait.ForDrop(scrollName, 10);
            Bot.Drops.Pickup(scrollName);
            Bot.Wait.ForPickup(scrollName, 10);
        }

        Bot.Wait.ForTrue(
            () => Bot.Inventory.GetQuantity(scrollName) >= expectedQuantity,
            10
        );

        if (Bot.ShouldExit)
            return false;

        if (Bot.Inventory.GetQuantity(scrollName) < targetQuantity)
            return ScrollPreparationFailed(
                scrollName,
                ExplainFailure($"the quest produced fewer than {targetQuantity} total scrolls.").TrimEnd('.')
            );

        return true;
    }

    private bool MoveBankedScrollItem(
        string scrollName,
        string itemName,
        int quantity
    )
    {
        if (Bot.Inventory.GetQuantity(itemName) >= quantity)
            return true;

        if (!Bot.Bank.Contains(itemName))
            return true;

        if (!Core.HasSpaceFor(Bot.Bank.GetItem(itemName)))
            return ScrollPreparationFailed(
                scrollName,
                $"no free inventory slot is available for {itemName}"
            );

        if (MoveBankItemToInventory(itemName))
            return true;

        if (Bot.ShouldExit)
            return false;

        return ScrollPreparationFailed(
            scrollName,
            ExplainFailure($"{itemName} could not be moved from bank.").TrimEnd('.')
        );
    }

    private bool EnsureScrollPurchaseSpace(
        string scrollName,
        string itemName,
        int shopId,
        int quantity,
        int shopItemId = 0,
        int index = 0
    )
    {
        if (HasPurchaseSpace(SpellcraftMap, shopId, itemName, quantity, shopItemId, index))
            return true;

        return ScrollPreparationFailed(
            scrollName,
            $"destination inventory space or shop item data is unavailable for {itemName}"
        );
    }

    private bool EnsureScrollOutputSpace(string scrollName, ItemBase? item, int quantity = 1)
    {
        if (Core.HasSpaceFor(item, quantity))
            return true;

        return ScrollPreparationFailed(
            scrollName,
            item == null
                ? "item data for the inventory space check could not be loaded"
                : $"no destination inventory slot is available for {item.Name}"
        );
    }

    private bool ScrollPreparationFailed(string scrollName, string reason)
    {
        bool required = string.Equals(
            scrollName,
            EnrageScroll,
            StringComparison.OrdinalIgnoreCase
        );

        Core.Logger(
            $"{scrollName} preparation failed: {reason}.",
            "PrepareScrolls",
            messageBox: required,
            stopBot: required
        );
        return false;
    }

    public void PrepareEnhancements(
        EnhancementType type,
        CapeSpecial capeSpecial,
        HelmSpecial helmSpecial,
        WeaponSpecial weaponSpecial,
        bool warnForElysiumUnlock = false,
        WeaponSpecial[]? weaponFallbacks = null
    )
    {
        if (Bot.ShouldExit)
            return;

        bool checkEquipped = Bot.Player.Level == 100;
        bool classPrepared = checkEquipped
            && IsEquippedEnhancementPrepared(EnhancementSlot.Class, type);
        bool capePrepared = checkEquipped
            && IsEquippedEnhancementPrepared(
                EnhancementSlot.Cape,
                type,
                capeSpecial: capeSpecial
            );
        bool helmPrepared = checkEquipped
            && IsEquippedEnhancementPrepared(
                EnhancementSlot.Helm,
                type,
                helmSpecial: helmSpecial
            );
        bool weaponPrepared = checkEquipped
            && IsEquippedEnhancementPrepared(
                EnhancementSlot.Weapon,
                type,
                weaponSpecial: weaponSpecial
            );

        if (classPrepared && capePrepared && helmPrepared && weaponPrepared)
        {
            Core.Logger(
                "All enhancements already prepared.",
                "PrepareEnhancements"
            );
            return;
        }

        if (classPrepared)
            LogEnhancementResult(
                EnhancementSlot.Class,
                GetRequestedEnhancementName(
                    EnhancementSlot.Class,
                    type,
                    CapeSpecial.None,
                    HelmSpecial.None,
                    WeaponSpecial.None
                ),
                "already prepared"
            );
        else
            PrepareEnhancementSlot(EnhancementSlot.Class, type);

        if (Bot.ShouldExit)
            return;

        if (capePrepared)
            LogEnhancementResult(
                EnhancementSlot.Cape,
                GetRequestedEnhancementName(
                    EnhancementSlot.Cape,
                    type,
                    capeSpecial,
                    HelmSpecial.None,
                    WeaponSpecial.None
                ),
                "already prepared"
            );
        else
            PrepareEnhancementSlot(
                EnhancementSlot.Cape,
                type,
                capeSpecial: capeSpecial
            );

        if (Bot.ShouldExit)
            return;

        if (helmPrepared)
            LogEnhancementResult(
                EnhancementSlot.Helm,
                GetRequestedEnhancementName(
                    EnhancementSlot.Helm,
                    type,
                    CapeSpecial.None,
                    helmSpecial,
                    WeaponSpecial.None
                ),
                "already prepared"
            );
        else
            PrepareEnhancementSlot(
                EnhancementSlot.Helm,
                type,
                helmSpecial: helmSpecial
            );

        if (Bot.ShouldExit)
            return;

        if (weaponPrepared)
            LogEnhancementResult(
                EnhancementSlot.Weapon,
                GetRequestedEnhancementName(
                    EnhancementSlot.Weapon,
                    type,
                    CapeSpecial.None,
                    HelmSpecial.None,
                    weaponSpecial
                ),
                "already prepared"
            );
        else
            PrepareEnhancementSlot(
                EnhancementSlot.Weapon,
                type,
                weaponSpecial: weaponSpecial,
                warnForElysiumUnlock: warnForElysiumUnlock,
                weaponFallbacks: weaponFallbacks
            );
    }

    private void PrepareEnhancementSlot(
        EnhancementSlot slot,
        EnhancementType type,
        CapeSpecial capeSpecial = CapeSpecial.None,
        HelmSpecial helmSpecial = HelmSpecial.None,
        WeaponSpecial weaponSpecial = WeaponSpecial.None,
        bool warnForElysiumUnlock = false,
        WeaponSpecial[]? weaponFallbacks = null
    )
    {
        if (Bot.ShouldExit)
            return;

        string requestedEnhancement = GetRequestedEnhancementName(
            slot,
            type,
            capeSpecial,
            helmSpecial,
            weaponSpecial
        );

        try
        {
            if (
                !TryGetEnhancementShop(
                    slot,
                    type,
                    capeSpecial,
                    helmSpecial,
                    weaponSpecial,
                    out int shopId,
                    out string enhancementName,
                    out bool forgeShop
                )
            )
            {
                Core.Logger(
                    $"{slot}: requested enhancement is invalid.",
                    "PrepareEnhancements"
                );
                return;
            }

            if (forgeShop)
            {
                Core.Join("forge");
                if (Bot.ShouldExit)
                    return;
            }

            string mapName = Bot.Map?.Name ?? "whitemap";
            ShopItem? enhancement = Core.GetShopItems(mapName, shopId)
                .Where(item =>
                    item.Category == ItemCategory.Enhancement
                    && item.Level <= Bot.Player.Level
                    && (!item.Upgrade || Bot.Player.IsMember)
                    && NormalizeEnhancementName(item.Name).Contains(enhancementName)
                )
                .OrderByDescending(item => item.Level)
                .ThenByDescending(item => item.Upgrade ? 1 : 0)
                .FirstOrDefault();

            if (enhancement == null)
            {
                if (
                    slot == EnhancementSlot.Weapon
                    && !IsEnhancementUnlocked(
                        slot,
                        capeSpecial,
                        helmSpecial,
                        weaponSpecial
                    )
                    && TryPrepareWeaponFallback(
                        type,
                        weaponSpecial,
                        weaponFallbacks,
                        warnForElysiumUnlock
                    )
                )
                    return;

                LogEnhancementResult(
                    slot,
                    requestedEnhancement,
                    ExplainFailure("skipped because no usable enhancement was found.").TrimEnd('.')
                );
                return;
            }

            InventoryItem? candidate = FindEnhancedCandidate(
                slot,
                type,
                capeSpecial,
                helmSpecial,
                weaponSpecial,
                enhancement.Level
            );

            if (candidate != null)
            {
                if (Bot.Inventory.IsEquipped(candidate.ID))
                {
                    LogEnhancementResult(
                        slot,
                        requestedEnhancement,
                        "already prepared"
                    );
                    return;
                }

                InventoryItem? equippedWeapon = slot == EnhancementSlot.Weapon
                    ? GetEquippedEnhancementItem(EnhancementSlot.Weapon)
                    : null;
                bool candidateIsWeaker = equippedWeapon != null
                    && Core.GetBoostFloat(candidate, "dmgAll")
                    < Core.GetBoostFloat(equippedWeapon, "dmgAll");

                if (candidateIsWeaker)
                {
                    LogEnhancementResult(
                        slot,
                        requestedEnhancement,
                        "will be applied to the stronger equipped weapon"
                    );
                }
                else
                {
                    Core.Equip(candidate.ID);
                    if (Bot.Inventory.IsEquipped(candidate.ID))
                    {
                        LogEnhancementResult(
                            slot,
                            requestedEnhancement,
                            "equipped from inventory"
                        );
                        return;
                    }

                    LogEnhancementResult(
                        slot,
                        requestedEnhancement,
                        ExplainFailure($"could not be equipped from inventory. Using the current {GetEnhancementSlotName(slot)}.", includeCombat: true).TrimEnd('.')
                    );
                }
            }

            InventoryItem? equippedItem = GetEquippedEnhancementItem(slot);
            if (equippedItem == null)
            {
                LogEnhancementResult(
                    slot,
                    requestedEnhancement,
                    $"skipped because no {GetEnhancementSlotName(slot)} is equipped"
                );
                return;
            }

            if (
                IsRequestedEnhancement(
                    equippedItem,
                    slot,
                    type,
                    capeSpecial,
                    helmSpecial,
                    weaponSpecial,
                    enhancement.Level
                )
            )
            {
                LogEnhancementResult(
                    slot,
                    requestedEnhancement,
                    "already prepared"
                );
                return;
            }

            if (!IsEnhancementUnlocked(slot, capeSpecial, helmSpecial, weaponSpecial))
            {
                if (
                    slot == EnhancementSlot.Weapon
                    && TryPrepareWeaponFallback(
                        type,
                        weaponSpecial,
                        weaponFallbacks,
                        warnForElysiumUnlock
                    )
                )
                    return;

                if (
                    IsMandatoryEnhancementUnlock(
                        slot,
                        capeSpecial,
                        helmSpecial,
                        weaponSpecial
                    )
                )
                {
                    Core.Logger(
                        $"{slot}: {requestedEnhancement} is not unlocked and is required.",
                        "PrepareEnhancements",
                        messageBox: true,
                        stopBot: true
                    );
                    return;
                }

                if (
                    warnForElysiumUnlock
                    && slot == EnhancementSlot.Weapon
                    && weaponSpecial == WeaponSpecial.Elysium
                )
                {
                    Core.Logger(
                        "Weapon: Elysium is not unlocked on Shaman. Ultra Gramiel may fail.",
                        "PrepareEnhancements",
                        messageBox: true
                    );
                    return;
                }

                LogEnhancementResult(
                    slot,
                    requestedEnhancement,
                    "skipped because it is not unlocked"
                );
                return;
            }

            int roomId = Bot.Map?.RoomID ?? 1;
            Bot.Send.Packet(
                $"%xt%zm%enhanceItemShop%{roomId}%{equippedItem.ID}%{enhancement.ID}%{shopId}%"
            );
            Core.Sleep();

            InventoryItem? updatedItem = Bot.Inventory.Items.FirstOrDefault(item =>
                item.ID == equippedItem.ID && item.Equipped
            );

            if (
                updatedItem == null
                || !IsRequestedEnhancement(
                    updatedItem,
                    slot,
                    type,
                    capeSpecial,
                    helmSpecial,
                    weaponSpecial,
                    enhancement.Level
                )
            )
            {
                LogEnhancementResult(
                    slot,
                    requestedEnhancement,
                    ExplainFailure("was not verified after application.", includeCombat: true).TrimEnd('.')
                );
                return;
            }

            LogEnhancementResult(slot, requestedEnhancement, "applied");
        }
        catch (Exception ex)
        {
            Bot.Log(
                $"CoreLoneWolf enhancement preparation failed for {GetEnhancementSlotName(slot)}: {ex}"
            );
            LogEnhancementResult(slot, requestedEnhancement, ExplainFailure("preparation failed.").TrimEnd('.'));
        }
    }

    private bool TryPrepareWeaponFallback(
        EnhancementType type,
        WeaponSpecial requestedWeapon,
        WeaponSpecial[]? weaponFallbacks,
        bool warnForElysiumUnlock
    )
    {
        if (weaponFallbacks == null || weaponFallbacks.Length == 0)
            return false;

        HashSet<WeaponSpecial> checkedWeapons = new() { requestedWeapon };

        foreach (WeaponSpecial fallback in weaponFallbacks)
        {
            if (
                fallback == WeaponSpecial.None
                || !checkedWeapons.Add(fallback)
                || !IsEnhancementUnlocked(
                    EnhancementSlot.Weapon,
                    CapeSpecial.None,
                    HelmSpecial.None,
                    fallback
                )
                || !TryGetEnhancementShop(
                    EnhancementSlot.Weapon,
                    type,
                    CapeSpecial.None,
                    HelmSpecial.None,
                    fallback,
                    out int shopId,
                    out string enhancementName,
                    out bool forgeShop
                )
            )
                continue;

            if (forgeShop)
            {
                Core.Join("forge");
                if (Bot.ShouldExit)
                    return true;
            }

            string mapName = Bot.Map?.Name ?? "whitemap";
            bool usable = Core.GetShopItems(mapName, shopId).Any(item =>
                item.Category == ItemCategory.Enhancement
                && item.Level <= Bot.Player.Level
                && (!item.Upgrade || Bot.Player.IsMember)
                && NormalizeEnhancementName(item.Name).Contains(enhancementName)
            );

            if (!usable)
                continue;

            string requestedName = GetRequestedEnhancementName(
                EnhancementSlot.Weapon,
                type,
                CapeSpecial.None,
                HelmSpecial.None,
                requestedWeapon
            );
            string fallbackName = GetRequestedEnhancementName(
                EnhancementSlot.Weapon,
                type,
                CapeSpecial.None,
                HelmSpecial.None,
                fallback
            );
            bool isHealthVampFallback = fallback == WeaponSpecial.Health_Vamp;
            string fallbackMessage =
                $"Weapon: {requestedName} is not unlocked. Using {fallbackName}.";

            if (isHealthVampFallback)
            {
                string playerAlias =
                    armyPlayerIndex >= 0
                        ? $"Player {armyPlayerIndex + 1}"
                        : "Current Player";
                string currentClassName =
                    Bot.Player.CurrentClass?.Name ?? "Unknown Class";
                fallbackMessage =
                    $"Weapon: {requestedName} is not unlocked on {playerAlias} ({currentClassName}). Using Health Vamp as fallback. The script may fail";
            }

            Core.Logger(
                fallbackMessage,
                "PrepareEnhancements",
                messageBox: isHealthVampFallback
            );
            PrepareEnhancementSlot(
                EnhancementSlot.Weapon,
                type,
                weaponSpecial: fallback,
                warnForElysiumUnlock: warnForElysiumUnlock,
                weaponFallbacks: Array.Empty<WeaponSpecial>()
            );
            return true;
        }

        return false;
    }

    private static bool IsMandatoryEnhancementUnlock(
        EnhancementSlot slot,
        CapeSpecial capeSpecial,
        HelmSpecial helmSpecial,
        WeaponSpecial weaponSpecial
    ) =>
        slot switch
        {
            EnhancementSlot.Cape =>
                capeSpecial == CapeSpecial.Absolution
                || capeSpecial == CapeSpecial.Lament
                || capeSpecial == CapeSpecial.Penitence
                || capeSpecial == CapeSpecial.Vainglory,
            EnhancementSlot.Helm =>
                helmSpecial == HelmSpecial.Vim
                || helmSpecial == HelmSpecial.Examen
                || helmSpecial == HelmSpecial.Forge
                || helmSpecial == HelmSpecial.Pneuma,
            EnhancementSlot.Weapon =>
                weaponSpecial == WeaponSpecial.Awe_Blast
                || weaponSpecial == WeaponSpecial.Health_Vamp,
            _ => false,
        };

    private bool TryGetEnhancementShop(
        EnhancementSlot slot,
        EnhancementType type,
        CapeSpecial capeSpecial,
        HelmSpecial helmSpecial,
        WeaponSpecial weaponSpecial,
        out int shopId,
        out string enhancementName,
        out bool forgeShop
    )
    {
        shopId = 0;
        enhancementName = string.Empty;
        forgeShop = false;

        if (!Enum.IsDefined(typeof(EnhancementType), type))
            return false;

        switch (slot)
        {
            case EnhancementSlot.Class:
                shopId = GetNormalEnhancementShop(type);
                enhancementName = "armor";
                return shopId > 0;

            case EnhancementSlot.Cape:
                if (!Enum.IsDefined(typeof(CapeSpecial), capeSpecial))
                    return false;
                shopId = capeSpecial == CapeSpecial.None
                    ? GetNormalEnhancementShop(type)
                    : 2143;
                enhancementName = capeSpecial == CapeSpecial.None
                    ? "cape"
                    : NormalizeEnhancementName(capeSpecial.ToString());
                forgeShop = capeSpecial != CapeSpecial.None;
                return shopId > 0;

            case EnhancementSlot.Helm:
                if (!Enum.IsDefined(typeof(HelmSpecial), helmSpecial))
                    return false;
                shopId = helmSpecial == HelmSpecial.None
                    ? GetNormalEnhancementShop(type)
                    : 2164;
                enhancementName = helmSpecial == HelmSpecial.None
                    ? "helm"
                    : NormalizeEnhancementName(helmSpecial.ToString());
                forgeShop = helmSpecial != HelmSpecial.None;
                return shopId > 0;

            case EnhancementSlot.Weapon:
                if (!Enum.IsDefined(typeof(WeaponSpecial), weaponSpecial))
                    return false;

                if (weaponSpecial == WeaponSpecial.None)
                {
                    shopId = GetNormalEnhancementShop(type);
                    enhancementName = "weapon";
                }
                else if ((int)weaponSpecial >= 2 && (int)weaponSpecial <= 6)
                {
                    shopId = GetAweEnhancementShop(type);
                    enhancementName = NormalizeEnhancementName(weaponSpecial.ToString());
                }
                else
                {
                    shopId = 2142;
                    enhancementName = NormalizeEnhancementName(weaponSpecial.ToString());
                    forgeShop = true;
                }
                return shopId > 0;

            default:
                return false;
        }
    }

    private int GetNormalEnhancementShop(EnhancementType type)
    {
        bool levelFifty = Bot.Player.Level >= 50;
        return type switch
        {
            EnhancementType.Fighter => levelFifty ? 768 : 141,
            EnhancementType.Thief => levelFifty ? 767 : 142,
            EnhancementType.Hybrid => levelFifty ? 766 : 143,
            EnhancementType.Wizard => levelFifty ? 765 : 144,
            EnhancementType.Healer => levelFifty ? 762 : 145,
            EnhancementType.SpellBreaker => levelFifty ? 764 : 146,
            EnhancementType.Lucky => levelFifty ? 763 : 147,
            _ => 0,
        };
    }

    private static int GetAweEnhancementShop(EnhancementType type) =>
        type switch
        {
            EnhancementType.Fighter => 635,
            EnhancementType.Thief => 637,
            EnhancementType.Hybrid => 633,
            EnhancementType.Wizard => 636,
            EnhancementType.SpellBreaker => 636,
            EnhancementType.Healer => 638,
            EnhancementType.Lucky => 639,
            _ => 0,
        };

    private InventoryItem? FindEnhancedCandidate(
        EnhancementSlot slot,
        EnhancementType type,
        CapeSpecial capeSpecial,
        HelmSpecial helmSpecial,
        WeaponSpecial weaponSpecial,
        int enhancementLevel
    )
    {
        if (slot == EnhancementSlot.Class)
            return null;

        IEnumerable<InventoryItem> candidates = Bot.Inventory.Items.Where(item =>
            (!item.Upgrade || Bot.Player.IsMember)
            && IsItemInEnhancementSlot(item, slot)
            && IsRequestedEnhancement(
                item,
                slot,
                type,
                capeSpecial,
                helmSpecial,
                weaponSpecial,
                enhancementLevel
            )
        );

        return slot == EnhancementSlot.Weapon
            ? candidates
                .OrderByDescending(item => Core.GetBoostFloat(item, "dmgAll"))
                .FirstOrDefault()
            : candidates.FirstOrDefault();
    }

    private InventoryItem? GetEquippedEnhancementItem(EnhancementSlot slot) =>
        Bot.Inventory.Items.FirstOrDefault(item =>
            item.Equipped && IsItemInEnhancementSlot(item, slot)
        );

    private bool IsEquippedEnhancementPrepared(
        EnhancementSlot slot,
        EnhancementType type,
        CapeSpecial capeSpecial = CapeSpecial.None,
        HelmSpecial helmSpecial = HelmSpecial.None,
        WeaponSpecial weaponSpecial = WeaponSpecial.None
    )
    {
        InventoryItem? item = GetEquippedEnhancementItem(slot);
        return item != null
            && IsRequestedEnhancement(
                item,
                slot,
                type,
                capeSpecial,
                helmSpecial,
                weaponSpecial,
                100
            );
    }

    private static bool IsItemInEnhancementSlot(
        InventoryItem item,
        EnhancementSlot slot
    ) =>
        slot switch
        {
            EnhancementSlot.Class => item.Category == ItemCategory.Class,
            EnhancementSlot.Cape => item.Category == ItemCategory.Cape,
            EnhancementSlot.Helm => item.Category == ItemCategory.Helm,
            EnhancementSlot.Weapon => string.Equals(
                item.ItemGroup,
                "Weapon",
                StringComparison.OrdinalIgnoreCase
            ),
            _ => false,
        };

    private static bool IsRequestedEnhancement(
        InventoryItem item,
        EnhancementSlot slot,
        EnhancementType type,
        CapeSpecial capeSpecial,
        HelmSpecial helmSpecial,
        WeaponSpecial weaponSpecial,
        int enhancementLevel
    )
    {
        if (item.EnhancementLevel != enhancementLevel)
            return false;

        return slot switch
        {
            EnhancementSlot.Class => item.EnhancementPatternID == (int)type,
            EnhancementSlot.Cape =>
                item.EnhancementPatternID
                == (capeSpecial == CapeSpecial.None
                    ? (int)type
                    : (int)capeSpecial),
            EnhancementSlot.Helm =>
                item.EnhancementPatternID
                == (helmSpecial == HelmSpecial.None
                    ? (int)type
                    : (int)helmSpecial),
            EnhancementSlot.Weapon when weaponSpecial == WeaponSpecial.None =>
                item.EnhancementPatternID == (int)type,
            EnhancementSlot.Weapon when weaponSpecial == WeaponSpecial.Forge =>
                item.ProcID == 0
                && (item.EnhancementPatternID == (int)type
                    || item.EnhancementPatternID == 10),
            EnhancementSlot.Weapon when (int)weaponSpecial <= 6 =>
                item.EnhancementPatternID == (int)type
                && item.ProcID == (int)weaponSpecial,
            EnhancementSlot.Weapon => item.ProcID == (int)weaponSpecial,
            _ => false,
        };
    }

    private bool IsEnhancementUnlocked(
        EnhancementSlot slot,
        CapeSpecial capeSpecial,
        HelmSpecial helmSpecial,
        WeaponSpecial weaponSpecial
    )
    {
        int questId = slot switch
        {
            EnhancementSlot.Cape => capeSpecial switch
            {
                CapeSpecial.None => 0,
                CapeSpecial.Forge => 8758,
                CapeSpecial.Absolution => 8743,
                CapeSpecial.Avarice => 8745,
                CapeSpecial.Vainglory => 8744,
                CapeSpecial.Penitence => 8822,
                CapeSpecial.Lament => 8823,
                _ => -1,
            },
            EnhancementSlot.Helm => helmSpecial switch
            {
                HelmSpecial.None => 0,
                HelmSpecial.Forge => 8828,
                HelmSpecial.Vim => 8824,
                HelmSpecial.Examen => 8825,
                HelmSpecial.Anima => 8826,
                HelmSpecial.Pneuma => 8827,
                HelmSpecial.Hearty => 9466,
                _ => -1,
            },
            EnhancementSlot.Weapon when weaponSpecial == WeaponSpecial.None => 0,
            EnhancementSlot.Weapon when (int)weaponSpecial >= 2 && (int)weaponSpecial <= 6 => 2937,
            EnhancementSlot.Weapon => weaponSpecial switch
            {
                WeaponSpecial.Forge => 8738,
                WeaponSpecial.Lacerate => 8739,
                WeaponSpecial.Smite => 8740,
                WeaponSpecial.Valiance => 8741,
                WeaponSpecial.Arcanas_Concerto => 8742,
                WeaponSpecial.Acheron => 8820,
                WeaponSpecial.Elysium => 8821,
                WeaponSpecial.Praxis => 9171,
                WeaponSpecial.Dauntless => 9172,
                WeaponSpecial.Ravenous => 9560,
                _ => -1,
            },
            _ => 0,
        };

        if (questId < 0)
            return false;
        if (questId == 0)
            return true;
        if (!Core.isCompletedBefore(questId))
            return false;

        return slot != EnhancementSlot.Helm
            || helmSpecial != HelmSpecial.Hearty
            || Bot.Reputation.HasRank("Grimskull Trolling", 7);
    }

    private static string NormalizeEnhancementName(string name) =>
        name.Replace(" ", string.Empty)
            .Replace("'", string.Empty)
            .Replace("_", string.Empty)
            .ToLowerInvariant();

    private static string GetEnhancementSlotName(EnhancementSlot slot) =>
        slot.ToString().ToLowerInvariant();

    private static string GetRequestedEnhancementName(
        EnhancementSlot slot,
        EnhancementType type,
        CapeSpecial capeSpecial,
        HelmSpecial helmSpecial,
        WeaponSpecial weaponSpecial
    )
    {
        string name = slot switch
        {
            EnhancementSlot.Class => type.ToString(),
            EnhancementSlot.Cape when capeSpecial == CapeSpecial.None =>
                type.ToString(),
            EnhancementSlot.Cape => capeSpecial.ToString(),
            EnhancementSlot.Helm when helmSpecial == HelmSpecial.None =>
                type.ToString(),
            EnhancementSlot.Helm => helmSpecial.ToString(),
            EnhancementSlot.Weapon when weaponSpecial == WeaponSpecial.None =>
                type.ToString(),
            EnhancementSlot.Weapon
                when (int)weaponSpecial >= 2 && (int)weaponSpecial <= 6 =>
                $"{type} {weaponSpecial}",
            EnhancementSlot.Weapon => weaponSpecial.ToString(),
            _ => type.ToString(),
        };

        return name.Replace("_", " ");
    }

    private void LogEnhancementResult(
        EnhancementSlot slot,
        string requestedEnhancement,
        string result
    ) =>
        Core.Logger(
            $"{slot}: {requestedEnhancement} {result}.",
            "PrepareEnhancements"
        );

    public bool ValidateFunctionBasedSkillsDisabled()
    {
        IPluginContainer? plugin = Ioc.Default
            .GetRequiredService<IPluginManager>()
            .GetContainer("Function Based Skills");

        if (plugin == null)
            return true;

        bool enabled;
        try
        {
            enabled = plugin.OptionContainer.Get<bool>("Enabled");
        }
        catch
        {
            enabled = true;
        }

        if (!enabled)
            return true;

        Core.Logger(
            "Function Based Skills is detected. Disable it before running this script.\nAll LW scripts use their own custom skill engine, and this plugin will interfere with it.",
            "ValidateFunctionBasedSkillsDisabled",
            messageBox: true,
            stopBot: true
        );
        return false;
    }

    public bool ValidatePrivateRoomNumber(int roomNumber)
    {
        if (roomNumber >= 1001 && roomNumber <= 99999)
            return true;

        Core.Logger(
            $"Private room number {roomNumber} is invalid. Use 1001 through 99999.",
            "ValidatePrivateRoomNumber",
            messageBox: true,
            stopBot: true
        );
        return false;
    }

    public bool AcceptUltraQuest(int questID)
    {
        if (questID <= 0)
        {
            Core.Logger(
                $"Warning: Ultra quest ID {questID} is invalid. Continuing.",
                "AcceptUltraQuest"
            );
            return false;
        }

        if (Bot.Quests.IsInProgress(questID))
        {
            Core.Logger(
                $"Ultra quest {questID} is already accepted.",
                "AcceptUltraQuest"
            );
            return true;
        }

        if (Bot.Quests.IsDailyComplete(questID))
        {
            Core.Logger(
                $"Ultra quest {questID} is already completed for the current reset.",
                "AcceptUltraQuest"
            );
            return false;
        }

        if (!Bot.Quests.IsAvailable(questID))
        {
            Core.Logger(
                $"Warning: Ultra quest {questID} is unavailable. Continuing.",
                "AcceptUltraQuest"
            );
            return false;
        }

        Core.EnsureAccept(questID);

        if (Bot.Quests.IsInProgress(questID))
        {
            Core.Logger($"Ultra quest {questID} accepted.", "AcceptUltraQuest");
            return true;
        }

        Core.Logger(
            ExplainFailure($"Warning: Ultra quest {questID} could not be accepted. Continuing."),
            "AcceptUltraQuest"
        );
        return false;
    }

    public bool CompleteUltraQuest(int questID)
    {
        if (questID <= 0)
        {
            Core.Logger(
                $"Warning: Ultra quest ID {questID} is invalid. Continuing.",
                "CompleteUltraQuest"
            );
            return false;
        }

        if (questID == bypassedUltraQuestID)
        {
            Core.Logger(
                $"Ultra quest {questID} completion skipped because this account used the questline bypass.",
                "CompleteUltraQuest"
            );
            return false;
        }

        if (Bot.Quests.IsDailyComplete(questID))
        {
            Core.Logger(
                $"Ultra quest {questID} is already completed for the current reset.",
                "CompleteUltraQuest"
            );
            return true;
        }

        if (!Bot.Quests.IsInProgress(questID))
        {
            Core.Logger(
                $"Warning: Ultra quest {questID} is not accepted. Completion skipped.",
                "CompleteUltraQuest"
            );
            return false;
        }

        Core.EnsureComplete(questID);

        if (
            Bot.Quests.IsDailyComplete(questID)
            && !Bot.Quests.IsInProgress(questID)
        )
        {
            Core.Logger($"Ultra quest {questID} completed.", "CompleteUltraQuest");
            return true;
        }

        Core.Logger(
            ExplainFailure($"Warning: Ultra quest {questID} could not be completed. Continuing."),
            "CompleteUltraQuest"
        );
        return false;
    }

    public bool ValidateUltraAccess(
        int ultraQuestID,
        int prerequisiteQuestID,
        string prerequisiteQuestName,
        int minimumLevel,
        string ultraName,
        string className
    )
    {
        bypassedUltraQuestID = 0;

        if (!ValidateArmyRequirements(minimumLevel, ultraName))
            return false;

        if (
            prerequisiteQuestID > 0
            && (
                !Bot.Quests.IsUnlocked(ultraQuestID)
                || !Bot.Quests.HasBeenCompleted(prerequisiteQuestID)
            )
        )
        {
            Core.Logger(
                $"{ultraName} requires quest \"{prerequisiteQuestName}\" to be completed for Player {armyPlayerIndex + 1} ({className}). The quest will be bypassed so this account can continue.",
                "ValidateUltraAccess",
                messageBox: true
            );
            Bot.Quests.UpdateQuest(prerequisiteQuestID);
            bypassedUltraQuestID = ultraQuestID;
        }

        return !Bot.ShouldExit;
    }

    public bool StartArmySync(
        string syncFileName,
        int playerCount,
        string? optionCategory = null
    )
    {
        if (!ValidateFunctionBasedSkillsDisabled())
            return false;

        ResetArmyState();

        if (
            string.IsNullOrWhiteSpace(syncFileName)
            || !string.Equals(
                Path.GetFileName(syncFileName),
                syncFileName,
                StringComparison.Ordinal
            )
            || !string.Equals(
                Path.GetExtension(syncFileName),
                ".sync",
                StringComparison.OrdinalIgnoreCase
            )
        )
            return ArmyInitializationFailure("Sync file must be a filename ending in .sync.");

        if (playerCount < 2 || playerCount > 7)
            return ArmyInitializationFailure("Army player count must be from 2 through 7.");

        if (Bot.Config == null)
            return ArmyInitializationFailure("Army player configuration is unavailable.");

        string[] players = new string[playerCount];
        for (int index = 0; index < playerCount; index++)
        {
            string optionName = $"player{index + 1}";
            players[index] = NormalizeArmyUsername(
                string.IsNullOrEmpty(optionCategory)
                    ? Bot.Config.Get<string>(optionName)
                    : Bot.Config.Get<string>(optionCategory, optionName)
            );
        }

        if (players.Any(string.IsNullOrEmpty))
            return ArmyInitializationFailure("Every requested Army player name is required.");

        if (players.Distinct(StringComparer.OrdinalIgnoreCase).Count() != players.Length)
            return ArmyInitializationFailure("Army player names must be unique.");

        string username = NormalizeArmyUsername(Core.Username());
        int playerIndex = Array.FindIndex(
            players,
            player => string.Equals(player, username, StringComparison.OrdinalIgnoreCase)
        );
        if (playerIndex < 0)
            return ArmyInitializationFailure("Current account is not in the Army roster.");

        armyPlayers = players;
        armyUsername = username;
        armyPlayerIndex = playerIndex;
        armyRoleToAccountIndices = Enumerable.Range(0, playerCount).ToArray();
        armyRolePreviewIndex = -1;
        armyLaunchToken = Guid.NewGuid().ToString("N");
        armySessionId = armyPlayerIndex == 0 ? Guid.NewGuid().ToString("N") : string.Empty;
        armySyncPath = Path.Combine(ClientFileSources.SkuaOptionsDIR, syncFileName);
        armyInitialized = true;

        bool started = armyPlayerIndex == 0
            ? StartLeaderArmySession()
            : JoinFollowerArmySession();
        armySessionStarted = started;
        return started;
    }

    public bool ValidateHouseRequirements() => ValidateArmyRequirements();

    private bool ValidateArmyRequirements(int? minimumLevel = null, string ultraName = "")
    {
        InventoryItem[]? houseItems = null;
        bool requestedHouseInventory = false;
        try
        {
            Bot.Wait.ForTrue(
                () =>
                {
                    if (!Bot.Player.Loaded)
                        return false;

                    houseItems = Bot.Flash.GetGameObject<InventoryItem[]>(
                        "world.myAvatar.houseitems"
                    );
                    if (houseItems != null)
                        return true;

                    if (!requestedHouseInventory)
                    {
                        requestedHouseInventory = true;
                        Bot.Flash.CallGameFunction("world.loadHouseInventory");
                    }

                    return false;
                },
                40
            );
        }
        catch
        {
            houseItems = null;
        }

        if (Bot.ShouldExit)
            return false;

        if (minimumLevel.HasValue)
        {
            if (
                Bot.Player.Level < minimumLevel.Value
                && !SendArmySignal("ULTRA_LEVEL_INVALID")
            )
                return false;

            bool hasRequiredDamageBoost = Bot.Inventory.Items.Any(item =>
                item.Equipped
                && (
                    !Core.NoneEnhancableFilter(item)
                    || item.Category == ItemCategory.Armor
                )
                && Core.GetBoostFloat(item, "dmgAll") >= 1.30f
            );

            if (
                !hasRequiredDamageBoost
                && !SendArmySignal("ULTRA_WEAPON_INVALID")
            )
                return false;
        }

        string? failureSignal = houseItems == null
            ? "HOUSE_REQUIREMENT_UNAVAILABLE"
            : houseItems.Any(item =>
                item != null && item.Category == ItemCategory.House && item.Equipped
            )
                ? null
                : "HOUSE_REQUIREMENT_INVALID";

        if (failureSignal != null && !SendArmySignal(failureSignal))
            return false;

        if (!SyncArmy(minimumLevel.HasValue ? "ULTRA_ACCESS_CHECK" : "HOUSE_REQUIREMENTS"))
            return false;

        if (minimumLevel.HasValue)
        {
            List<string> playersBelowLevel = new();
            List<string> playersMissingDamageBoost = new();
            for (int playerNumber = 1; playerNumber <= armyPlayers.Length; playerNumber++)
            {
                if (HasArmyAccountSignal("ULTRA_LEVEL_INVALID", playerNumber))
                    playersBelowLevel.Add($"Player {playerNumber}");

                if (HasArmyAccountSignal("ULTRA_WEAPON_INVALID", playerNumber))
                    playersMissingDamageBoost.Add($"Player {playerNumber}");
            }

            if (playersBelowLevel.Count > 0)
            {
                Core.Logger(
                    $"{ultraName} requires every player to be at least level {minimumLevel}. Players below the requirement: {string.Join(", ", playersBelowLevel)}.",
                    "ValidateUltraAccess",
                    messageBox: true,
                    stopBot: true
                );
                return false;
            }

            if (playersMissingDamageBoost.Count > 0)
            {
                Core.Logger(
                    $"{ultraName} requires every player to equip a weapon or armor with at least a 30% damage boost to all before starting. Players missing the equipped boost: {string.Join(", ", playersMissingDamageBoost)}. Equip a qualifying weapon or armor and restart the script.",
                    "ValidateUltraAccess",
                    messageBox: true,
                    stopBot: true
                );
                return false;
            }
        }

        string[] lines = ReadArmyLines();
        if (Bot.ShouldExit || armyTransportFailed || !CanContinueArmySync(lines))
            return false;

        string[][] reports = lines.Select(line => line.Split('|')).Where(parts =>
            parts.Length == 5
            && parts[0] == "SIGNAL"
            && parts[1] == ArmyProtocolVersion
            && string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
        ).ToArray();

        List<string> playersMissingHouse = new();
        List<string> playersUnavailable = new();
        for (int index = 0; index < armyPlayers.Length; index++)
        {
            foreach (string[] report in reports)
            {
                if (!string.Equals(
                    NormalizeArmyUsername(report[4]),
                    armyPlayers[index],
                    StringComparison.OrdinalIgnoreCase
                ))
                    continue;

                if (report[3] == "HOUSE_REQUIREMENT_INVALID")
                {
                    playersMissingHouse.Add($"Player {index + 1}");
                    break;
                }

                if (report[3] == "HOUSE_REQUIREMENT_UNAVAILABLE")
                {
                    playersUnavailable.Add($"Player {index + 1}");
                    break;
                }
            }
        }

        List<string> failures = new();
        if (playersMissingHouse.Count > 0)
            failures.Add(
                $"Every player must own and equip a house before starting. Players missing an equipped house: {string.Join(", ", playersMissingHouse)}. Buy or equip a house and restart the script."
            );
        if (playersUnavailable.Count > 0)
            failures.Add(
                $"House requirement could not be verified for: {string.Join(", ", playersUnavailable)}. Wait for the account to finish loading and restart the script."
            );

        if (failures.Count == 0)
            return !Bot.ShouldExit;

        Core.Logger(
            string.Join(" ", failures),
            "ValidateEquippedHouseRequirement",
            messageBox: true,
            stopBot: true
        );
        return false;
    }

    public bool SyncArmy(string step)
    {
        if (!RequireArmySession())
            return false;

        if (!CanContinueArmySync(ReadArmyLines()))
            return false;

        string stepName = NormalizeArmyRecordName(step);
        if (string.IsNullOrEmpty(stepName))
        {
            Core.Logger("Army sync step name is invalid.", "CoreLoneWolf");
            return false;
        }

        return armyPlayerIndex == 0
            ? RunLeaderArmySync(stepName)
            : RunFollowerArmySync(stepName);
    }

    public bool SendArmySignal(string signal)
    {
        if (!RequireArmySession())
            return false;

        string[] lines = ReadArmyLines();
        if (!CanContinueArmySync(lines))
            return false;

        string signalName = NormalizeArmyRecordName(signal);
        if (string.IsNullOrEmpty(signalName))
        {
            Core.Logger("Army signal name is invalid.", "CoreLoneWolf");
            return false;
        }

        return AppendArmyRecord(
            new[]
            {
                "SIGNAL",
                ArmyProtocolVersion,
                armySessionId,
                signalName,
                armyUsername,
            }
        );
    }

    public bool HasArmySignal(string signal, int senderPlayerNumber)
    {
        if (!RequireArmySession())
            return false;

        string signalName = NormalizeArmyRecordName(signal);
        if (string.IsNullOrEmpty(signalName))
        {
            Core.Logger("Army signal name is invalid.", "CoreLoneWolf");
            return false;
        }

        if (senderPlayerNumber < 1 || senderPlayerNumber > armyPlayers.Length)
        {
            Core.Logger("Army signal sender player number is invalid.", "CoreLoneWolf");
            return false;
        }

        string[] lines = ReadArmyLines();
        if (!CanContinueArmySync(lines))
            return false;

        string expectedSender = armyPlayers[armyRoleToAccountIndices[senderPlayerNumber - 1]];
        foreach (string line in lines)
        {
            string[] parts = line.Split('|');
            if (
                parts.Length == 5
                && parts[0] == "SIGNAL"
                && parts[1] == ArmyProtocolVersion
                && string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                && IsArmyRecordName(parts[3])
                && string.Equals(parts[3], signalName, StringComparison.Ordinal)
                && string.Equals(
                    NormalizeArmyUsername(parts[4]),
                    expectedSender,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return true;
        }

        return false;
    }

    public bool ShouldResetFight(int fightAttempt, int deadPlayerThreshold = 2)
    {
        if (!RequireArmySession())
            return false;

        if (fightAttempt <= 0)
        {
            Core.Logger("Fight attempt must be greater than zero.", "CoreLoneWolf");
            return false;
        }

        string[] lines = ReadArmyLines();
        if (!CanContinueArmySync(lines))
            return false;

        string deadSignal = $"FIGHT_DEAD_{fightAttempt}";
        string aliveSignal = $"FIGHT_ALIVE_{fightAttempt}";
        string resetSignal = $"FIGHT_RESET_{fightAttempt}";
        bool playerAlive = Bot.Player.Alive;

        if (reportedFightAttempt != fightAttempt)
        {
            reportedFightAttempt = fightAttempt;
            reportedFightAlive = true;
        }

        if (reportedFightAlive != playerAlive)
        {
            string stateSignal = playerAlive ? aliveSignal : deadSignal;
            if (
                !AppendArmyRecord(
                    new[]
                    {
                        "SIGNAL",
                        ArmyProtocolVersion,
                        armySessionId,
                        stateSignal,
                        armyUsername,
                    }
                )
            )
                return false;

            reportedFightAlive = playerAlive;
        }

        string playerOne = armyPlayers[0];
        foreach (string line in lines)
        {
            string[] parts = line.Split('|');
            if (
                parts.Length == 5
                && parts[0] == "SIGNAL"
                && parts[1] == ArmyProtocolVersion
                && string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                && string.Equals(parts[3], resetSignal, StringComparison.Ordinal)
                && string.Equals(
                    NormalizeArmyUsername(parts[4]),
                    playerOne,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return true;
        }

        Dictionary<string, bool> latestAlive = new(StringComparer.OrdinalIgnoreCase);
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            string[] parts = lines[index].Split('|');
            if (
                parts.Length != 5
                || parts[0] != "SIGNAL"
                || parts[1] != ArmyProtocolVersion
                || !string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                || (
                    !string.Equals(parts[3], deadSignal, StringComparison.Ordinal)
                    && !string.Equals(parts[3], aliveSignal, StringComparison.Ordinal)
                )
            )
                continue;

            string sender = NormalizeArmyUsername(parts[4]);
            if (
                !armyPlayers.Contains(sender, StringComparer.OrdinalIgnoreCase)
                || latestAlive.ContainsKey(sender)
            )
                continue;

            latestAlive[sender] = string.Equals(
                parts[3],
                aliveSignal,
                StringComparison.Ordinal
            );
        }

        latestAlive[armyUsername] = playerAlive;
        if (
            latestAlive.Count(state => !state.Value) < deadPlayerThreshold
            || armyPlayerIndex != 0
        )
            return false;

        return AppendArmyRecord(
            new[]
            {
                "SIGNAL",
                ArmyProtocolVersion,
                armySessionId,
                resetSignal,
                armyUsername,
            }
        );
    }

    public bool SendArmyTimestamp(string signal, long unixMilliseconds)
    {
        if (!RequireArmySession())
            return false;

        string[] lines = ReadArmyLines();
        if (!CanContinueArmySync(lines))
            return false;

        string signalName = NormalizeArmyRecordName(signal);
        if (string.IsNullOrEmpty(signalName))
        {
            Core.Logger("Army timestamp name is invalid.", "CoreLoneWolf");
            return false;
        }

        if (unixMilliseconds <= 0)
        {
            Core.Logger("Army timestamp value is invalid.", "CoreLoneWolf");
            return false;
        }

        return AppendArmyRecord(
            new[]
            {
                "TIMESTAMP",
                ArmyProtocolVersion,
                armySessionId,
                signalName,
                armyUsername,
                unixMilliseconds.ToString(),
            }
        );
    }

    public long GetArmyTimestamp(string signal, int senderPlayerNumber)
    {
        if (!RequireArmySession())
            return 0;

        string signalName = NormalizeArmyRecordName(signal);
        if (string.IsNullOrEmpty(signalName))
        {
            Core.Logger("Army timestamp name is invalid.", "CoreLoneWolf");
            return 0;
        }

        if (senderPlayerNumber < 1 || senderPlayerNumber > armyPlayers.Length)
        {
            Core.Logger("Army timestamp sender player number is invalid.", "CoreLoneWolf");
            return 0;
        }

        string[] lines = ReadArmyLines();
        if (!CanContinueArmySync(lines))
            return 0;

        string expectedSender = armyPlayers[armyRoleToAccountIndices[senderPlayerNumber - 1]];
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            string[] parts = lines[index].Split('|');
            if (
                parts.Length == 6
                && parts[0] == "TIMESTAMP"
                && parts[1] == ArmyProtocolVersion
                && string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                && IsArmyRecordName(parts[3])
                && string.Equals(parts[3], signalName, StringComparison.Ordinal)
                && string.Equals(
                    NormalizeArmyUsername(parts[4]),
                    expectedSender,
                    StringComparison.OrdinalIgnoreCase
                )
                && long.TryParse(parts[5], out long unixMilliseconds)
                && unixMilliseconds > 0
            )
                return unixMilliseconds;
        }

        return 0;
    }

    /// <summary>
    /// Checks whether the current account occupies a combat role after any automatic reassignment.
    /// </summary>
    public bool IsArmyPlayer(int playerNumber) =>
        armyInitialized
        && playerNumber >= 1
        && playerNumber <= armyRoleToAccountIndices.Length
        && GetCurrentArmyRoleIndex() == playerNumber - 1;

    /// <summary>
    /// Checks the current account's original configured roster position, independent of combat role.
    /// Use this for synchronization ownership and coordinator-only actions.
    /// </summary>
    public bool IsArmyAccount(int accountNumber) =>
        armyInitialized
        && accountNumber >= 1
        && accountNumber <= armyPlayers.Length
        && armyPlayerIndex == accountNumber - 1;

    public string GetArmyPlayerName(int roleNumber) =>
        armyInitialized
        && roleNumber >= 1
        && roleNumber <= armyRoleToAccountIndices.Length
            ? armyPlayers[armyRoleToAccountIndices[roleNumber - 1]]
            : string.Empty;

    public IDisposable PreviewArmyPlayer(int roleNumber)
    {
        if (
            !armyInitialized
            || roleNumber < 1
            || roleNumber > armyRoleToAccountIndices.Length
        )
            throw new ArgumentOutOfRangeException(nameof(roleNumber));

        int previousRoleIndex = armyRolePreviewIndex;
        armyRolePreviewIndex = roleNumber - 1;
        return new ArmyRolePreviewScope(this, previousRoleIndex);
    }

    /// <summary>
    /// Selects the first supported existing composition and assigns distinct configured accounts to its roles.
    /// Account discovery uses each character's current class, inventory, and loaded bank.
    /// </summary>
    public bool TryAutoComposeArmy(
        IReadOnlyList<string> compositionNames,
        IReadOnlyList<ClassPreset[]> compositions,
        out int selectedCompositionIndex
    )
    {
        selectedCompositionIndex = -1;
        if (!RequireArmySession())
            return false;

        int playerCount = armyPlayers.Length;
        if (
            playerCount < 2
            || compositions.Count == 0
            || compositions.Count != compositionNames.Count
            || compositions.Any(composition => composition == null || composition.Length != playerCount)
        )
            return ArmyInitializationFailure("Automatic Composition received an invalid composition list.");

        if (!Bot.Bank.Loaded)
        {
            if (Bot.Flash.GetGameObject("ui.mcPopup.currentLabel") != "\\"Bank\\"")
                Bot.Bank.Open();

            Bot.Bank.Load(waitForLoad: false);
            Bot.Wait.ForBankLoad(20);
        }

        List<ClassPreset> uniquePresets = new();
        List<string[]> presetSignals = new();
        Dictionary<string, int> presetIndexes = new(StringComparer.Ordinal);

        foreach (ClassPreset[] composition in compositions)
        {
            foreach (ClassPreset preset in composition)
            {
                if (preset == null || string.IsNullOrWhiteSpace(preset.ClassName))
                    return ArmyInitializationFailure("Automatic Composition contains an invalid class preset.");

                string presetKey = GetAutoClassSignal(preset.ClassName);
                if (presetIndexes.ContainsKey(presetKey))
                    continue;

                string[] signals = new[] { preset.ClassName }
                    .Concat(preset.AlternateClassNames ?? Array.Empty<string>())
                    .Select(GetAutoClassSignal)
                    .Where(signal => !string.IsNullOrEmpty(signal))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                presetIndexes.Add(presetKey, uniquePresets.Count);
                uniquePresets.Add(preset);
                presetSignals.Add(signals);
            }
        }

        HashSet<string> availableSignals = new(StringComparer.Ordinal);
        foreach (ClassPreset preset in uniquePresets)
        {
            foreach (string className in new[] { preset.ClassName }.Concat(preset.AlternateClassNames ?? Array.Empty<string>()))
            {
                if (HasAutoClass(className))
                    availableSignals.Add(GetAutoClassSignal(className));
            }
        }

        foreach (string signal in availableSignals)
        {
            if (!SendArmySignal(signal))
                return false;
        }

        if (!SyncArmy("AUTO_CLASSES_READY"))
            return false;

        bool[,] accountClassAvailability = new bool[playerCount, uniquePresets.Count];
        for (int accountIndex = 0; accountIndex < playerCount; accountIndex++)
        {
            List<string> accountClasses = new();
            for (int classIndex = 0; classIndex < uniquePresets.Count; classIndex++)
            {
                bool available = presetSignals[classIndex].Any(signal =>
                    HasArmySignal(signal, accountIndex + 1)
                );
                accountClassAvailability[accountIndex, classIndex] = available;
                if (available)
                    accountClasses.Add(uniquePresets[classIndex].ClassName);
            }

            Core.Logger(
                $"{armyPlayers[accountIndex]}: {(accountClasses.Count == 0 ? "no supported classes found" : string.Join(", ", accountClasses))}.",
                "Auto Composition"
            );
        }

        int[]? selectedAssignment = null;
        for (int compositionIndex = 0; compositionIndex < compositions.Count; compositionIndex++)
        {
            int[] requiredClassIndexes = new int[playerCount];
            for (int roleIndex = 0; roleIndex < playerCount; roleIndex++)
            {
                string presetKey = GetAutoClassSignal(compositions[compositionIndex][roleIndex].ClassName);
                requiredClassIndexes[roleIndex] = presetIndexes[presetKey];
            }

            if (
                TryFindAutoCompositionAssignment(
                    requiredClassIndexes,
                    accountClassAvailability,
                    out int[] assignment
                )
            )
            {
                selectedCompositionIndex = compositionIndex;
                selectedAssignment = assignment;
                break;
            }
        }

        if (selectedAssignment == null)
        {
            Core.Logger(
                "No supported Ultra composition can be filled by the configured accounts. Check their class ownership and bank contents.",
                "Auto Composition",
                messageBox: true,
                stopBot: true
            );
            return false;
        }

        armyRoleToAccountIndices = selectedAssignment;
        if (IsArmyAccount(1))
        {
            Core.Logger(
                $"Selected {compositionNames[selectedCompositionIndex]} composition.",
                "Auto Composition"
            );

            for (int roleIndex = 0; roleIndex < playerCount; roleIndex++)
            {
                ClassPreset preset = compositions[selectedCompositionIndex][roleIndex];
                Core.Logger(
                    $"Player {roleIndex + 1}: {GetArmyPlayerName(roleIndex + 1)} -> {preset.ClassName}.",
                    "Auto Composition"
                );
            }
        }

        return SyncArmy("AUTO_COMPOSITION_READY");
    }

    private int GetCurrentArmyRoleIndex()
    {
        if (armyRolePreviewIndex >= 0)
            return armyRolePreviewIndex;

        return Array.IndexOf(armyRoleToAccountIndices, armyPlayerIndex);
    }

    private bool HasAutoClass(string className) =>
        string.Equals(
            Bot.Player.CurrentClass?.Name,
            className,
            StringComparison.OrdinalIgnoreCase
        )
        || Bot.Inventory.Contains(className)
        || Bot.Bank.Contains(className);

    private static string GetAutoClassSignal(string className)
    {
        StringBuilder token = new();
        foreach (char character in className.ToUpperInvariant())
        {
            if (character is >= 'A' and <= 'Z' || character is >= '0' and <= '9')
                token.Append(character);
            else if (token.Length > 0 && token[token.Length - 1] != '_')
                token.Append('_');
        }

        string normalized = token.ToString().Trim('_');
        return normalized.Length == 0 ? string.Empty : $"AUTO_CLASS_{normalized}";
    }

    private static bool TryFindAutoCompositionAssignment(
        int[] requiredClassIndexes,
        bool[,] accountClassAvailability,
        out int[] assignment
    )
    {
        int playerCount = requiredClassIndexes.Length;
        int[] currentAssignment = new int[playerCount];
        bool[] assignedAccounts = new bool[playerCount];
        int[]? bestAssignment = null;
        int bestMovementCount = int.MaxValue;

        void Search(int roleIndex, int movementCount)
        {
            if (roleIndex == playerCount)
            {
                if (movementCount < bestMovementCount)
                {
                    bestMovementCount = movementCount;
                    bestAssignment = currentAssignment.ToArray();
                }
                return;
            }

            for (int accountIndex = 0; accountIndex < playerCount; accountIndex++)
            {
                if (
                    assignedAccounts[accountIndex]
                    || !accountClassAvailability[accountIndex, requiredClassIndexes[roleIndex]]
                )
                    continue;

                assignedAccounts[accountIndex] = true;
                currentAssignment[roleIndex] = accountIndex;
                Search(
                    roleIndex + 1,
                    movementCount + (accountIndex == roleIndex ? 0 : 1)
                );
                assignedAccounts[accountIndex] = false;
            }
        }

        Search(0, 0);
        assignment = bestAssignment ?? Array.Empty<int>();
        return bestAssignment != null;
    }

    private sealed class ArmyRolePreviewScope : IDisposable
    {
        private CoreLoneWolf? owner;
        private readonly int previousRoleIndex;

        public ArmyRolePreviewScope(CoreLoneWolf owner, int previousRoleIndex)
        {
            this.owner = owner;
            this.previousRoleIndex = previousRoleIndex;
        }

        public void Dispose()
        {
            if (owner == null)
                return;

            owner.armyRolePreviewIndex = previousRoleIndex;
            owner = null;
        }
    }

    public bool HasArmyAccountSignal(string signal, int senderAccountNumber)
    {
        if (!RequireArmySession())
            return false;

        if (senderAccountNumber < 1 || senderAccountNumber > armyPlayers.Length)
        {
            Core.Logger("Army signal sender account number is invalid.", "CoreLoneWolf");
            return false;
        }

        return HasArmySignalForUsername(signal, armyPlayers[senderAccountNumber - 1]);
    }

    private bool HasArmySignalForUsername(string signal, string expectedSender)
    {
        string signalName = NormalizeArmyRecordName(signal);
        if (string.IsNullOrEmpty(signalName))
        {
            Core.Logger("Army signal name is invalid.", "CoreLoneWolf");
            return false;
        }

        string[] lines = ReadArmyLines();
        if (!CanContinueArmySync(lines))
            return false;

        foreach (string line in lines)
        {
            string[] parts = line.Split('|');
            if (
                parts.Length == 5
                && parts[0] == "SIGNAL"
                && parts[1] == ArmyProtocolVersion
                && string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                && IsArmyRecordName(parts[3])
                && string.Equals(parts[3], signalName, StringComparison.Ordinal)
                && string.Equals(
                    NormalizeArmyUsername(parts[4]),
                    expectedSender,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return true;
        }

        return false;
    }

    public bool StopArmySync(string reason = "")
    {
        if (!RequireArmySession())
            return false;

        if (!CanContinueArmySync(ReadArmyLines()))
            return false;

        if (armyPlayerIndex != 0)
        {
            Core.Logger("Only playerOne may stop Army sync.", "CoreLoneWolf");
            return false;
        }

        if (!IsSafeArmyField(reason))
        {
            Core.Logger("Army stop reason contains invalid data.", "CoreLoneWolf");
            return false;
        }

        return AppendArmyRecord(
            new[] { "STOP", ArmyProtocolVersion, armySessionId, reason }
        );
    }

    private bool StartLeaderArmySession()
    {
        if (!ClearArmyFile())
            return false;

        if (
            !AppendArmyRecord(new[] { "RESET", ArmyProtocolVersion, armySessionId })
            || !WriteArmyReady(armySessionId)
        )
            return false;

        Dictionary<string, string>? launchTokens = WaitForArmyReady(armySessionId);
        if (launchTokens == null)
            return false;

        List<string> start = new() { "START", ArmyProtocolVersion, armySessionId };
        start.AddRange(armyPlayers.Select(player => launchTokens[player]));
        return AppendArmyRecord(start);
    }

    private bool JoinFollowerArmySession()
    {
        Core.Logger("Waiting for playerOne to start Army sync.", "CoreLoneWolf");
        string readySession = string.Empty;

        while (!Bot.ShouldExit && !armyTransportFailed)
        {
            string[] lines = ReadArmyLines();
            string? sessionId = FindLatestArmyReset(lines);
            if (sessionId == null)
            {
                Bot.Sleep(ArmyPollDelay);
                continue;
            }

            if (!string.Equals(readySession, sessionId, StringComparison.Ordinal))
            {
                if (!WriteArmyReady(sessionId))
                    return false;

                readySession = sessionId;
            }

            if (HasMatchingArmyStart(lines, sessionId))
            {
                if (HasArmyStop(lines, sessionId))
                    return false;

                armySessionId = sessionId;
                return true;
            }

            Bot.Sleep(ArmyPollDelay);
        }

        return false;
    }

    private bool WriteArmyReady(string sessionId) =>
        AppendArmyRecord(
            new[] { "READY", ArmyProtocolVersion, sessionId, armyUsername, armyLaunchToken }
        );

    private Dictionary<string, string>? WaitForArmyReady(string sessionId)
    {
        string previousMissing = string.Empty;
        while (!Bot.ShouldExit && !armyTransportFailed)
        {
            Dictionary<string, string> tokens = new(StringComparer.OrdinalIgnoreCase);
            foreach (string line in ReadArmyLines())
            {
                string[] parts = line.Split('|');
                if (
                    parts.Length != 5
                    || parts[0] != "READY"
                    || parts[1] != ArmyProtocolVersion
                    || !string.Equals(parts[2], sessionId, StringComparison.Ordinal)
                )
                    continue;

                string username = NormalizeArmyUsername(parts[3]);
                if (
                    armyPlayers.Contains(username, StringComparer.OrdinalIgnoreCase)
                    && Guid.TryParseExact(parts[4], "N", out _)
                )
                    tokens[username] = parts[4];
            }

            if (armyPlayers.All(tokens.ContainsKey))
                return tokens;

            string missing = LogArmyNames(
                armyPlayers.Where(player => !tokens.ContainsKey(player))
            );
            if (!string.Equals(missing, previousMissing, StringComparison.Ordinal))
            {
                Core.Logger($"Waiting for Army players: {missing}.", "CoreLoneWolf");
                previousMissing = missing;
            }

            Bot.Sleep(ArmyPollDelay);
        }

        return null;
    }

    private bool HasMatchingArmyStart(string[] lines, string sessionId)
    {
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            string[] parts = lines[index].Split('|');
            if (
                parts.Length != 3 + armyPlayers.Length
                || parts[0] != "START"
                || parts[1] != ArmyProtocolVersion
                || !string.Equals(parts[2], sessionId, StringComparison.Ordinal)
            )
                continue;

            string[] tokens = parts.Skip(3).ToArray();
            return tokens.All(token => Guid.TryParseExact(token, "N", out _))
                && string.Equals(
                    tokens[armyPlayerIndex],
                    armyLaunchToken,
                    StringComparison.Ordinal
                );
        }

        return false;
    }

    private bool RunLeaderArmySync(string stepName)
    {
        long stepId = nextArmyStepId;
        if (
            !AppendArmyRecord(
                new[]
                {
                    "STEP",
                    ArmyProtocolVersion,
                    armySessionId,
                    stepId.ToString(),
                    stepName,
                }
            )
        )
            return false;

        nextArmyStepId++;
        if (!WriteArmyArrived(stepId))
            return false;

        string previousMissing = string.Empty;
        while (!Bot.ShouldExit && !armyTransportFailed)
        {
            string[] lines = ReadArmyLines();
            if (!CanContinueArmySync(lines))
                return false;

            HashSet<string> arrived = GetArmyArrivals(lines, stepId);
            if (armyPlayers.All(arrived.Contains))
            {
                if (
                    !AppendArmyRecord(
                        new[]
                        {
                            "CONTINUE",
                            ArmyProtocolVersion,
                            armySessionId,
                            stepId.ToString(),
                        }
                    )
                )
                    return false;

                lastArmyStepId = stepId;
                return true;
            }

            string missing = LogArmyNames(
                armyPlayers.Where(player => !arrived.Contains(player))
            );
            if (!string.Equals(missing, previousMissing, StringComparison.Ordinal))
            {
                Core.Logger($"Waiting for Army players: {missing}.", "CoreLoneWolf");
                previousMissing = missing;
            }

            Bot.Sleep(ArmyPollDelay);
        }

        return false;
    }

    private bool RunFollowerArmySync(string expectedStepName)
    {
        while (!Bot.ShouldExit && !armyTransportFailed)
        {
            string[] lines = ReadArmyLines();
            if (!CanContinueArmySync(lines))
                return false;

            if (!TryFindNextArmyStep(lines, out long stepId, out string stepName))
            {
                Bot.Sleep(ArmyPollDelay);
                continue;
            }

            if (!string.Equals(stepName, expectedStepName, StringComparison.Ordinal))
            {
                Core.Logger("Army sync step does not match playerOne.", "CoreLoneWolf");
                return false;
            }

            if (!WriteArmyArrived(stepId))
                return false;

            while (!Bot.ShouldExit && !armyTransportFailed)
            {
                string[] continueLines = ReadArmyLines();
                if (!CanContinueArmySync(continueLines))
                    return false;

                if (HasArmyContinue(continueLines, stepId))
                {
                    lastArmyStepId = stepId;
                    return true;
                }

                Bot.Sleep(ArmyPollDelay);
            }
        }

        return false;
    }

    private bool WriteArmyArrived(long stepId) =>
        AppendArmyRecord(
            new[]
            {
                "ARRIVED",
                ArmyProtocolVersion,
                armySessionId,
                stepId.ToString(),
                armyUsername,
            }
        );

    private HashSet<string> GetArmyArrivals(string[] lines, long stepId)
    {
        HashSet<string> arrived = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            string[] parts = line.Split('|');
            if (
                parts.Length != 5
                || parts[0] != "ARRIVED"
                || parts[1] != ArmyProtocolVersion
                || !string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                || !long.TryParse(parts[3], out long recordStepId)
                || recordStepId != stepId
            )
                continue;

            string username = NormalizeArmyUsername(parts[4]);
            if (armyPlayers.Contains(username, StringComparer.OrdinalIgnoreCase))
                arrived.Add(username);
        }

        return arrived;
    }

    private bool TryFindNextArmyStep(
        string[] lines,
        out long nextStepId,
        out string nextStepName
    )
    {
        nextStepId = long.MaxValue;
        nextStepName = string.Empty;

        foreach (string line in lines)
        {
            string[] parts = line.Split('|');
            if (
                parts.Length != 5
                || parts[0] != "STEP"
                || parts[1] != ArmyProtocolVersion
                || !string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                || !long.TryParse(parts[3], out long stepId)
                || stepId <= lastArmyStepId
                || stepId >= nextStepId
                || !IsArmyRecordName(parts[4])
            )
                continue;

            nextStepId = stepId;
            nextStepName = parts[4];
        }

        if (nextStepId != long.MaxValue)
            return true;

        nextStepId = 0;
        return false;
    }

    private bool HasArmyContinue(string[] lines, long stepId)
    {
        foreach (string line in lines)
        {
            string[] parts = line.Split('|');
            if (
                parts.Length == 4
                && parts[0] == "CONTINUE"
                && parts[1] == ArmyProtocolVersion
                && string.Equals(parts[2], armySessionId, StringComparison.Ordinal)
                && long.TryParse(parts[3], out long recordStepId)
                && recordStepId == stepId
            )
                return true;
        }

        return false;
    }

    private bool CanContinueArmySync(string[] lines)
    {
        string? latestSessionId = FindLatestArmyReset(lines);
        if (
            latestSessionId != null
            && !string.Equals(latestSessionId, armySessionId, StringComparison.Ordinal)
        )
        {
            if (!armySessionFailureLogged)
            {
                Core.Logger(
                    "Army sync session was replaced.",
                    "CoreLoneWolf",
                    messageBox: true,
                    stopBot: true
                );
                armySessionFailureLogged = true;
            }

            return false;
        }

        if (HasArmyStop(lines, armySessionId))
        {
            if (!armyStopLogged)
            {
                Core.Logger("Army sync was stopped by playerOne.", "CoreLoneWolf");
                armyStopLogged = true;
            }

            return false;
        }

        return true;
    }

    private static string? FindLatestArmyReset(string[] lines)
    {
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            string[] parts = lines[index].Split('|');
            if (
                parts.Length == 3
                && parts[0] == "RESET"
                && parts[1] == ArmyProtocolVersion
                && Guid.TryParseExact(parts[2], "N", out _)
            )
                return parts[2];
        }

        return null;
    }

    private static bool HasArmyStop(string[] lines, string sessionId)
    {
        foreach (string line in lines)
        {
            string[] parts = line.Split('|');
            if (
                parts.Length == 4
                && parts[0] == "STOP"
                && parts[1] == ArmyProtocolVersion
                && string.Equals(parts[2], sessionId, StringComparison.Ordinal)
                && IsSafeArmyField(parts[3])
            )
                return true;
        }

        return false;
    }

    private bool AppendArmyRecord(IReadOnlyList<string> fields)
    {
        if (fields.Count == 0 || fields.Any(field => !IsSafeArmyField(field)))
        {
            Core.Logger("Army sync record contains invalid data.", "CoreLoneWolf");
            return false;
        }

        string line = string.Join("|", fields);
        while (!Bot.ShouldExit && !armyTransportFailed)
        {
            try
            {
                using FileStream stream = new(
                    armySyncPath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.Read
                );
                using StreamWriter writer = new(stream, new UTF8Encoding(false));
                writer.WriteLine(line);
                LogArmyRecord(fields);
                return true;
            }
            catch (IOException)
            {
                Bot.Sleep(ArmyFileRetryDelay);
            }
            catch (Exception ex)
            {
                SetArmyTransportFailure(ex);
            }
        }

        return false;
    }

    private string[] ReadArmyLines()
    {
        while (!Bot.ShouldExit && !armyTransportFailed)
        {
            try
            {
                return File.Exists(armySyncPath)
                    ? File.ReadAllLines(armySyncPath)
                    : Array.Empty<string>();
            }
            catch (IOException)
            {
                Bot.Sleep(ArmyFileRetryDelay);
            }
            catch (Exception ex)
            {
                SetArmyTransportFailure(ex);
            }
        }

        return Array.Empty<string>();
    }

    private bool ClearArmyFile()
    {
        while (!Bot.ShouldExit && !armyTransportFailed)
        {
            try
            {
                using FileStream stream = new(
                    armySyncPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read
                );
                return true;
            }
            catch (IOException)
            {
                Bot.Sleep(ArmyFileRetryDelay);
            }
            catch (Exception ex)
            {
                SetArmyTransportFailure(ex);
            }
        }

        return false;
    }

    private void LogArmyRecord(IReadOnlyList<string> fields)
    {
        switch (fields[0])
        {
            case "RESET":
                Core.Logger("Army sync reset.", "CoreLoneWolf");
                break;
            case "START":
                Core.Logger("Army sync started.", "CoreLoneWolf");
                break;
            case "STEP" when fields.Count > 4:
                Core.Logger($"Army sync step {fields[4]}.", "CoreLoneWolf");
                break;
            case "CONTINUE":
                Core.Logger("Army sync continuing.", "CoreLoneWolf");
                break;
            case "STOP":
                Core.Logger("Army sync stop sent.", "CoreLoneWolf");
                break;
        }
    }

    private void SetArmyTransportFailure(Exception exception)
    {
        armyTransportFailed = true;
        Bot.Log($"CoreLoneWolf Army sync file access failed: {exception}");
        if (!armyTransportFailureLogged)
        {
            Core.Logger(
                "Army sync file access failed.",
                "CoreLoneWolf",
                messageBox: true,
                stopBot: true
            );
            armyTransportFailureLogged = true;
        }
    }

    private bool RequireArmySession()
    {
        if (!armyInitialized)
        {
            Core.Logger(
                "Army sync has not been initialized.",
                "CoreLoneWolf",
                messageBox: true,
                stopBot: true
            );
            return false;
        }

        if (armySessionStarted && !string.IsNullOrEmpty(armySessionId))
            return true;

        Core.Logger(
            "Army sync session has not started.",
            "CoreLoneWolf",
            messageBox: true,
            stopBot: true
        );
        return false;
    }

    private bool ArmyInitializationFailure(string message)
    {
        Core.Logger(
            message,
            "CoreLoneWolf",
            messageBox: true,
            stopBot: true
        );
        return false;
    }

    private string LogArmyNames(IEnumerable<string> usernames) =>
        string.Join(", ", usernames.Select(LogArmyName));

    private string LogArmyName(string username)
    {
        string normalized = NormalizeArmyUsername(username);
        int index = Array.FindIndex(
            armyPlayers,
            player => string.Equals(player, normalized, StringComparison.OrdinalIgnoreCase)
        );
        return index >= 0 && index < ArmyAliases.Length ? ArmyAliases[index] : "unknownPlayer";
    }

    private void ResetArmyState()
    {
        armyPlayers = Array.Empty<string>();
        armyUsername = string.Empty;
        armySyncPath = string.Empty;
        armyLaunchToken = string.Empty;
        armySessionId = string.Empty;
        armyPlayerIndex = -1;
        armyRoleToAccountIndices = Array.Empty<int>();
        armyRolePreviewIndex = -1;
        nextArmyStepId = 1;
        lastArmyStepId = 0;
        armyInitialized = false;
        armySessionStarted = false;
        armySessionFailureLogged = false;
        armyStopLogged = false;
        armyTransportFailed = false;
        armyTransportFailureLogged = false;
        reportedFightAttempt = 0;
        reportedFightAlive = null;
    }

    private static string NormalizeArmyUsername(string? username) =>
        username?.Trim().ToLowerInvariant() ?? string.Empty;

    private static string NormalizeArmyRecordName(string? name)
    {
        string normalized = name?.Trim().ToUpperInvariant() ?? string.Empty;
        return IsArmyRecordName(normalized) ? normalized : string.Empty;
    }

    private static bool IsArmyRecordName(string name) =>
        name.Length > 0
        && name.All(character =>
            character is >= 'A' and <= 'Z'
            || character is >= '0' and <= '9'
            || character == '_'
        );

    private static bool IsSafeArmyField(string? value) =>
        value != null
        && !value.Contains('|')
        && !value.Contains('\r')
        && !value.Contains('\n')
        && !value.Contains('\0');
}

public enum UltraRunResult
{
    Completed,
    AttemptsExhausted,
    Failed,
}

public enum SkillEngineMode
{
    Simple,
    Strict,
    KingsEcho,
    ArcanaInvoker,
    Shaman,
    LightCasterHealing,
    VoidHighlord,
    ChronoShadowHunterStable,
    ChronoShadowHunterGunslinger,
    ChaosAvengerOptimized,
    ScionOfFlames,
    Guardian,
    ShadowStalkerOfTime,
    ArchFiendNoHealing,
    GreatThief,
    ArchivistOfTime,
    DracoKnight,
    MartialArtist,
    ChaosShaper,
    KathoolAdeptOptimized,
    LichOptimized,
}

public class ClassPreset
{
    public string ClassName { get; set; } = string.Empty;
    public string[] AlternateClassNames { get; set; } = Array.Empty<string>();
    public int[] Skills { get; set; } = Array.Empty<int>();
    public SkillEngineMode SkillMode { get; set; } = SkillEngineMode.Simple;
    public EnhancementType BaseEnhancement { get; set; } = EnhancementType.Lucky;
    public CapeSpecial CapeEnhancement { get; set; } = CapeSpecial.None;
    public HelmSpecial HelmEnhancement { get; set; } = HelmSpecial.None;
    public WeaponSpecial WeaponEnhancement { get; set; } = WeaponSpecial.None;
    public WeaponSpecial[] WeaponEnhancementFallbacks { get; set; } =
        new[] { WeaponSpecial.Valiance, WeaponSpecial.Health_Vamp };
    public string Tonic { get; set; } = string.Empty;
    public string Elixir { get; set; } = string.Empty;
    public string? CombatPotion { get; set; }
}
