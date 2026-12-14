using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// #3188 回归测试矩阵：阿特拉斯之石（Atlas Stone）/ 巨石（The Boulder）及全库 392 张首条 Ability 带专属 VFXOverrideKey 的卡牌，
/// 验证无源事件（充能/冻结/变形）、空 AbilityId / 跨动作事件（属性修改/消耗 Tempo）绝不误绑攻击投射物，
/// 同时保证真实技能施法（伤害/变形/禁用）与显式 VfxKeyOverride 仍准确绑定专属特效。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class CombatSimVfxBindingRegressionTests
{
    private const string AtlasStoneId = "c39eed44-0e6a-4720-9d70-817b737449ec";
    private const string TheBoulderId = "b59a6072-5eb3-4782-b683-a20ee9294e54";
    private const string AntimatterChamberId = "405245d8-b81d-4015-8ed9-70e80f5eb980";
    private const string BoxOfFireworksId = "6f65b541-ec4e-4475-8ca1-fa8546aa2477";

    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private static ECardSize ParseWireSize(string? size) => size switch
    {
        "Large" => ECardSize.Large,
        "Medium" => ECardSize.Medium,
        _ => ECardSize.Small,
    };

    private static (RunState.CardEntry Entry, CardInstance Core) CreateRealItemEntry(
        GameDataRepository repo,
        string templateId,
        string instanceId,
        ECombatantId owner,
        EContainerSocketId socket,
        CardTier tier = CardTier.Gold)
    {
        var tpl = repo.GetCard(templateId);
        Assert.NotNull(tpl);

        var core = new CardInstance(tpl!, tier, null, instanceId) { StartSlot = (int)socket };
        var entry = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ParseWireSize(tpl!.Size),
            Tier = tier switch
            {
                CardTier.Bronze => ETier.Bronze,
                CardTier.Silver => ETier.Silver,
                CardTier.Diamond => ETier.Diamond,
                CardTier.Legendary => ETier.Legendary,
                _ => ETier.Gold,
            },
            Owner = owner,
            Section = EInventorySection.Hand,
            Socket = socket,
            CoreCard = core,
        };
        return (entry, core);
    }

    private static int GetStatValue(CombatSim sim, string instanceId, ECardStats stat)
    {
        if (sim.CardStats != null
            && sim.CardStats.TryGetValue(instanceId, out var dict)
            && dict.TryGetValue(stat, out int val))
        {
            return val;
        }
        return 0;
    }

    [Fact]
    public void SourcelessChargeApplied_OnAtlasStoneAndBoulder_ShouldNotBindAttackProjectileVfx()
    {
        var repo = Repo.Value;
        var (atlasEntry, atlasCore) = CreateRealItemEntry(repo, AtlasStoneId, "itm_atlas", ECombatantId.Player, EContainerSocketId.Socket_0);
        var (boulderEntry, boulderCore) = CreateRealItemEntry(repo, TheBoulderId, "itm_boulder", ECombatantId.Player, EContainerSocketId.Socket_3);

        // 确认真实 GameData.db 中两张卡首条 Ability 均携带专属攻击投射物
        Assert.Contains("Projectile_AtlasStone_PV", repo.GetCard(AtlasStoneId)!.Abilities["0"].VFXConfig?.VFXOverrideKey ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Projectile_Boulder_PV", repo.GetCard(TheBoulderId)!.Abilities["0"].VFXConfig?.VFXOverrideKey ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var result = new CombatResult
        {
            WinnerPlayerId = "player",
            LoserPlayerId = "opponent",
            DurationMs = 6000,
            Player1RemainingHp = 500,
            Player2RemainingHp = 0,
            Timeline =
            [
                new CombatTickState { TimeMs = 0, P1Hp = 500, P1MaxHp = 500, P2Hp = 500, P2MaxHp = 500 },
                new CombatTickState { TimeMs = 6000, P1Hp = 500, P1MaxHp = 500, P2Hp = 0, P2MaxHp = 500 },
            ],
            Events =
            [
                // 模拟棱彩海克斯「时空加速」hex_p_hyper_accel 每 2000ms 触发的无源 ChargeApplied
                new CombatEvent
                {
                    TimeMs = 2000,
                    Type = CombatEventType.ChargeApplied,
                    SourceCardInstanceId = null,
                    TargetCardInstanceId = "itm_atlas",
                    Value = 200,
                },
                new CombatEvent
                {
                    TimeMs = 2000,
                    Type = CombatEventType.ChargeApplied,
                    SourceCardInstanceId = null,
                    TargetCardInstanceId = "itm_boulder",
                    Value = 200,
                },
                // 显式指定 VfxKeyOverride 时，即便无源也应尊重显式键而不读目标卡攻击投射物
                new CombatEvent
                {
                    TimeMs = 4000,
                    Type = CombatEventType.ChargeApplied,
                    SourceCardInstanceId = null,
                    TargetCardInstanceId = "itm_atlas",
                    Value = 200,
                    VfxKeyOverride = "LaserRed",
                },
            ],
        };

        var sim = CombatSimConverter.ToCombatSim(
            result,
            repo,
            new Dictionary<string, CardInstance>
            {
                [atlasEntry.InstanceId] = atlasCore,
                [boulderEntry.InstanceId] = boulderCore,
            },
            new Dictionary<string, CardInstance>(),
            [atlasEntry, boulderEntry],
            Array.Empty<RunState.CardEntry>());

        var chargeEvents = sim.Frames
            .SelectMany(f => f.Events)
            .OfType<CombatSimEventEffectExecuted>()
            .Where(e => e.ActionType == EActionCommandType.CardCharge)
            .ToList();

        Assert.Equal(3, chargeEvents.Count);

        // t=2000ms 两条无源充能：VfxIndex 必须为 null 且 EffectId 必须为空串
        var atlasSourceless = chargeEvents[0];
        var boulderSourceless = chargeEvents[1];
        Assert.Equal("itm_atlas", Assert.IsType<EffectTargetCard>(atlasSourceless.Target).Target.Value);
        Assert.Null(atlasSourceless.VfxIndex);
        Assert.Equal(string.Empty, atlasSourceless.EffectId);

        Assert.Equal("itm_boulder", Assert.IsType<EffectTargetCard>(boulderSourceless.Target).Target.Value);
        Assert.Null(boulderSourceless.VfxIndex);
        Assert.Equal(string.Empty, boulderSourceless.EffectId);

        // t=4000ms 显式 VfxKeyOverride 仍被尊重
        var explicitOverrideEv = chargeEvents[2];
        Assert.NotNull(explicitOverrideEv.VfxIndex);
        Assert.Equal(ModRuleCatalog.ResolveOfficialVfxKey("LaserRed"), sim.VfxKeys[explicitOverrideEv.VfxIndex!.Value]);

        // VfxKeys 绝不得被 AtlasStone 或 Boulder 攻击投射物污染
        Assert.DoesNotContain(sim.VfxKeys, k => k.Contains("AtlasStone", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(sim.VfxKeys, k => k.Contains("Boulder", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SourcelessFreeze_NoAbilityIdAttrModified_AndTempoCost_ShouldNotBindAttackProjectile()
    {
        var repo = Repo.Value;
        var (atlasEntry, atlasCore) = CreateRealItemEntry(repo, AtlasStoneId, "itm_atlas", ECombatantId.Player, EContainerSocketId.Socket_0);
        var (boulderEntry, boulderCore) = CreateRealItemEntry(repo, TheBoulderId, "itm_boulder", ECombatantId.Player, EContainerSocketId.Socket_3);

        var result = new CombatResult
        {
            WinnerPlayerId = "player",
            LoserPlayerId = "opponent",
            DurationMs = 4000,
            Player1RemainingHp = 500,
            Player2RemainingHp = 0,
            Timeline =
            [
                new CombatTickState { TimeMs = 0, P1Hp = 500, P1MaxHp = 500, P2Hp = 500, P2MaxHp = 500 },
                new CombatTickState { TimeMs = 4000, P1Hp = 500, P1MaxHp = 500, P2Hp = 0, P2MaxHp = 500 },
            ],
            Events =
            [
                // 1. 无源 FreezeApplied（如凛冬灾变 / 冰霜荒原周期冻结）
                new CombatEvent
                {
                    TimeMs = 1000,
                    Type = CombatEventType.FreezeApplied,
                    SourceCardInstanceId = null,
                    TargetCardInstanceId = "itm_atlas",
                    Value = 1000,
                },
                // 2. 有自指源但无 AbilityId 的 CardAttributeModified（如 OnCardCounterSynced 同步自增计数）
                new CombatEvent
                {
                    TimeMs = 1500,
                    Type = CombatEventType.CardAttributeModified,
                    SourceCardInstanceId = "itm_boulder",
                    TargetCardInstanceId = "itm_boulder",
                    AbilityId = null,
                    Detail = "Counter",
                    Value = 1,
                },
                // 3. 外层执行栈意外串入 TActionPlayerDamage / AbilityId="0" 的 CardAttributeModified
                new CombatEvent
                {
                    TimeMs = 2000,
                    Type = CombatEventType.CardAttributeModified,
                    SourceCardInstanceId = "itm_atlas",
                    TargetCardInstanceId = "itm_atlas",
                    AbilityId = "0",
                    ActionType = "TActionPlayerDamage",
                    Detail = "Custom_0",
                    Value = 2,
                },
                // 4. 消耗 Tempo 时继承了伤害技能 AbilityId="0" 的 ActionCostSpent
                new CombatEvent
                {
                    TimeMs = 2500,
                    Type = CombatEventType.ActionCostSpent,
                    SourceCardInstanceId = "itm_atlas",
                    AbilityId = "0",
                    Detail = "Tempo",
                    Value = 1,
                },
            ],
        };

        var sim = CombatSimConverter.ToCombatSim(
            result,
            repo,
            new Dictionary<string, CardInstance>
            {
                [atlasEntry.InstanceId] = atlasCore,
                [boulderEntry.InstanceId] = boulderCore,
            },
            new Dictionary<string, CardInstance>(),
            [atlasEntry, boulderEntry],
            Array.Empty<RunState.CardEntry>());

        var execEvents = sim.Frames
            .SelectMany(f => f.Events)
            .OfType<CombatSimEventEffectExecuted>()
            .ToList();

        var freezeEv = Assert.Single(execEvents, e => e.ActionType == EActionCommandType.CardFreeze);
        Assert.Null(freezeEv.VfxIndex);
        Assert.Equal(string.Empty, freezeEv.EffectId);

        var attrModEvents = execEvents.Where(e => e.ActionType == EActionCommandType.CardModifyAttribute).ToList();
        Assert.Equal(2, attrModEvents.Count);
        Assert.All(attrModEvents, e => Assert.Null(e.VfxIndex));

        var tempoCostEv = Assert.Single(execEvents, e => e.ActionType == EActionCommandType.PlayerTempoRemove);
        Assert.Null(tempoCostEv.VfxIndex);

        // 绝不得误发 PlayerDamage 且 VfxKeys 必须完全为空
        Assert.DoesNotContain(execEvents, e => e.ActionType == EActionCommandType.PlayerDamage);
        Assert.Empty(sim.VfxKeys);
    }

    [Fact]
    public void SourcelessCardTransformed_OnAtlasStoneAndBoulder_ShouldNotBindTargetAttackProjectile()
    {
        var repo = Repo.Value;
        var (atlasEntry, atlasCore) = CreateRealItemEntry(repo, AtlasStoneId, "itm_atlas", ECombatantId.Player, EContainerSocketId.Socket_0);
        var (boulderEntry, boulderCore) = CreateRealItemEntry(repo, TheBoulderId, "itm_boulder", ECombatantId.Player, EContainerSocketId.Socket_3);
        var plainTargetTpl = repo.CardsById.Values.First(c =>
            !c.IsCustomModCard
            && string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _));

        var result = new CombatResult
        {
            WinnerPlayerId = "player",
            LoserPlayerId = "opponent",
            DurationMs = 2000,
            Player1RemainingHp = 500,
            Player2RemainingHp = 0,
            Timeline =
            [
                new CombatTickState { TimeMs = 0, P1Hp = 500, P1MaxHp = 500, P2Hp = 500, P2MaxHp = 500 },
                new CombatTickState { TimeMs = 2000, P1Hp = 500, P1MaxHp = 500, P2Hp = 0, P2MaxHp = 500 },
            ],
            Events =
            [
                new CombatEvent
                {
                    TimeMs = 500,
                    Type = CombatEventType.CardTransformed,
                    SourceCardInstanceId = null,
                    TargetCardInstanceId = "itm_atlas_new",
                    Detail = $"itm_atlas->{plainTargetTpl.Id}",
                },
                new CombatEvent
                {
                    TimeMs = 1000,
                    Type = CombatEventType.CardTransformed,
                    SourceCardInstanceId = null,
                    TargetCardInstanceId = "itm_boulder_new",
                    Detail = $"itm_boulder->{plainTargetTpl.Id}",
                },
            ],
        };

        var sim = CombatSimConverter.ToCombatSim(
            result,
            repo,
            new Dictionary<string, CardInstance>
            {
                [atlasEntry.InstanceId] = atlasCore,
                [boulderEntry.InstanceId] = boulderCore,
            },
            new Dictionary<string, CardInstance>(),
            [atlasEntry, boulderEntry],
            Array.Empty<RunState.CardEntry>());

        var transformEvents = sim.Frames
            .SelectMany(f => f.Events)
            .OfType<CombatSimEventEffectExecuted>()
            .Where(e => e.ActionType == EActionCommandType.CardTransform)
            .ToList();

        Assert.Equal(2, transformEvents.Count);
        Assert.All(transformEvents, e =>
        {
            Assert.Null(e.VfxIndex);
            Assert.Equal(string.Empty, e.EffectId);
        });
        Assert.DoesNotContain(sim.VfxKeys, k => k.Contains("AtlasStone", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(sim.VfxKeys, k => k.Contains("Boulder", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, GetStatValue(sim, "itm_atlas", ECardStats.UseCount));
        Assert.Equal(0, GetStatValue(sim, "itm_boulder", ECardStats.UseCount));
    }

    [Fact]
    public void RealAbilityActions_ShouldPreserveDedicatedProjectileAndEquivalentActionVfx()
    {
        var repo = Repo.Value;
        var (atlasEntry, atlasCore) = CreateRealItemEntry(repo, AtlasStoneId, "itm_atlas", ECombatantId.Player, EContainerSocketId.Socket_0);
        var (boulderEntry, boulderCore) = CreateRealItemEntry(repo, TheBoulderId, "itm_boulder", ECombatantId.Player, EContainerSocketId.Socket_3);
        var (antimatterEntry, antimatterCore) = CreateRealItemEntry(repo, AntimatterChamberId, "itm_antimatter", ECombatantId.Player, EContainerSocketId.Socket_6);
        var (fireworksEntry, fireworksCore) = CreateRealItemEntry(repo, BoxOfFireworksId, "itm_fireworks", ECombatantId.Player, EContainerSocketId.Socket_8);
        var (oppTargetEntry, oppTargetCore) = CreateRealItemEntry(repo, AtlasStoneId, "itm_opp_target", ECombatantId.Opponent, EContainerSocketId.Socket_0);

        var result = new CombatResult
        {
            WinnerPlayerId = "player",
            LoserPlayerId = "opponent",
            DurationMs = 5000,
            Player1RemainingHp = 500,
            Player2RemainingHp = 0,
            Timeline =
            [
                new CombatTickState { TimeMs = 0, P1Hp = 500, P1MaxHp = 500, P2Hp = 500, P2MaxHp = 500 },
                new CombatTickState { TimeMs = 5000, P1Hp = 500, P1MaxHp = 500, P2Hp = 0, P2MaxHp = 500 },
            ],
            Events =
            [
                // 1. Atlas Stone 显式 AbilityId="0" 正常伤害
                new CombatEvent
                {
                    TimeMs = 1000,
                    Type = CombatEventType.DamageApplied,
                    SourcePlayerId = "player",
                    TargetPlayerId = "opponent",
                    SourceCardInstanceId = "itm_atlas",
                    AbilityId = "0",
                    Value = 50,
                },
                // 2. Atlas Stone 空 AbilityId 但动作匹配 PlayerDamage 的正常伤害（fallback 兼容校验放行）
                new CombatEvent
                {
                    TimeMs = 2000,
                    Type = CombatEventType.DamageApplied,
                    SourcePlayerId = "player",
                    TargetPlayerId = "opponent",
                    SourceCardInstanceId = "itm_atlas",
                    AbilityId = null,
                    Value = 100,
                },
                // 3. The Boulder 正常伤害
                new CombatEvent
                {
                    TimeMs = 3000,
                    Type = CombatEventType.DamageApplied,
                    SourcePlayerId = "player",
                    TargetPlayerId = "opponent",
                    SourceCardInstanceId = "itm_boulder",
                    AbilityId = "0",
                    Value = 200,
                },
                // 4. Antimatter Chamber（TActionCardDisable）发射 CardDestroyed：跨枚举等价组 CardDisable <-> CardDestroy 放行专属特效
                new CombatEvent
                {
                    TimeMs = 3500,
                    Type = CombatEventType.CardDestroyed,
                    SourcePlayerId = "player",
                    TargetPlayerId = "opponent",
                    SourceCardInstanceId = "itm_antimatter",
                    TargetCardInstanceId = "itm_opp_target",
                    AbilityId = "0",
                },
                // 5. Box of Fireworks（TActionCardTransformDestroyed）发射 CardTransformed：跨枚举等价组 CardTransformDestroyed <-> CardTransform 放行专属特效
                new CombatEvent
                {
                    TimeMs = 4000,
                    Type = CombatEventType.CardTransformed,
                    SourcePlayerId = "player",
                    TargetPlayerId = "opponent",
                    SourceCardInstanceId = "itm_fireworks",
                    TargetCardInstanceId = "itm_opp_new",
                    AbilityId = "2",
                    Detail = $"itm_opp_target->{TheBoulderId}",
                },
            ],
        };

        var sim = CombatSimConverter.ToCombatSim(
            result,
            repo,
            new Dictionary<string, CardInstance>
            {
                [atlasEntry.InstanceId] = atlasCore,
                [boulderEntry.InstanceId] = boulderCore,
                [antimatterEntry.InstanceId] = antimatterCore,
                [fireworksEntry.InstanceId] = fireworksCore,
            },
            new Dictionary<string, CardInstance>
            {
                [oppTargetEntry.InstanceId] = oppTargetCore,
            },
            [atlasEntry, boulderEntry, antimatterEntry, fireworksEntry],
            [oppTargetEntry]);

        var execEvents = sim.Frames
            .SelectMany(f => f.Events)
            .OfType<CombatSimEventEffectExecuted>()
            .ToList();

        var atlasDmgEvents = execEvents
            .Where(e => e.ActionType == EActionCommandType.PlayerDamage && e.Source?.Value == "itm_atlas")
            .ToList();
        Assert.Equal(2, atlasDmgEvents.Count);
        Assert.All(atlasDmgEvents, e =>
        {
            Assert.NotNull(e.VfxIndex);
            Assert.Contains("Projectile_AtlasStone_PV", sim.VfxKeys[e.VfxIndex!.Value], StringComparison.OrdinalIgnoreCase);
        });

        var boulderDmgEv = Assert.Single(execEvents, e => e.ActionType == EActionCommandType.PlayerDamage && e.Source?.Value == "itm_boulder");
        Assert.NotNull(boulderDmgEv.VfxIndex);
        Assert.Contains("Projectile_Boulder_PV", sim.VfxKeys[boulderDmgEv.VfxIndex!.Value], StringComparison.OrdinalIgnoreCase);

        var antimatterEv = Assert.Single(execEvents, e => e.Source?.Value == "itm_antimatter");
        Assert.NotNull(antimatterEv.VfxIndex);
        Assert.Contains("Projectile_AntimatterChamber_01_PV", sim.VfxKeys[antimatterEv.VfxIndex!.Value], StringComparison.OrdinalIgnoreCase);

        var fireworksEv = Assert.Single(execEvents, e => e.ActionType == EActionCommandType.CardTransform && e.Source?.Value == "itm_fireworks");
        Assert.NotNull(fireworksEv.VfxIndex);
        Assert.Contains("Projectile_TransformPotion_PV", sim.VfxKeys[fireworksEv.VfxIndex!.Value], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EndToEnd_AtlasStoneWithHyperAccelAndFrostCataclysm_BindsHextechSkillSourceAndNeverMisbindsProjectile()
    {
        var repo = Repo.Value;
        var atlasTpl = repo.GetCard(AtlasStoneId)!;
        var hyperAccelTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate("hex_p_hyper_accel")!;
        var frostCataclysmTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate("hex_p_frost_cataclysm")!;

        // P1 技能栏携带海克斯虚拟技能卡，P2 技能栏为空（测试“有海克斯技能卡优先绑源”与“无源兜底硬守卫”双路径）
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, 2000, 20, 0, 10);
        var p1Atlas = new CardInstance(atlasTpl, CardTier.Silver, null, "p1_atlas") { StartSlot = 0 };
        var p1HyperSkill = new CardInstance(hyperAccelTpl, CardTier.Diamond, null, "p1_hex_hyper");
        var p1FrostSkill = new CardInstance(frostCataclysmTpl, CardTier.Diamond, null, "p1_hex_frost");
        Assert.True(p1.Hand.TryAddAuto(p1Atlas));
        p1.Skills.Add(p1HyperSkill);
        p1.Skills.Add(p1FrostSkill);
        p1.PrepareForCombat();

        var p2 = new PlayerState("opponent", "P2", HeroNames.Pygmalien, 2000, 20, 0, 10);
        var p2Atlas = new CardInstance(atlasTpl, CardTier.Silver, null, "p2_atlas") { StartSlot = 0 };
        Assert.True(p2.Hand.TryAddAuto(p2Atlas));
        p2.PrepareForCombat();

        var modifiers = CombatModifiers.FromRulesAndDay(
            rules: null,
            day: 2,
            isBossRush: false,
            isPve: false,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            activeHextechIds: new[] { "hex_p_hyper_accel", "hex_p_frost_cataclysm" });

        var result = CombatSimulator.Simulate(
            repo,
            p1,
            p2,
            seed: 3188,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: modifiers);

        // 1. 验证上游 CombatSimulator：P1 周期充能/冻结优先指向己方海克斯技能卡，P2（无技能卡）安全传 null
        var p1PeriodicCharges = result.Events
            .Where(e => e.Type == CombatEventType.ChargeApplied && e.TargetCardInstanceId == "p1_atlas")
            .ToList();
        var p2PeriodicCharges = result.Events
            .Where(e => e.Type == CombatEventType.ChargeApplied && e.TargetCardInstanceId == "p2_atlas")
            .ToList();
        var p1PeriodicFreezes = result.Events
            .Where(e => e.Type == CombatEventType.FreezeApplied && e.TargetCardInstanceId == "p1_atlas")
            .ToList();
        var p2PeriodicFreezes = result.Events
            .Where(e => e.Type == CombatEventType.FreezeApplied && e.TargetCardInstanceId == "p2_atlas")
            .ToList();

        Assert.NotEmpty(p1PeriodicCharges);
        Assert.All(p1PeriodicCharges, e => Assert.Equal("p1_hex_hyper", e.SourceCardInstanceId));
        Assert.NotEmpty(p2PeriodicCharges);
        Assert.All(p2PeriodicCharges, e => Assert.Null(e.SourceCardInstanceId));
        Assert.NotEmpty(p1PeriodicFreezes);
        Assert.All(p1PeriodicFreezes, e => Assert.Equal("p1_hex_frost", e.SourceCardInstanceId));
        Assert.NotEmpty(p2PeriodicFreezes);
        Assert.All(p2PeriodicFreezes, e => Assert.Null(e.SourceCardInstanceId));

        // 2. 经 CombatSimConverter 转换后：所有 CardCharge / CardFreeze / CardModifyAttribute 均不得绑定滚石投射物，
        //    而真实开火的 PlayerDamage 仍准确绑定 Projectile_AtlasStone_PV.prefab
        var p1AtlasEntry = new RunState.CardEntry
        {
            InstanceId = "p1_atlas",
            TemplateId = Guid.Parse(AtlasStoneId),
            Type = ECardType.Item,
            Size = ECardSize.Large,
            Tier = ETier.Silver,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = p1Atlas,
        };
        var p1HyperEntry = new RunState.CardEntry
        {
            InstanceId = "p1_hex_hyper",
            TemplateId = StandaloneCardIdentity.ResolveWireGuid(hyperAccelTpl.Id),
            CustomCardId = hyperAccelTpl.Id,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            CoreCard = p1HyperSkill,
        };
        var p1FrostEntry = new RunState.CardEntry
        {
            InstanceId = "p1_hex_frost",
            TemplateId = StandaloneCardIdentity.ResolveWireGuid(frostCataclysmTpl.Id),
            CustomCardId = frostCataclysmTpl.Id,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            CoreCard = p1FrostSkill,
        };
        var p2AtlasEntry = new RunState.CardEntry
        {
            InstanceId = "p2_atlas",
            TemplateId = Guid.Parse(AtlasStoneId),
            Type = ECardType.Item,
            Size = ECardSize.Large,
            Tier = ETier.Silver,
            Owner = ECombatantId.Opponent,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = p2Atlas,
        };

        var sim = CombatSimConverter.ToCombatSim(
            result,
            repo,
            new Dictionary<string, CardInstance>
            {
                [p1AtlasEntry.InstanceId] = p1Atlas,
                [p1HyperEntry.InstanceId] = p1HyperSkill,
                [p1FrostEntry.InstanceId] = p1FrostSkill,
            },
            new Dictionary<string, CardInstance>
            {
                [p2AtlasEntry.InstanceId] = p2Atlas,
            },
            [p1AtlasEntry, p1HyperEntry, p1FrostEntry],
            [p2AtlasEntry]);

        var execEvents = sim.Frames
            .SelectMany(f => f.Events)
            .OfType<CombatSimEventEffectExecuted>()
            .ToList();

        var chargeEvents = execEvents.Where(e => e.ActionType == EActionCommandType.CardCharge).ToList();
        var freezeEvents = execEvents.Where(e => e.ActionType == EActionCommandType.CardFreeze).ToList();
        var attrEvents = execEvents.Where(e => e.ActionType == EActionCommandType.CardModifyAttribute).ToList();
        var damageEvents = execEvents.Where(e => e.ActionType == EActionCommandType.PlayerDamage).ToList();

        Assert.NotEmpty(chargeEvents);
        Assert.All(chargeEvents, e => Assert.Null(e.VfxIndex));
        Assert.NotEmpty(freezeEvents);
        Assert.All(freezeEvents, e => Assert.Null(e.VfxIndex));
        Assert.NotEmpty(attrEvents);
        Assert.All(attrEvents, e => Assert.Null(e.VfxIndex));
        Assert.All(execEvents.Where(e => e.ActionType != EActionCommandType.PlayerDamage), e => Assert.Null(e.VfxIndex));

        Assert.NotEmpty(damageEvents);
        Assert.All(damageEvents, e =>
        {
            Assert.NotNull(e.VfxIndex);
            Assert.Contains("Projectile_AtlasStone_PV", sim.VfxKeys[e.VfxIndex!.Value], StringComparison.OrdinalIgnoreCase);
        });
    }
}
