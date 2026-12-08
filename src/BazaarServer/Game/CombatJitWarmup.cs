using System.Diagnostics;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages;
using BazaarServer.Protocol;

namespace BazaarServer.Game;

/// <summary>
/// #138 启动后非阻塞后台轻量战斗引擎 JIT 预热器：
/// 消除冷启（尤其是安卓内嵌 .NET 8 服务端）首次点击 Day 1 野怪时，
/// <see cref="CombatSimulator.Simulate"/> + <see cref="CombatSimConverter.ToCombatSim"/> + MessagePack 序列化
/// 首次 JIT 编译造成的延迟尖峰与客户端 /commands 超时重连跳战问题。
/// 严格纯内存虚拟 1v1 短帧模拟：绝不阻塞 /healthz 就绪，绝不触碰存档、排行榜、Ghost 池或任何常驻缓存。
/// </summary>
public static class CombatJitWarmup
{
    public readonly record struct WarmupResult(
        bool Success,
        bool Skipped,
        long ElapsedMs,
        int FrameCount,
        int WireBytesLength,
        string? ErrorMessage = null);

    /// <summary>
    /// 在独立后台线程中启动非阻塞战斗引擎 JIT 预热；任何异常均被捕获记录，绝不影响正常服务。
    /// </summary>
    public static Task StartBackgroundWarmup(
        Func<GameDataRepository> repoProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repoProvider);
        return Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            var res = RunWarmup(repoProvider(), cancellationToken);
            if (res.Skipped)
                return;

