using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 需求 7（卡牌显示冷却下限对齐官方 1.0s，消除旧版 90% / 原值 10% 人为锁死）及触类旁通专项回归测试：
/// - Atlatl (12s) / Dam (36s) 等长冷却卡突破 90% 截断直达 1000ms 下限；
/// - 敌方 Fort/Chronobarrier 延长冷却与 One Shot, One Kill 负百分比减益抵消；
/// - 超额平减 + 超额百分比减免双负防反转；
/// - 被动物品 0 CD 绝不被拉升至 1000ms；
/// - TurboFrenzy (500ms 下限) 下 100% CDR 单调性修复；
/// - CaptureSnapshot 同步反映模式级 CooldownReductionPct / CooldownReductionP2Pct；
/// - TooltipFormatter 精确毫秒白名单（PercentCooldownReduction >= 100 不误除 1000）；
/// - PercentChargeReduction / PercentTempoGainCooldownReduction / MechanicSafeAttributeWriter 100% 对齐与 250ms 硬 ICD 隔离。
/// </summary>
public sealed class CooldownOfficialParityTests
{
    private const string AtlatlItemId = "b2681448-9dec-47c7-bb4f-58c51830735d";
    private const string DamItemId = "627ce721-2f70-454d-9aa2-5895ece3e6ee";
    private const string FortItemId = "fb9bc349-bc38-40f4-a67e-a9c580e1e681";
    private const string BaseTempoGainEffectId = "d92f59bc-d092-4fb3-9e4f-e36947314ef5";

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static CardInstance MakeSyntheticItem(
        string id,
        string name,
        Dictionary<string, double>? baseAttrs = null,
        Dictionary<string, AbilityDefinition>? abilities = null,
        Dictionary<string, AuraDefinition>? auras = null,
        LocalizationBlock? localization = null)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = baseAttrs != null
                ? new Dictionary<string, double>(baseAttrs, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = baseAttrs != null
                        ? new Dictionary<string, double>(baseAttrs, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                    AbilityIds = abilities?.Keys.ToList() ?? new List<string>(),
                    AuraIds = auras?.Keys.ToList() ?? new List<string>()
                }
            },
            Abilities = abilities ?? new Dictionary<string, AbilityDefinition>(StringComparer.OrdinalIgnoreCase),
            Auras = auras ?? new Dictionary<string, AuraDefinition>(StringComparer.OrdinalIgnoreCase),
            Localization = localization
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    private static Dictionary<string, AbilityDefinition> MakeSimpleDamageAbility(double damage = 1) => new()
    {
        ["0"] = new AbilityDefinition
        {
            Id = "0",
            ActiveIn = "HandOnly",
            Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
            Action = ParseNode("{\"$type\":\"TActionPlayerDamage\",\"Target\":{\"$type\":\"TTargetPlayerRelative\",\"TargetMode\":\"Opponent\"},\"ReferenceValue\":{\"$type\":\"TFixedValue\",\"Value\":" + damage.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}")
        }
    };

    [Theory]
    [InlineData(90, 1200)]
    [InlineData(92, 1000)]
    [InlineData(100, 1000)]
    [InlineData(150, 1000)]
    public void Atlatl_12s_OfficialAuraCdr_ReachesExactOneSecondFloor_NotTenPercent(int targetDamage, double expectedCooldownMs)
    {
        var atlatlTpl = Repo.GetCard(AtlatlItemId);
        Assert.NotNull(atlatlTpl);

        var p1 = new PlayerState("p1", "Pyg", HeroNames.Pygmalien, initialHealthMax: 2000, unlockedHandSlots: 10);
        var atlatl = new CardInstance(atlatlTpl!, CardTier.Diamond, instanceId: "itm_atlatl");
        Assert.Equal(12000.0, atlatl.BaseAttributes["CooldownMax"]);
        // Diamond Atlatl 基础伤害为 1，用 PermanentAdd 抬至 targetDamage
        atlatl.ModifyAttribute("DamageAmount", "Add", targetDamage - 1, DurationTarget.Permanent);
        Assert.True(p1.Hand.TryPlaceOrShift(atlatl, 0));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 5, hour: 1, repo: Repo);

