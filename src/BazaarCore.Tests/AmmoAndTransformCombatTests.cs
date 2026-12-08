using System.Reflection;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Game;
using BazaarServer.Protocol;
using MessagePack;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 弹药上限光环全库修复（问题 2）与战中变形 ECardState.Transformed / 尾帧去冗余 Cooldown（问题 9 &amp; 10）专项测试：
/// 1. 弹药上限光环进战补满双侧 Hand/Stash（含 Gunner / Cannonball / Shuriken 二轮光环收敛）；
/// 2. 战中弹药消耗在后续光环重算后严禁被错误回满（保持 ClampSideAmmo 语义）；
/// 3. 生命上限光环与弹药上限光环联动时的二轮收敛满血满弹；
/// 4. EncounterStepEngine（如 Extended Magazine 扩容弹匣）同步 "Ammo" 键至 CardEntry；
/// 5. 双龙「绿幕（Green Screen）」及全库战中变形下发 ECardState.Transformed，绝不误发 Disabled/Destroyed，且尾帧不误补 Disabled -&gt; Alive；
/// 6. 战中限时变形与到期还原（CardTransformReverted）对临时产物与原卡均严守 Transformed 口径，零误发 Disabled；
/// 7. 快照 IsTransformed 标记与真实 TActionCardDisable 严格隔离（真实被禁用玩家卡尾帧仍正常复位 Disabled -&gt; Alive）；
/// 8. 战斗尾帧（isLastFrame）跳过冗余 Cooldown 推进更新，同时完整保留 CardAttributeDeleted(Cooldown) 与胜负/回放契约。
/// </summary>
public sealed class AmmoAndTransformCombatTests
{
    private const string GunnerSkillId = "315dc6e8-bc86-4ea5-9c6a-23848028456a";
    private const string CannonballItemId = "55377bdf-359b-495c-895c-c7852511c915";
    private const string ShurikenItemId = "3af3c836-7224-47bc-bc27-dade6f9d210c";
    private const string RevolverItemId = "92e7ab18-a035-43c7-a53c-965aeecbe357";
    private const string PistolSwordItemId = "65527be1-b100-4a4c-98d1-4f8975368b5b";
    private const string GreenScreenItemId = "62c10400-c215-4edb-a410-5f253b8b863a";
    private const string ExtendedMagazineStepId = "9361dcd7-0c93-4aab-abd8-8aff18b56968";
    private const string SpicesItemId = "c05828f1-39e6-47aa-9041-216dfa60d83d";

    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static CardInstance MakeCustomItem(
        string id,
        string name,
        Dictionary<string, double> attrs,
        Dictionary<string, AbilityDefinition>? abilities = null,
        Dictionary<string, AuraDefinition>? auras = null,
        List<string>? tags = null,
        string size = "Small",
        CardTier tier = CardTier.Bronze,
        string? instanceId = null)
    {
        var abIds = abilities?.Keys.ToList() ?? new List<string>();
        var auraIds = auras?.Keys.ToList() ?? new List<string>();
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = "Item",
            StartingTier = tier.ToString(),
            Size = size,
            Tags = tags ?? new List<string>(),
            HiddenTags = new List<string>(),
            Heroes = new List<string> { "Common" },
            Attributes = new Dictionary<string, double>(attrs, StringComparer.OrdinalIgnoreCase),
            Abilities = abilities ?? new Dictionary<string, AbilityDefinition>(),
            Auras = auras ?? new Dictionary<string, AuraDefinition>(),
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                [tier.ToString()] = new TierData
                {
                    Attributes = new Dictionary<string, double>(attrs, StringComparer.OrdinalIgnoreCase),
                    AbilityIds = abIds,
                    AuraIds = auraIds,
                },
            },
        };
        return new CardInstance(tpl, tier, enchantment: null, instanceId: instanceId);
    }

    private static CardInstance MakeFinisherItem(
        string instanceId,
        int cooldownMs,
        int damage = 9999,
        bool destroyImmune = false)
    {
        var attrs = new Dictionary<string, double>
        {
            ["CooldownMax"] = cooldownMs,
            ["DamageAmount"] = damage,
        };
        if (destroyImmune)
            attrs["DestroyImmunity"] = 1;

        return MakeCustomItem(
            Guid.NewGuid().ToString(),
            $"Finisher_{instanceId}",
            attrs,
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}"""),
                },
            },
            instanceId: instanceId);
    }

    private static (List<RunState.CardEntry> Entries, Dictionary<string, CardInstance> ById) BuildBoardEntries(
        PlayerState side,
        ECombatantId owner,
        bool includeEffectiveAmmo = false)
    {
        var entries = new List<RunState.CardEntry>();
        var map = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        int fallbackIdx = 0;

        void AddList(IReadOnlyList<CardInstance> cards, EInventorySection section, ECardType cardType)
        {
            foreach (var c in cards)
            {
                Guid tplGuid = Guid.TryParse(c.Template.Id, out var g) ? g : Guid.NewGuid();
                int slot = c.StartSlot >= 0 ? Math.Clamp(c.StartSlot, 0, 9) : Math.Clamp(fallbackIdx++, 0, 9);
                var entry = new RunState.CardEntry
                {
                    InstanceId = c.InstanceId,
                    TemplateId = tplGuid,
                    Type = cardType,
                    Size = c.Template.Size switch
                    {
                        "Large" => ECardSize.Large,
                        "Medium" => ECardSize.Medium,
                        _ => ECardSize.Small,
                    },
                    Tier = (ETier)(int)c.Tier,
                    Owner = owner,
                    Section = section,
                    Socket = (EContainerSocketId)slot,
                    State = ECardState.Alive,
                    CoreCard = c,
                };
                foreach (var kv in c.BaseAttributes)
                {
                    if (Enum.TryParse<ECardAttributeType>(kv.Key, ignoreCase: true, out var at))
                        entry.Attributes[at] = (int)Math.Round(kv.Value);
                }
                if (includeEffectiveAmmo && c.EffectiveAmmoMax > 0)
                {
                    entry.Attributes[ECardAttributeType.AmmoMax] = c.EffectiveAmmoMax;
                    entry.Attributes[ECardAttributeType.Ammo] = c.CurrentAmmo;
                }
                entries.Add(entry);
                map[c.InstanceId] = c;
            }
        }

        AddList(side.Hand.Cards, EInventorySection.Hand, ECardType.Item);
        AddList(side.Skills, EInventorySection.Hand, ECardType.Skill);
        AddList(side.SocketEffects, EInventorySection.Hand, ECardType.SocketEffect);
        return (entries, map);
    }

    private static CombatSim RoundTripCombatSim(CombatSim sim)
    {
        byte[] wire = Codec.WriteMessage(new NetMessageCombatSim(sim));
        Assert.NotNull(wire);
        Assert.True(wire.Length > 20);
        byte[] raw = MessagePackSerializer.Serialize(sim, Codec.Options);
        var restored = MessagePackSerializer.Deserialize<CombatSim>(raw, Codec.Options);
        Assert.NotNull(restored);
        return restored;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 1. 弹药上限光环进战补满双侧 Hand/Stash，并驱动读取 CurrentAmmo 的二轮光环收敛
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void AmmoMaxAura_RefillsBothSidesHandAndStashOnCombatStart_AndConvergesSecondRoundAura()
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);

        // P1：海盗炮手 Gunner（Gold +2 AmmoMax 覆盖 Hand+Stash）+ 青铜 Shuriken（基础 AmmoMax=3，Multicast=1+(Ammo-1)）+ 背包 Revolver（基础 AmmoMax=6）
        var gunner = new CardInstance(repo.GetCard(GunnerSkillId)!, CardTier.Gold, null, "p1_gunner");
        var shuriken = new CardInstance(repo.GetCard(ShurikenItemId)!, CardTier.Bronze, null, "p1_shuriken");
        var stashRevolver = new CardInstance(repo.GetCard(RevolverItemId)!, CardTier.Bronze, null, "p1_stash_revolver");
        var finisher = MakeFinisherItem("p1_finisher", cooldownMs: 2000);

        p1.Skills.Add(gunner);
        p1.Hand.TryPlaceOrShift(shuriken, 0);
        p1.Hand.TryPlaceOrShift(finisher, 1);
        p1.Stash.TryPlaceOrShift(stashRevolver, 0);

        // P2：海盗炮弹 Cannonball（Gold +2 AmmoMax 覆盖 SelfHand）+ 青铜 Revolver（基础 AmmoMax=6）
        var cannonball = new CardInstance(repo.GetCard(CannonballItemId)!, CardTier.Gold, null, "p2_cannonball");
        var p2Revolver = new CardInstance(repo.GetCard(RevolverItemId)!, CardTier.Bronze, null, "p2_revolver");
        p2.Hand.TryPlaceOrShift(cannonball, 0);
        p2.Hand.TryPlaceOrShift(p2Revolver, 1);

        // 先执行一次局外光环结算以对齐战前棋盘展示基线（Shuriken 5/5、Revolver 8/8）
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, p1.Day, p1.Hour, repo);
        AuraEngine.RecalculateAuras(p2, null, RuleScope.OutOfCombat, p2.Day, p2.Hour, repo);
        Assert.Equal(5, shuriken.EffectiveAmmoMax);
        Assert.Equal(5, shuriken.CurrentAmmo);
        Assert.Equal(8, stashRevolver.EffectiveAmmoMax);
        Assert.Equal(8, stashRevolver.CurrentAmmo);
        Assert.Equal(8, p2Revolver.EffectiveAmmoMax);
        Assert.Equal(8, p2Revolver.CurrentAmmo);

        var res = CombatSimulator.Simulate(
            repo, p1, p2, seed: 202601, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        Assert.NotEmpty(res.Timeline);
        var frame0 = res.Timeline[0];

        // P1 手牌 Shuriken：第 0 帧满弹 5/5，且二轮光环按 CurrentAmmo=5 收敛出 Multicast=5（修复前仅 3/5 且 Multicast=3）
        var shurikenF0 = Assert.Single(frame0.Cards, c => c.InstanceId == shuriken.InstanceId);
        Assert.Equal(5, shurikenF0.AmmoMax);
        Assert.Equal(5, shurikenF0.Ammo);
        Assert.Equal(5, shurikenF0.Multicast);

        // P1 背包 Revolver：战斗副本中同样被补满至 8/8（SimPlayer1 为 internal，测试通过反射读取）
        var simP1 = (PlayerState?)typeof(CombatResult)
            .GetProperty("SimPlayer1", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(res);
        Assert.NotNull(simP1);
        var simStashRev = Assert.Single(simP1!.Stash.Cards, c => c.InstanceId == stashRevolver.InstanceId);
        Assert.Equal(8, simStashRev.EffectiveAmmoMax);
        Assert.Equal(8, simStashRev.CurrentAmmo);

        // P2 手牌 Revolver：敌侧 Cannonball 光环同样第 0 帧满弹 8/8
        var p2RevF0 = Assert.Single(frame0.Cards, c => c.InstanceId == p2Revolver.InstanceId);
        Assert.Equal(8, p2RevF0.AmmoMax);
        Assert.Equal(8, p2RevF0.Ammo);

        // 协议转换验证：第 0 帧不会因进战空弹下发任何掉弹差分（5->3 / 8->6）
        var (p1Entries, p1Map) = BuildBoardEntries(p1, ECombatantId.Player, includeEffectiveAmmo: true);
        var (p2Entries, p2Map) = BuildBoardEntries(p2, ECombatantId.Opponent, includeEffectiveAmmo: true);
        var sim = RoundTripCombatSim(CombatSimConverter.ToCombatSim(res, repo, p1Map, p2Map, p1Entries, p2Entries));

        var simF0 = sim.Frames[0];
        if (simF0.CardUpdates.TryGetValue(new InstanceId(shuriken.InstanceId), out var shCu) &&
            shCu.Attributes.TryGetValue(ECardAttributeType.Ammo, out var shAmmoUpd))
        {
            Assert.Equal(5, shAmmoUpd.CurrentValue);
        }
        if (simF0.CardUpdates.TryGetValue(new InstanceId(p2Revolver.InstanceId), out var p2Cu) &&
            p2Cu.Attributes.TryGetValue(ECardAttributeType.Ammo, out var p2AmmoUpd))
        {
            Assert.Equal(8, p2AmmoUpd.CurrentValue);
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 2. 战中消耗弹药后，后续常规光环重算保持 ClampSideAmmo 行为，严禁错误回满
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void AmmoMaxAura_MidCombatConsumption_IsNotRefilledByAuraRecalculation()
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 5000, unlockedHandSlots: 10);

        // Gunner（Gold +2）使青铜 Revolver 开战为 8/8，冷却 3000ms
        var gunner = new CardInstance(repo.GetCard(GunnerSkillId)!, CardTier.Gold, null, "p1_gunner_mid");
        var revolver = new CardInstance(repo.GetCard(RevolverItemId)!, CardTier.Bronze, null, "p1_revolver_mid");

        // 每 1000ms 给己方叠加护盾，搭配读取己方 Shield 的动态光环强制在 4000ms / 5000ms 触发战中光环重算
        var shieldTicker = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "ShieldTicker",
            new() { ["CooldownMax"] = 1000, ["ShieldApplyAmount"] = 10 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}"""),
                },
            },
            instanceId: "p1_shield_ticker");

        var shieldWatcher = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "ShieldAuraWatcher",
            new() { ["DamageAmount"] = 1 },
            auras: new()
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Action = ParseNode("""
                    {
                        "$type": "TAuraActionCardModifyAttribute",
                        "AttributeType": "DamageAmount",
                        "Operation": "Add",
                        "Value": {
                            "$type": "TReferenceValuePlayerAttribute",
                            "AttributeType": "Shield",
                            "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" }
                        },
                        "Target": { "$type": "TTargetCardSelf" }
                    }
                    """),
                },
            },
            instanceId: "p1_shield_watcher");

        var finisher = MakeFinisherItem("p1_late_finisher", cooldownMs: 7000);

        p1.Skills.Add(gunner);
        p1.Hand.TryPlaceOrShift(revolver, 0);
        p1.Hand.TryPlaceOrShift(shieldTicker, 1);
        p1.Hand.TryPlaceOrShift(shieldWatcher, 2);
        p1.Hand.TryPlaceOrShift(finisher, 3);

        var res = CombatSimulator.Simulate(
            repo, p1, p2, seed: 202602, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
            modifiers: null, sandstormEnabled: false);

        int AmmoAt(int timeMs)
        {
            var snap = res.Timeline.First(t => t.TimeMs >= timeMs);
            return snap.Cards.Single(c => c.InstanceId == revolver.InstanceId).Ammo;
        }

        Assert.Equal(8, AmmoAt(0));
        // 3000ms 开火 1 次消耗 1 弹 -> 剩 7 弹
        Assert.Equal(7, AmmoAt(3500));
        // 4000ms 与 5000ms 护盾变动驱动战中光环重算后，弹药仍必须维持 7 发（绝不可误回满为 8）
        Assert.Equal(7, AmmoAt(4500));
        Assert.Equal(7, AmmoAt(5500));
        // 6000ms 开火第 2 次 -> 剩 6 弹
        Assert.Equal(6, AmmoAt(6500));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 3. 生命与弹药联动光环的二轮收敛（首轮补血触发二轮加弹药上限并再补满，以及弹药反哺伤害光环）
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void OpeningAura_HealthAndAmmoLinkedTwoRoundConvergence_SyncsFullHealthAndAmmo()
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 500, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);

        // 光环卡 A：+300 HealthMax（首轮光环后 CurrentHealth 才从 500 补满到 800）
        var hpBooster = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "HpBooster",
            new(),
            auras: new()
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Action = ParseNode("""
                    {
                        "$type": "TAuraActionPlayerModifyAttribute",
                        "AttributeType": "HealthMax",
                        "Operation": "Add",
                        "Value": { "$type": "TFixedValue", "Value": 300.0 },
                        "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" }
                    }
                    """),
                },
            },
            instanceId: "p1_hp_booster");

        // 光环卡 B：当己方当前生命 Health >= 800 时，给手牌弹药卡 +3 AmmoMax（仅在首轮补血后的二轮光环生效）
        var hpGatedAmmoAura = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "HpGatedAmmoAura",
            new(),
            auras: new()
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Prerequisites =
                    [
                        ParseNode("""
                        {
                            "$type": "TPrerequisitePlayer",
                            "Subject": {
                                "$type": "TTargetPlayerRelative",
                                "TargetMode": "Self",
                                "Conditions": {
                                    "$type": "TPlayerConditionalAttribute",
                                    "Attribute": "Health",
                                    "ComparisonOperator": "GreaterThanOrEqual",
                                    "ComparisonValue": { "$type": "TFixedValue", "Value": 800.0 }
                                }
                            }
                        }
                        """),
                    ],
                    Action = ParseNode("""
                    {
                        "$type": "TAuraActionCardModifyAttribute",
                        "AttributeType": "AmmoMax",
                        "Operation": "Add",
                        "Value": { "$type": "TFixedValue", "Value": 3.0 },
                        "Target": {
                            "$type": "TTargetCardSection",
                            "TargetSection": "SelfHand",
                            "Conditions": {
                                "$type": "TCardConditionalAttribute",
                                "Attribute": "AmmoMax",
                                "ComparisonOperator": "GreaterThan",
                                "ComparisonValue": { "$type": "TFixedValue", "Value": 0.0 }
                            }
                        }
                    }
                    """),
                },
            },
            instanceId: "p1_hp_gated_ammo");

        // 弹药联动伤害卡：基础 AmmoMax=2、DamageAmount=10；另带一个 +2 AmmoMax 静态光环的搭档测试 Ammo -> Damage 二轮联动
        var staticAmmoBooster = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "StaticAmmoBooster",
            new(),
            auras: new()
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Action = ParseNode("""
                    {
                        "$type": "TAuraActionCardModifyAttribute",
                        "AttributeType": "AmmoMax",
                        "Operation": "Add",
                        "Value": { "$type": "TFixedValue", "Value": 2.0 },
                        "Target": {
                            "$type": "TTargetCardSection",
                            "TargetSection": "SelfHand",
                            "Conditions": {
                                "$type": "TCardConditionalAttribute",
                                "Attribute": "AmmoMax",
                                "ComparisonOperator": "GreaterThan",
                                "ComparisonValue": { "$type": "TFixedValue", "Value": 0.0 }
                            }
                        }
                    }
                    """),
                },
            },
            instanceId: "p1_static_ammo_booster");

        var ammoWeapon = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "AmmoScaledWeapon",
            new() { ["CooldownMax"] = 5000, ["AmmoMax"] = 2, ["DamageAmount"] = 10 },
            auras: new()
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Action = ParseNode("""
                    {
                        "$type": "TAuraActionCardModifyAttribute",
                        "AttributeType": "DamageAmount",
                        "Operation": "Add",
                        "Value": {
                            "$type": "TReferenceValueCardAttribute",
                            "AttributeType": "Ammo",
                            "Target": { "$type": "TTargetCardSelf" },
                            "Modifier": {
                                "ModifyMode": "Multiply",
                                "Value": { "$type": "TFixedValue", "Value": 10.0 }
                            }
                        },
                        "Target": { "$type": "TTargetCardSelf" }
                    }
                    """),
                },
            },
            instanceId: "p1_ammo_weapon");

        var finisher = MakeFinisherItem("p1_conv_finisher", cooldownMs: 1500);

        p1.Hand.TryPlaceOrShift(hpBooster, 0);
        p1.Hand.TryPlaceOrShift(hpGatedAmmoAura, 1);
        p1.Hand.TryPlaceOrShift(staticAmmoBooster, 2);
        p1.Hand.TryPlaceOrShift(ammoWeapon, 3);
        p1.Hand.TryPlaceOrShift(finisher, 4);

        var res = CombatSimulator.Simulate(
            repo, p1, p2, seed: 202603, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        var f0 = res.Timeline[0];
        // 首轮满血 500 -> 800
        Assert.Equal(800, f0.P1MaxHp);
        Assert.Equal(800, f0.P1Hp);

        // 首轮 staticAmmoBooster(+2) 将 AmmoMax 抬至 4 并补满 CurrentAmmo=4；
        // 二轮光环既因满血 800 激活 hpGatedAmmoAura(+3 -> AmmoMax=7) 并再次补满 CurrentAmmo=7，
        // 同时也让读取 CurrentAmmo 的 DamageAmount 光环按补弹后的有效值（>= 10 + 4*10 = 50）生效
        var wpnF0 = Assert.Single(f0.Cards, c => c.InstanceId == ammoWeapon.InstanceId);
        Assert.Equal(7, wpnF0.AmmoMax);
        Assert.Equal(7, wpnF0.Ammo);
        Assert.True(wpnF0.DamageAmount >= 50, $"二轮光环应至少按首轮补满后的 CurrentAmmo=4 收敛伤害（>=50），实际={wpnF0.DamageAmount}");
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 4. EncounterStepEngine 属性同步补齐 "Ammo" 键（扩容弹匣 Extended Magazine）
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void EncounterStepEngine_ExtendedMagazine_SyncsAmmoAttributeKey()
    {
        var shared = SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "extended_mag_ammo_sync",
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 2,
            Hour = 2,
            State = ERunState.Encounter,
            UnlockedSlots = 0x3FF,
            HandSocketUnlockMask = 0x3FF,
        };
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 20;

        var revolverTpl = shared.Repo.GetCard(RevolverItemId)!;
        var revolverCore = new CardInstance(revolverTpl, CardTier.Bronze, null, "p1_ext_revolver") { StartSlot = 0 };
        Assert.Equal(6, revolverCore.EffectiveAmmoMax);
        Assert.Equal(6, revolverCore.CurrentAmmo);

        var revolverEntry = new RunState.CardEntry
        {
            InstanceId = revolverCore.InstanceId,
            TemplateId = Guid.Parse(RevolverItemId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            State = ECardState.Alive,
            CoreCard = revolverCore,
        };
        revolverEntry.Attributes[ECardAttributeType.AmmoMax] = 6;
        revolverEntry.Attributes[ECardAttributeType.Ammo] = 6;
        run.Cards[revolverEntry.InstanceId] = revolverEntry;

        var stepEntry = new RunState.CardEntry
        {
            InstanceId = "step_extended_magazine",
            TemplateId = Guid.Parse(ExtendedMagazineStepId),
            Type = ECardType.EncounterStep,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            State = ECardState.Alive,
        };
        run.Cards[stepEntry.InstanceId] = stepEntry;
        run.SelectionSet.Add(stepEntry.InstanceId);

        var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
        var stepEngine = new EncounterStepEngine(run, shared.Pool, shared.Repo, shop, new Random(2026));
        var stepRes = stepEngine.ExecuteStep(stepEntry);

        Assert.True(stepRes.Success, stepRes.ErrorMessage);
        Assert.Equal(7, revolverEntry.Attributes.GetValueOrDefault(ECardAttributeType.AmmoMax));
        Assert.Equal(7, revolverEntry.Attributes.GetValueOrDefault(ECardAttributeType.Ammo));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 5. 双龙「绿幕（Green Screen）」战中变形发出 ECardState.Transformed，零 Disabled/Destroyed
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void GreenScreen_InCombatTransform_EmitsTransformedState_NeverDisabledOrDestroyed_AndNoEndCleanupRevert()
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("player", "P1", "Hero8", initialHealthMax: 3000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 3000, unlockedHandSlots: 10);

        // 真实双龙绿幕（Medium, 4000ms）右侧紧邻 Medium 物品 Pistol Sword，6500ms 终结武器收尾
        var leftMedium = new CardInstance(repo.GetCard(PistolSwordItemId)!, CardTier.Gold, null, "p1_left_medium");
        var greenScreen = new CardInstance(repo.GetCard(GreenScreenItemId)!, CardTier.Gold, null, "p1_green_screen");
        var finisher = MakeFinisherItem("p1_gs_finisher", cooldownMs: 6500);

        Assert.True(p1.Hand.TryPlaceOrShift(leftMedium, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(greenScreen, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(finisher, 4));

        var res = CombatSimulator.Simulate(
            repo, p1, p2, seed: 202605, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        // 核心事件：仅触发 CardTransformed，绝不发射 CardDestroyed
        Assert.Contains(res.Events, e => e.Type == CombatEventType.CardTransformed
            && (e.Detail?.StartsWith($"{greenScreen.InstanceId}->", StringComparison.Ordinal) ?? false));
        Assert.DoesNotContain(res.Events, e => e.Type == CombatEventType.CardDestroyed
            && e.TargetCardInstanceId == greenScreen.InstanceId);

        var (p1Entries, p1Map) = BuildBoardEntries(p1, ECombatantId.Player);
        var (p2Entries, p2Map) = BuildBoardEntries(p2, ECombatantId.Opponent);
        var sim = RoundTripCombatSim(CombatSimConverter.ToCombatSim(res, repo, p1Map, p2Map, p1Entries, p2Entries));

        var gsId = new InstanceId(greenScreen.InstanceId);
        CombatSimFrame? transformFrame = null;
        foreach (var f in sim.Frames)
        {
            if (f.Events.OfType<CombatSimEventCardTransformed>().Any(e => e.OriginalInstanceId == greenScreen.InstanceId))
            {
                transformFrame = f;
                break;
            }
        }
        Assert.NotNull(transformFrame);

        // 变形帧必须下发 Alive -> Transformed（严禁下发 Disabled 触发客户端 destroyEffect 摧毁粒子）
        Assert.True(transformFrame!.CardUpdates.TryGetValue(gsId, out var gsTransformCu));
        Assert.NotNull(gsTransformCu!.State);
        Assert.Equal(ECardState.Alive, gsTransformCu.State!.PreviousValue);
        Assert.Equal(ECardState.Transformed, gsTransformCu.State.CurrentValue);

        // 全程（含末帧收尾）绝不可对绿幕发出任何 Disabled 状态或尾帧误补 Disabled -> Alive
        for (int i = 0; i < sim.Frames.Count; i++)
        {
            var f = sim.Frames[i];
            if (f.CardUpdates.TryGetValue(gsId, out var cu) && cu.State != null)
            {
                Assert.NotEqual(ECardState.Disabled, cu.State.CurrentValue);
                Assert.NotEqual(ECardState.Disabled, cu.State.PreviousValue);
            }
        }

        var lastFrame = sim.Frames[^1];
        if (lastFrame.CardUpdates.TryGetValue(gsId, out var gsLastCu))
        {
            Assert.Null(gsLastCu.State);
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 6. 战中限时变形与到期还原（CardTransformReverted）：原卡与临时产物均发 Transformed，零 Disabled
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void TimedTransformAndRevert_EmitsTransformedForBothOriginalAndReplacement_NeverDisabled()
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Dooley, initialHealthMax: 2000, unlockedHandSlots: 10);

        var timedOrig = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "TimedTransformOrig",
            new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode($$"""
                    {
                        "$type": "TActionCardTransform",
                        "Duration": { "$type": "TCombatDuration", "DurationInMs": 1000 },
                        "Target": { "$type": "TTargetCardSelf" },
                        "SpawnContext": {
                            "$type": "TSpawnContextQuery",
                            "Limit": { "$type": "TFixedValue", "Value": 1 },
                            "Groups": [
                                {
                                    "$type": "TSpawnGroup",
                                    "Filters": [
                                        { "$type": "TSpawnFilterIdList", "Ids": ["{{SpicesItemId}}"] }
                                    ]
                                }
                            ]
                        }
                    }
                    """),
                },
            },
            instanceId: "p1_timed_orig");
        var finisher = MakeFinisherItem("p1_timed_finisher", cooldownMs: 3000);

        p1.Hand.TryPlaceOrShift(timedOrig, 0);
        p1.Hand.TryPlaceOrShift(finisher, 1);

        var res = CombatSimulator.Simulate(
            repo, p1, p2, seed: 202606, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        var (p1Entries, p1Map) = BuildBoardEntries(p1, ECombatantId.Player);
        var (p2Entries, p2Map) = BuildBoardEntries(p2, ECombatantId.Opponent);
        var sim = RoundTripCombatSim(CombatSimConverter.ToCombatSim(res, repo, p1Map, p2Map, p1Entries, p2Entries));

        var origId = new InstanceId(timedOrig.InstanceId);

        CombatSimFrame? transformFrame = null;
        CombatSimEventCardTransformed? transformEv = null;
        CombatSimFrame? revertFrame = null;
        CombatSimEventCardTransformReverted? revertEv = null;

        foreach (var f in sim.Frames)
        {
            if (transformFrame == null)
            {
                transformEv = f.Events.OfType<CombatSimEventCardTransformed>()
                    .FirstOrDefault(e => e.OriginalInstanceId == timedOrig.InstanceId);
                if (transformEv != null) transformFrame = f;
            }
            if (revertFrame == null)
            {
                revertEv = f.Events.OfType<CombatSimEventCardTransformReverted>()
                    .FirstOrDefault(e => e.OriginalCard.InstanceId == timedOrig.InstanceId);
                if (revertEv != null) revertFrame = f;
            }
        }

        Assert.NotNull(transformFrame);
        Assert.NotNull(transformEv);
        Assert.NotNull(revertFrame);
        Assert.NotNull(revertEv);

        var repId = new InstanceId(revertEv!.TransformedCardInstanceIds[0]);

        // 变形帧：原卡 Alive -> Transformed
        Assert.True(transformFrame!.CardUpdates.TryGetValue(origId, out var origTfCu));
        Assert.Equal(ECardState.Alive, origTfCu!.State!.PreviousValue);
        Assert.Equal(ECardState.Transformed, origTfCu.State.CurrentValue);

        // 还原帧：临时产物卡 Alive -> Transformed（严禁 Disabled），原卡 Transformed -> Alive（严禁 Disabled -> Alive）
        Assert.True(revertFrame!.CardUpdates.TryGetValue(repId, out var repRevCu));
        Assert.Equal(ECardState.Alive, repRevCu!.State!.PreviousValue);
        Assert.Equal(ECardState.Transformed, repRevCu.State.CurrentValue);

        Assert.True(revertFrame.CardUpdates.TryGetValue(origId, out var origRevCu));
        Assert.Equal(ECardState.Transformed, origRevCu!.State!.PreviousValue);
        Assert.Equal(ECardState.Alive, origRevCu.State.CurrentValue);

        // 全程两张卡均绝不出现 ECardState.Disabled
        foreach (var f in sim.Frames)
        {
            if (f.CardUpdates.TryGetValue(origId, out var cuOrig) && cuOrig.State != null)
            {
                Assert.NotEqual(ECardState.Disabled, cuOrig.State.CurrentValue);
                Assert.NotEqual(ECardState.Disabled, cuOrig.State.PreviousValue);
            }
            if (f.CardUpdates.TryGetValue(repId, out var cuRep) && cuRep.State != null)
            {
                Assert.NotEqual(ECardState.Disabled, cuRep.State.CurrentValue);
                Assert.NotEqual(ECardState.Disabled, cuRep.State.PreviousValue);
            }
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 7. 快照 IsTransformed 附表与真实 TActionCardDisable 严格隔离回归守护
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void SnapshotTransformedGuard_And_RealDisabledCard_RemainStrictlySeparated()
    {
        var repo = Repo.Value;

        // 场景 A：帧快照标记 CombatSnapshotExtras.MarkTransformed 后，即使外部误设 IsDestroyed=true，ApplyCardFrameDiff 仍发 Transformed 且尾帧不发 Disabled -> Alive
        Guid tplGuid = Guid.NewGuid();
        var item = MakeCustomItem(tplGuid.ToString(), "SnapshotTransformedCard", new() { ["CooldownMax"] = 3000 }, instanceId: "p1_snap_tf");
        var entry = new RunState.CardEntry
        {
            InstanceId = "p1_snap_tf",
            TemplateId = tplGuid,
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            State = ECardState.Alive,
            CoreCard = item,
        };
        entry.Attributes[ECardAttributeType.CooldownMax] = 3000;

        var aliveFrame = new CardCooldownFrame { InstanceId = "p1_snap_tf", CooldownMaxMs = 3000, Progress01 = 0f, IsDestroyed = false };
        var transformedFrame = new CardCooldownFrame { InstanceId = "p1_snap_tf", CooldownMaxMs = 3000, Progress01 = 0.2f, IsDestroyed = true };
        CombatSnapshotExtras.MarkTransformed(transformedFrame);

        var syntheticResult = new CombatResult
        {
            WinnerPlayerId = "player",
            DurationMs = 500,
            Player1RemainingHp = 300,
            Player2RemainingHp = 0,
            Timeline =
            {
                new CombatTickState { TimeMs = 0, P1Hp = 300, P1MaxHp = 300, P2Hp = 300, P2MaxHp = 300, Cards = { aliveFrame } },
                new CombatTickState { TimeMs = 200, P1Hp = 300, P1MaxHp = 300, P2Hp = 300, P2MaxHp = 300, Cards = { transformedFrame } },
                new CombatTickState { TimeMs = 500, P1Hp = 300, P1MaxHp = 300, P2Hp = 0, P2MaxHp = 300, Cards = { transformedFrame } },
            },
        };

        var simA = CombatSimConverter.ToCombatSim(
            syntheticResult,
            repo,
            new Dictionary<string, CardInstance> { ["p1_snap_tf"] = item },
            new Dictionary<string, CardInstance>(),
            [entry],
            Array.Empty<RunState.CardEntry>());

        var snapTfId = new InstanceId("p1_snap_tf");
        var stateTransitionsA = simA.Frames
            .Where(f => f.CardUpdates.TryGetValue(snapTfId, out var cu) && cu.State != null)
            .Select(f => f.CardUpdates[snapTfId].State!)
            .ToList();
        Assert.Single(stateTransitionsA);
        Assert.Equal(ECardState.Alive, stateTransitionsA[0].PreviousValue);
        Assert.Equal(ECardState.Transformed, stateTransitionsA[0].CurrentValue);

        // 场景 B：真实战中被禁用（TActionCardDisable）的玩家常规卡，战中必须发 Alive -> Disabled，且末帧清理必须复位 Disabled -> Alive
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);

        var victim = MakeCustomItem(Guid.NewGuid().ToString(), "DisableVictim", new() { ["CooldownMax"] = 4000, ["DamageAmount"] = 5 }, instanceId: "p1_disable_victim");
        var finisher = MakeFinisherItem("p1_immune_finisher", cooldownMs: 2500, destroyImmune: true);
        var enemyDisabler = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "EnemyDisabler",
            new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""
                    {
                        "$type": "TActionCardDisable",
                        "Target": { "$type": "TTargetCardSection", "TargetSection": "OpponentHand" }
                    }
                    """),
                },
            },
            instanceId: "p2_disabler");

        p1.Hand.TryPlaceOrShift(victim, 0);
        p1.Hand.TryPlaceOrShift(finisher, 1);
        p2.Hand.TryPlaceOrShift(enemyDisabler, 0);

        var resB = CombatSimulator.Simulate(
            repo, p1, p2, seed: 202607, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        var (p1EntriesB, p1MapB) = BuildBoardEntries(p1, ECombatantId.Player);
        var (p2EntriesB, p2MapB) = BuildBoardEntries(p2, ECombatantId.Opponent);
        var simB = RoundTripCombatSim(CombatSimConverter.ToCombatSim(resB, repo, p1MapB, p2MapB, p1EntriesB, p2EntriesB));

        var victimId = new InstanceId(victim.InstanceId);
        var stateTransitionsB = simB.Frames
            .Where(f => f.CardUpdates.TryGetValue(victimId, out var cu) && cu.State != null)
            .Select(f => f.CardUpdates[victimId].State!)
            .ToList();

        Assert.Contains(stateTransitionsB, s => s.PreviousValue == ECardState.Alive && s.CurrentValue == ECardState.Disabled);
        var lastStateB = stateTransitionsB[^1];
        Assert.Equal(ECardState.Disabled, lastStateB.PreviousValue);
        Assert.Equal(ECardState.Alive, lastStateB.CurrentValue);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // 8. 战斗尾帧（isLastFrame）跳过冗余 Cooldown 推进更新，保留删键与胜负契约
    // ──────────────────────────────────────────────────────────────────────────
    [Fact]
    public void LastFrame_SkipsRedundantCooldownUpdate_WhilePreservingDeletionAndWinner()
    {
        var repo = Repo.Value;
        var p1 = new PlayerState("player", "P1", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var p2 = new PlayerState("opponent", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);

        // p1 含两张冷却物品：一张仍在读条（3000ms），一张 2000ms 终结对手；p2 含一张读条中物品（4000ms）
        var ongoingItem = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "OngoingClockItem",
            new() { ["CooldownMax"] = 3000, ["DamageAmount"] = 10 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}"""),
                },
            },
            instanceId: "p1_ongoing_cd");
        var lethalItem = MakeFinisherItem("p1_lethal_cd", cooldownMs: 2000, damage: 2000);
        var oppItem = MakeCustomItem(
            Guid.NewGuid().ToString(),
            "OpponentClockItem",
            new() { ["CooldownMax"] = 4000, ["DamageAmount"] = 10 },
            instanceId: "p2_ongoing_cd");

        p1.Hand.TryPlaceOrShift(ongoingItem, 0);
        p1.Hand.TryPlaceOrShift(lethalItem, 1);
        p2.Hand.TryPlaceOrShift(oppItem, 0);

        var res = CombatSimulator.Simulate(
            repo, p1, p2, seed: 202608, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        var (p1Entries, p1Map) = BuildBoardEntries(p1, ECombatantId.Player);
        var (p2Entries, p2Map) = BuildBoardEntries(p2, ECombatantId.Opponent);
        var sim = RoundTripCombatSim(CombatSimConverter.ToCombatSim(res, repo, p1Map, p2Map, p1Entries, p2Entries));

        Assert.True(sim.Frames.Count >= 10, $"应产出多帧战斗时间轴，实际帧数={sim.Frames.Count}");

        // 中间帧必须正常逐帧推进 Cooldown（不影响战斗读条与回放）
        var ongoingId = new InstanceId(ongoingItem.InstanceId);
        int midCdFrames = 0;
        for (int i = 0; i < sim.Frames.Count - 1; i++)
        {
            if (sim.Frames[i].CardUpdates.TryGetValue(ongoingId, out var cu) &&
                cu.Attributes.ContainsKey(ECardAttributeType.Cooldown))
            {
                midCdFrames++;
            }
        }
        Assert.True(midCdFrames >= 10, $"非尾帧应持续正常下发 Cooldown 推进，实际={midCdFrames}");

        // 尾帧（isLastFrame）：CardUpdates 中任意卡牌均不得再发出冗余 Cooldown 推进更新
        var lastFrame = sim.Frames[^1];
        foreach (var (cid, cu) in lastFrame.CardUpdates)
        {
            Assert.False(cu.Attributes.ContainsKey(ECardAttributeType.Cooldown),
                $"尾帧不应向卡牌 {cid.Value} 下发冗余 Cooldown 推进更新，避免客户端多余点亮 3D 读条");
        }

        // 尾帧仍必须在 CombatantDied 之前正常发出 CardAttributeDeleted(Cooldown) 清理瞬态冷却键，且胜负与死亡事件完好
        int diedIdx = lastFrame.Events.FindIndex(e => e is CombatSimEventCombatantDied);
        Assert.True(diedIdx >= 0, "尾帧必须包含 CombatSimEventCombatantDied");
        Assert.Contains(
            lastFrame.Events.Take(diedIdx).OfType<CombatSimEventCardAttributeDeleted>(),
            e => e.InstanceId == ongoingId && e.AttributeType == ECardAttributeType.Cooldown);
        Assert.Equal(ECombatantId.Player, sim.Winner);
        Assert.NotNull(lastFrame.OpponentUpdates);
        Assert.True(lastFrame.OpponentUpdates!.IsPlayerDead);
    }
}