            if (res.Success)
            {
                Console.WriteLine(
                    $"[Warmup] Combat JIT prewarmed in {res.ElapsedMs}ms (frames={res.FrameCount}, bytes={res.WireBytesLength})");
            }
            else
            {
                Console.WriteLine(
                    $"[Warmup][WARN] Combat JIT prewarm failed after {res.ElapsedMs}ms (ignored): {res.ErrorMessage}");
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// 执行一次隔离的纯内存 1v1 短帧虚拟战斗模拟、帧转换与 MessagePack 编解码预热，并立即丢弃所有临时对象。
    /// </summary>
    public static WarmupResult RunWarmup(GameDataRepository repo, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new WarmupResult(false, true, 0, 0, 0);

        var sw = Stopwatch.StartNew();
        try
        {
            ArgumentNullException.ThrowIfNull(repo);

            // 使用纯临时虚拟模板（不写入 repo.CardsById），确保零外部依赖、零缓存污染且 ~2s 模拟时长极速完赛
            var p1WeaponTpl = BuildSyntheticWeaponTemplate(
                id: "11111111-1111-4111-8111-111111111101",
                name: "__WarmupBlade",
                damage: 90,
                shield: 0,
                cooldownMs: 1000,
                includeSelfAura: true);
            var p2DefenderTpl = BuildSyntheticWeaponTemplate(
                id: "11111111-1111-4111-8111-111111111102",
                name: "__WarmupBuckler",
                damage: 35,
                shield: 20,
                cooldownMs: 1200,
                includeSelfAura: false);

            var p1Core = new PlayerState("warmup_p1", "WarmupP1", HeroNames.Vanessa, initialHealthMax: 160, unlockedHandSlots: 10)
            {
                Day = 1,
                Hour = 3,
            };
            var p2Core = new PlayerState("warmup_p2", "WarmupP2", HeroNames.Common, initialHealthMax: 160, unlockedHandSlots: 10)
            {
                Day = 1,
                Hour = 3,
                IsMonster = true,
            };

            var c1 = new CardInstance(p1WeaponTpl, CardTier.Bronze, null, "warmup_c1");
            var c2 = new CardInstance(p2DefenderTpl, CardTier.Bronze, null, "warmup_c2");
            p1Core.Hand.TryPlaceOrShift(c1, 0);
            p2Core.Hand.TryPlaceOrShift(c2, 0);

            if (cancellationToken.IsCancellationRequested)
                return new WarmupResult(false, true, sw.ElapsedMilliseconds, 0, 0);

            // 1. 预热 CombatSimulator + AuraEngine + TargetResolver + AbilityExecutor + ValueAndConditionEvaluator
            var simResult = CombatSimulator.Simulate(
                repo,
                p1Core,
                p2Core,
                seed: 20261208,
                combatType: "PVE",
                recordTimeline: true,
                recordEvents: true,
                syncPermanentChanges: false);

            if (cancellationToken.IsCancellationRequested)
                return new WarmupResult(false, true, sw.ElapsedMilliseconds, 0, 0);

            // 2. 预热 CombatSimConverter.ToCombatSim（帧构建、属性差分、伤害/护盾事件转换与末帧清理）
            var e1 = BuildEphemeralEntry(c1, ECombatantId.Player);
            var e2 = BuildEphemeralEntry(c2, ECombatantId.Opponent);
            var p1Map = new Dictionary<string, CardInstance>(1, StringComparer.Ordinal) { [e1.InstanceId] = c1 };
            var p2Map = new Dictionary<string, CardInstance>(1, StringComparer.Ordinal) { [e2.InstanceId] = c2 };

            var combatSim = CombatSimConverter.ToCombatSim(
                simResult,
                repo,
                p1Map,
                p2Map,
                [e1],
                [e2]);

            // 3. 预热 NetMessageCombatSim 的 MessagePack 动态序列化 Formatter（首战回包热路径）
            byte[] wireBytes = Codec.WriteMessage(new NetMessageCombatSim(combatSim));

            sw.Stop();
            return new WarmupResult(
                Success: true,
                Skipped: false,
                ElapsedMs: sw.ElapsedMilliseconds,
                FrameCount: combatSim.Frames.Count,
                WireBytesLength: wireBytes.Length);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new WarmupResult(
                Success: false,
                Skipped: false,
                ElapsedMs: sw.ElapsedMilliseconds,
                FrameCount: 0,
                WireBytesLength: 0,
                ErrorMessage: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static CardTemplate BuildSyntheticWeaponTemplate(
        string id,
        string name,
        double damage,
        double shield,
        double cooldownMs,
        bool includeSelfAura)
    {
        var attrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["CooldownMax"] = cooldownMs,
            ["CritChance"] = 0,
        };
        var abilities = new Dictionary<string, AbilityDefinition>(StringComparer.Ordinal);
        var abilityIds = new List<string>();
        var auras = new Dictionary<string, AuraDefinition>(StringComparer.Ordinal);
        var auraIds = new List<string>();

        if (damage > 0)
        {
            attrs["DamageAmount"] = damage;
            abilities["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                WorksIn = "CombatOnly",
                Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                Action = new RuleNode
                {
                    Type = "TActionPlayerDamage",
                    Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" },
                },
            };
            abilityIds.Add("0");
        }

        if (shield > 0)
        {
            attrs["ShieldApplyAmount"] = shield;
            abilities["1"] = new AbilityDefinition
            {
                Id = "1",
                ActiveIn = "HandOnly",
                WorksIn = "CombatOnly",
                Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                Action = new RuleNode
                {
                    Type = "TActionPlayerShieldApply",
                    Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Self" },
                },
            };
            abilityIds.Add("1");
        }

        if (includeSelfAura)
        {
            auras["0"] = new AuraDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                WorksIn = "CombatOnly",
                Action = new RuleNode
                {
                    Type = "TAuraActionCardModifyAttribute",
                    AttributeType = "DamageAmount",
                    Operation = "Add",
                    Target = new RuleNode { Type = "TTargetCardSelf" },
                    RawValueNode = JsonSerializer.SerializeToElement(10.0),
                },
            };
            auraIds.Add("0");
        }

        return new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = ["Weapon"],
            HiddenTags = damage > 0 ? ["Damage"] : ["Shield"],
            Heroes = [HeroNames.Common],
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = attrs,
                    AbilityIds = abilityIds,
                    AuraIds = auraIds,
                },
            },
            Abilities = abilities,
            Auras = auras,
        };
    }

    private static RunState.CardEntry BuildEphemeralEntry(CardInstance core, ECombatantId owner)
    {
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(core.Template.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = owner,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            State = ECardState.Alive,
            CoreCard = core,
        };
        if (core.BaseAttributes.TryGetValue("CooldownMax", out double cd))
            entry.Attributes[ECardAttributeType.CooldownMax] = (int)Math.Round(cd);
        if (core.BaseAttributes.TryGetValue("DamageAmount", out double dmg))
            entry.Attributes[ECardAttributeType.DamageAmount] = (int)Math.Round(dmg);
        if (core.BaseAttributes.TryGetValue("ShieldApplyAmount", out double sh))
            entry.Attributes[ECardAttributeType.ShieldApplyAmount] = (int)Math.Round(sh);
        return entry;
    }
}