        Assert.Equal(targetDamage, atlatl.GetAttribute("PercentCooldownReduction"), precision: 3);
        Assert.Equal(expectedCooldownMs, atlatl.GetAttribute("CooldownMax"), precision: 3);
    }

    [Theory]
    [InlineData(90, 3600)]
    [InlineData(95, 1800)]
    [InlineData(98, 1000)]
    [InlineData(100, 1000)]
    [InlineData(130, 1000)]
    public void LongCooldownItem_Dam36s_ScalesPastNinetyPercentAndClampsAtOneSecond(double pctCdr, double expectedCooldownMs)
    {
        var damTpl = Repo.GetCard(DamItemId);
        Assert.NotNull(damTpl);

        var dam = new CardInstance(damTpl!, CardTier.Gold, instanceId: "itm_dam");
        Assert.Equal(36000.0, dam.BaseAttributes["CooldownMax"]);
        dam.ModifyAttribute("PercentCooldownReduction", "Add", pctCdr, DurationTarget.Permanent);

        Assert.Equal(expectedCooldownMs, dam.GetAttribute("CooldownMax"), precision: 3);
    }

    [Fact]
    public void FlatIncrease_DoubleNegativeProtection_And_EnemyCdrDebuffOffset_WorkAccurately()
    {
        // 1. 10s 卡吃敌方 Fort (+2s => FlatCooldownReduction = -2000) 同时叠 100% CDR -> 必须降到 1000ms 而非 1200ms
        var card10s = MakeSyntheticItem("cd_10s_fort", "TenSec", new() { ["CooldownMax"] = 10000 });
        card10s.ModifyAttribute("FlatCooldownReduction", "Subtract", 2000, DurationTarget.Combat);
        card10s.ModifyAttribute("PercentCooldownReduction", "Add", 100, DurationTarget.Permanent);
        Assert.Equal(1000.0, card10s.GetAttribute("CooldownMax"), precision: 3);

        // 2. 4s 卡同时叠超额平减 (+5000ms) 与超额百分比减免 (+150%) -> 绝不负负得正反弹，精确钳底 1000ms
        var doubleNeg = MakeSyntheticItem("cd_double_neg", "DoubleNeg", new() { ["CooldownMax"] = 4000 });
        doubleNeg.ModifyAttribute("FlatCooldownReduction", "Add", 5000, DurationTarget.Combat);
        doubleNeg.ModifyAttribute("PercentCooldownReduction", "Add", 150, DurationTarget.Combat);
        Assert.Equal(1000.0, doubleNeg.GetAttribute("CooldownMax"), precision: 3);
        Assert.Equal(0.0, doubleNeg.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 0.0), precision: 3);

        // 3. 超额平减 (+5000ms) + 负百分比加 CD (-50%) -> 同样钳底 1000ms
        var flatOverNegPct = MakeSyntheticItem("cd_flat_over_neg_pct", "FlatOverNegPct", new() { ["CooldownMax"] = 4000 });
        flatOverNegPct.ModifyAttribute("FlatCooldownReduction", "Add", 5000, DurationTarget.Combat);
        flatOverNegPct.ModifyAttribute("PercentCooldownReduction", "Subtract", 50, DurationTarget.Combat);
        Assert.Equal(1000.0, flatOverNegPct.GetAttribute("CooldownMax"), precision: 3);

        // 4. 超额原始 PercentCooldownReduction (150%) 抵消敌方 One Shot, One Kill (-50%) -> 净 100% -> 1000ms
        var offsetFull = MakeSyntheticItem("cd_offset_150", "OffsetFull", new() { ["CooldownMax"] = 12000 });
        offsetFull.ModifyAttribute("PercentCooldownReduction", "Add", 150, DurationTarget.Permanent);
        offsetFull.ModifyAttribute("PercentCooldownReduction", "Subtract", 50, DurationTarget.Combat);
        Assert.Equal(100.0, offsetFull.GetAttribute("PercentCooldownReduction"), precision: 3);
        Assert.Equal(1000.0, offsetFull.GetAttribute("CooldownMax"), precision: 3);

        // 5. 130% 抵消 -50% -> 净 80% -> 12000 * 20% = 2400ms
        var offsetPartial = MakeSyntheticItem("cd_offset_130", "OffsetPartial", new() { ["CooldownMax"] = 12000 });
        offsetPartial.ModifyAttribute("PercentCooldownReduction", "Add", 130, DurationTarget.Permanent);
        offsetPartial.ModifyAttribute("PercentCooldownReduction", "Subtract", 50, DurationTarget.Combat);
        Assert.Equal(80.0, offsetPartial.GetAttribute("PercentCooldownReduction"), precision: 3);
        Assert.Equal(2400.0, offsetPartial.GetAttribute("CooldownMax"), precision: 3);
    }

    [Fact]
    public void PassiveCards_ZeroOrMissingCooldown_NeverPulledUpToOneSecond()
    {
        var explicitZero = MakeSyntheticItem("passive_zero", "PassiveZero", new() { ["CooldownMax"] = 0 });
        var missingKey = MakeSyntheticItem("passive_missing", "PassiveMissing", new() { ["BuyPrice"] = 2 });

        foreach (var card in new[] { explicitZero, missingKey })
        {
            card.ModifyAttribute("PercentCooldownReduction", "Add", 100, DurationTarget.Permanent);
            card.ModifyAttribute("FlatCooldownReduction", "Add", 5000, DurationTarget.Combat);

            Assert.Equal(0.0, card.GetAttribute("CooldownMax"), precision: 3);
            Assert.Equal(0.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 1000.0), precision: 3);
            Assert.Equal(0.0, card.GetAttributeWithCooldownFloor("CooldownMax", minCooldownFloorMs: 500.0), precision: 3);
            Assert.False(card.HasActiveCooldown);
        }
    }

    [Fact]
    public void TurboFrenzy_500msFloor_100PercentCdrIsMonotonic_AndNeverBouncesTo650ms()
    {
        var p1 = new PlayerState("p1", "Runner", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "Dummy", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);

        var card100 = MakeSyntheticItem("turbo_100pct", "Turbo100", new() { ["CooldownMax"] = 12000 }, MakeSimpleDamageAbility(1));
        card100.ModifyAttribute("PercentCooldownReduction", "Add", 100, DurationTarget.Permanent);

        var card95 = MakeSyntheticItem("turbo_95pct", "Turbo95", new() { ["CooldownMax"] = 12000 }, MakeSimpleDamageAbility(1));
        card95.ModifyAttribute("PercentCooldownReduction", "Add", 95, DurationTarget.Permanent);

        Assert.True(p1.Hand.TryPlaceOrShift(card100, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(card95, 1));

        var mods = new CombatModifiers
        {
            CooldownReductionPct = 0.35,
            MinCooldownFloorMs = 500,
            MaxDurationMsOverride = 2_600,
            SandstormEnabled = false
        };

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 7001, combatType: "PVP", recordTimeline: true, recordEvents: true, syncPermanentChanges: false, modifiers: mods);

        var fires100 = res.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == card100.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();
        var fires95 = res.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == card95.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();

        // 100% CDR 卡必须与 95% CDR 卡同样单调落底至 500ms（timeMs=0 起首帧推进 50ms，故精确开火帧为 450/950/1450/1950/2450 共 5 次，绝不反弹至 650ms）
        Assert.Equal(5, fires100.Count);
        Assert.Equal(fires95.Count, fires100.Count);
        Assert.Equal(new[] { 450, 950, 1450, 1950, 2450 }, fires100);

        var snapMid = res.Timeline.First(t => t.TimeMs == 200);
        var frame100 = snapMid.Cards.Single(c => c.InstanceId == card100.InstanceId);
        Assert.Equal(500, frame100.CooldownMaxMs);
        Assert.InRange(frame100.Progress01, 0.45f, 0.55f);
    }

    [Fact]
    public void CaptureSnapshot_ReflectsModeCooldownReductionPct_AndP2EnemyCdr_WhileKeepingPassiveZero()
    {
        var p1 = new PlayerState("p1", "Player", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "Enemy", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);

        var p1Active = MakeSyntheticItem("snap_p1_act", "P1Act", new() { ["CooldownMax"] = 4000 }, MakeSimpleDamageAbility(1));
        var p1Passive = MakeSyntheticItem("snap_p1_pas", "P1Pas", new() { ["BuyPrice"] = 4 });
        var p2Active = MakeSyntheticItem("snap_p2_act", "P2Act", new() { ["CooldownMax"] = 4000 }, MakeSimpleDamageAbility(1));

        Assert.True(p1.Hand.TryPlaceOrShift(p1Active, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(p1Passive, 1));
        Assert.True(p2.Hand.TryPlaceOrShift(p2Active, 0));

        // P1: -25% => 3000ms；P2: -(25%+25%)=-50% => 2000ms
        var mods = new CombatModifiers
        {
            CooldownReductionPct = 0.25,
            CooldownReductionP2Pct = 0.25,
            MinCooldownFloorMs = 1000,
            MaxDurationMsOverride = 3_500,
            SandstormEnabled = false
        };

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 7002, combatType: "PVP", recordTimeline: true, recordEvents: true, syncPermanentChanges: false, modifiers: mods);

        int p1FirstFire = res.Events.First(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == p1Active.InstanceId).TimeMs;
        int p2FirstFire = res.Events.First(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == p2Active.InstanceId).TimeMs;
        // 0-indexed 50ms 帧：3000ms 周期在第 60 tick (t=2950ms) 开火，2000ms 周期在第 40 tick (t=1950ms) 开火
        Assert.Equal(2950, p1FirstFire);
        Assert.Equal(1950, p2FirstFire);

        var snap950 = res.Timeline.First(t => t.TimeMs == 950);
        var p1FrameAt950 = snap950.Cards.Single(c => c.InstanceId == p1Active.InstanceId);
        var p1PasFrameAt950 = snap950.Cards.Single(c => c.InstanceId == p1Passive.InstanceId);
        var p2FrameAt950 = snap950.Cards.Single(c => c.InstanceId == p2Active.InstanceId);

        Assert.Equal(3000, p1FrameAt950.CooldownMaxMs);
        Assert.Equal(0, p1PasFrameAt950.CooldownMaxMs);
        Assert.Equal(2000, p2FrameAt950.CooldownMaxMs);
        // t=950ms（累计推进 1000ms）时 P2 实际周期 2000ms，读条精确走到 50%（而非旧版的 25%）
        Assert.InRange(p2FrameAt950.Progress01, 0.49f, 0.51f);

        var snap1450 = res.Timeline.First(t => t.TimeMs == 1450);
        var p1FrameAt1450 = snap1450.Cards.Single(c => c.InstanceId == p1Active.InstanceId);
        // t=1450ms（累计推进 1500ms）时 P1 实际周期 3000ms，读条精确走到 50%（而非旧版的 37.5%）
        Assert.InRange(p1FrameAt1450.Progress01, 0.49f, 0.51f);
    }

    [Fact]
    public void TooltipFormatter_DoesNotDividePercentCooldownReductionBy1000_WhilePreservingDurationMsConversion()
    {
        var atlatlTpl = Repo.GetCard(AtlatlItemId);
        Assert.NotNull(atlatlTpl);
        var fortTpl = Repo.GetCard(FortItemId);
        Assert.NotNull(fortTpl);

        var p1 = new PlayerState("p1", "Pyg", HeroNames.Pygmalien, initialHealthMax: 2000, unlockedHandSlots: 10);
        var atlatl = new CardInstance(atlatlTpl!, CardTier.Diamond, instanceId: "tt_atlatl");
        atlatl.ModifyAttribute("DamageAmount", "Add", 119, DurationTarget.Permanent); // Damage = 120 -> Aura CDR = 120%
        Assert.True(p1.Hand.TryPlaceOrShift(atlatl, 0));
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, day: 6, hour: 1, repo: Repo);

        var ctx = new RuleExecutionContext(Repo, RuleScope.OutOfCombat, p1, null, new Random(1)) { SelfCard = atlatl };

        // 1. 校验 {aura.1}（Atlatl 光环 AttributeType=PercentCooldownReduction, val=120）与 {attr.PercentCooldownReduction} / {item.PercentCooldownReduction}
        var probe = MakeSyntheticItem(
            "tt_probe",
            "Probe",
            baseAttrs: new() { ["CooldownMax"] = 12000, ["PercentCooldownReduction"] = 120, ["CooldownDisabled"] = 1 },
            auras: new()
            {
                ["1"] = new AuraDefinition
                {
                    Id = "1",
                    ActiveIn = "HandOnly",
                    Action = ParseNode("""{"$type":"TAuraActionCardModifyAttribute","AttributeType":"PercentCooldownReduction","Operation":"Add","Value":{"$type":"TFixedValue","Value":120.0},"Target":{"$type":"TTargetCardSelf"}}""")
                }
            },
            localization: new LocalizationBlock
            {
                Tooltips = new List<TooltipEntry>
                {
                    new() { TooltipType = "Passive", Content = new LocalizedText { Text = "CDR={aura.1}% ATTR={attr.PercentCooldownReduction}% ITEM={item.PercentCooldownReduction}% CD={item.CooldownMax} DIS={attr.CooldownDisabled}" } }
                }
            });

        var rendered = TooltipFormatter.FormatTooltips(probe, ctx, localization: null);
        Assert.Single(rendered);
        Assert.Contains("CDR=120%", rendered[0]);
        Assert.Contains("ATTR=120%", rendered[0]);
        Assert.Contains("ITEM=120%", rendered[0]);
        Assert.Contains("CD=1s", rendered[0]);
        Assert.Contains("DIS=1", rendered[0]);
        Assert.DoesNotContain("0.12", rendered[0]);

        // 2. 校验真实 Fort 光环（AttributeType=FlatCooldownReduction, val=2000）仍正常换算为 2 秒
        var fort = new CardInstance(fortTpl!, CardTier.Gold, instanceId: "tt_fort");
        var fortLines = TooltipFormatter.FormatTooltips(fort, new RuleExecutionContext(Repo, RuleScope.OutOfCombat, p1, null, new Random(1)) { SelfCard = fort }, localization: null);
        Assert.True(fortLines.Count > 0);
        Assert.DoesNotContain(fortLines, l => l.Contains("2000"));
    }

    [Fact]
    public void PercentChargeReduction_MechanicWriter_And_TempoGainCdr_AlignTo100PercentAndRespectSuppression()
    {
        // 1. PercentChargeReduction = 100% 应完全抵消充能（不再残留 10%）
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Dooley, initialHealthMax: 5000, unlockedHandSlots: 10);

        var targetItem = MakeSyntheticItem("chg_target", "ChargeTarget", new() { ["CooldownMax"] = 5000, ["PercentChargeReduction"] = 100 }, MakeSimpleDamageAbility(1));
        var charger = MakeSyntheticItem("chg_source", "Charger", new() { ["CooldownMax"] = 0 }, new()
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                Action = ParseNode("""{"$type":"TActionCardCharge","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand"},"Value":{"$type":"TFixedValue","Value":4000.0}}""")
            }
        });
        Assert.True(p1.Hand.TryPlaceOrShift(targetItem, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(charger, 1));

        var sim = CombatSimulator.Simulate(Repo, p1, p2, seed: 7003, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 5500, SandstormEnabled = false });

        Assert.DoesNotContain(sim.Events, e => e.Type == CombatEventType.ChargeApplied && e.TargetCardInstanceId == targetItem.InstanceId);
        int firstFire = sim.Events.First(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == targetItem.InstanceId).TimeMs;
        Assert.Equal(4950, firstFire);

        // 2. AbilityExecutor 独立直跑路径（OnChargeApplied == null）同样遵守 100% 充能减免
        var directCard = MakeSyntheticItem("chg_direct", "DirectTarget", new() { ["CooldownMax"] = 5000, ["PercentChargeReduction"] = 100 });
        var directP = new PlayerState("dp", "DP", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
        Assert.True(directP.Hand.TryPlaceOrShift(directCard, 0));
        var execCtx = new RuleExecutionContext(Repo, RuleScope.InCombat, directP, null, new Random(1)) { SelfCard = directCard };
        AbilityExecutor.ExecuteAction(
            ParseNode("""{"$type":"TActionCardCharge","Target":{"$type":"TTargetCardSelf"},"Value":{"$type":"TFixedValue","Value":4000.0}}"""),
            directCard, execCtx);
        Assert.Equal(0, directCard.CooldownProgressMs);

        // 3. MechanicSafeAttributeWriter 允许 PercentCooldownReduction 写至 100% 并把 20s 卡钳底至 1000ms
        Assert.Equal(100.0, MechanicSafeAttributeWriter.MaxPercentCooldownReduction);
        var longCard = MakeSyntheticItem("mech_20s", "LongCard", new() { ["CooldownMax"] = 20000 });
        var wr = MechanicSafeAttributeWriter.ApplyCardAttribute(longCard, "PercentCooldownReduction", "Add", 150, DurationTarget.Permanent);
        Assert.True(wr.Applied);
        Assert.Equal(100.0, longCard.GetAttribute("PercentCooldownReduction"), precision: 3);
        Assert.Equal(1000.0, longCard.GetAttribute("CooldownMax"), precision: 3);

        // 4. TempoGainCooldownReduction 100% 在无压制时落底 100ms，但在 -1e15 官方压制下绝不被绕过
        var tempoSuppressedP1 = new PlayerState("tp1", "TP1", HeroNames.Hero8, initialHealthMax: 5000, unlockedHandSlots: 10);
        var tempoSuppressedP2 = new PlayerState("tp2", "TP2", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var baseTempoTpl = Repo.GetCard(BaseTempoGainEffectId);
        if (baseTempoTpl != null)
        {
            tempoSuppressedP1.PlayerEffects.Add(new CardInstance(baseTempoTpl, CardTier.Bronze, instanceId: "pe_tempo"));
            tempoSuppressedP1.Attributes["PercentTempoGainCooldownReduction"] = 100.0;
            // 无 Tempo 系统卡时 Base Tempo Gain Cooldown Effect 施加 -1e15 抑制，即便 100% CDR 也不得自然获 Tempo
            var tempoSim = CombatSimulator.Simulate(Repo, tempoSuppressedP1, tempoSuppressedP2, seed: 7004, combatType: "PVP", recordTimeline: true, recordEvents: false, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 2500, SandstormEnabled = false });
            Assert.All(tempoSim.Timeline, t => Assert.Equal(0, t.P1Tempo));
        }
    }

    [Fact]
    public void OfficialCombatIcd_250ms_RemainsDecoupledFromOneSecondDisplayCooldownFloor()
    {
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Pygmalien, initialHealthMax: 5000, unlockedHandSlots: 10);

        // 12s 卡叠 100% CDR -> 显示 CD 降至 1000ms，同时自开火给自己充能 1000ms，必须受 250ms 硬 ICD 节流（绝不 0ms 瞬爆）
        var loopCard = MakeSyntheticItem("icd_probe", "IcdProbe", new() { ["CooldownMax"] = 12000 }, new()
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                Action = ParseNode("""
                {
                  "$type": "TActionAnd",
                  "Actions": [
                    { "$type": "TActionPlayerDamage", "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Opponent" }, "ReferenceValue": { "$type": "TFixedValue", "Value": 1.0 } },
                    { "$type": "TActionCardCharge", "Target": { "$type": "TTargetCardSelf" }, "Value": { "$type": "TFixedValue", "Value": 1000.0 } }
                  ]
                }
                """)
            }
        });
        loopCard.ModifyAttribute("PercentCooldownReduction", "Add", 100, DurationTarget.Permanent);
        Assert.Equal(1000.0, loopCard.GetAttribute("CooldownMax"), precision: 3);
        Assert.True(p1.Hand.TryPlaceOrShift(loopCard, 0));

        var res = CombatSimulator.Simulate(Repo, p1, p2, seed: 7005, combatType: "PVP", recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 2000, SandstormEnabled = false });

        var fireTimes = res.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == loopCard.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();

        Assert.True(fireTimes.Count >= 2, "1s 显示 CD + 自充能应在 2000ms 内多次开火");
        Assert.Equal(950, fireTimes[0]);
        for (int i = 1; i < fireTimes.Count; i++)
        {
            Assert.True(fireTimes[i] - fireTimes[i - 1] >= Repo.GameMode.CombatSimEffectDelay,
                $"两次开火间隔 {fireTimes[i] - fireTimes[i - 1]}ms 低于官方硬 ICD {Repo.GameMode.CombatSimEffectDelay}ms");
        }
    }
}
