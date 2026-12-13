using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 3 战斗核心机制回归测试：
/// 1. B124：冻结与多动（Multicast）结算顺序对齐官服（已排队连发不被冻结暂停，仅暂停下一轮冷却），
///    并全覆盖 Destroy / Disable / 同帧摧毁+修复 / Transform / Slow / Haste / 冷却变更 / Charge 重叠 / 战中击杀边界；
/// 2. B121：战斗最大时长统一收口为官服 BazaarConstants.skCombatSimMaxTime (120_000ms / 2:00.00)，
///    验证 0..120s 纯正原版沙暴曲线（596 跳、峰值 1173 伤、零防永动畸变）与超时/同帧双杀的异步判胜 & 同步平局规则。
/// </summary>
public sealed class Wave3CombatMechanicsTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    private const string OfficialIcebergTemplateId = "7326c177-d5c8-4e27-b8b4-acf565745019";
    private const string OfficialBeastOfBurdenTemplateId = "d7cef361-2948-4b18-ad44-9c8b145d22ac";
    private const string OfficialVirusTemplateId = "020a0ec0-21e6-41af-899f-063573ba9ca5";

    // =========================================================================
    // B124-1：录屏 MC1AD366DCE57.mp4 实景复现（羊驼 x7 多动 + 敌方冰山 Iceberg）
    //         与单次冻结场景：已排队连发在冻结态仍严格按 250ms 结算，仅暂停下一轮冷却读条
    // =========================================================================

    [Fact]
    public void B124_QueuedMulticast_ContinuesThroughFreeze_WhileNextCooldownStaysPaused()
    {
        var repo = Repo.Value;

        // 1) 真实官方卡实景复现：Beast of Burden (9000ms CD, Multicast=7) 对阵 Diamond Iceberg (每次被用冻结 1000ms)
        var beastTpl = repo.GetCard(OfficialBeastOfBurdenTemplateId)!;
        var icebergTpl = repo.GetCard(OfficialIcebergTemplateId)!;

        var p1 = CreatePlayer("player", HeroNames.Pygmalien, 20000);
        var p2 = CreatePlayer("opponent", HeroNames.Vanessa, 20000);

        var beast = new CardInstance(beastTpl, CardTier.Gold, null, "w3_beast_x7");
        // Beast of Burden 自带 3 个初始词条使光环提供初始 Multicast=4，加 +3 精确构成录屏同款 7 连发
        beast.PermanentAdd["Multicast"] = 3;
        var iceberg = new CardInstance(icebergTpl, CardTier.Diamond, null, "w3_iceberg");

        Assert.True(p1.Hand.TryAddAuto(beast));
        Assert.True(p2.Hand.TryAddAuto(iceberg));

        var realRes = CombatSimulator.Simulate(
            repo, p1, p2, seed: 3001, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 30_000, SandstormEnabled = false });

        var beastCasts = realRes.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == beast.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();

        // 第 1 轮 7 发必须全部按 250ms 连续打完（8950 -> 9200 -> 9450 -> 9700 -> 9950 -> 10200 -> 10450ms），绝不被 Iceberg 冻结打断
        Assert.True(beastCasts.Count >= 8, $"30s 内应至少打出首轮 7 发 + 次轮，实际仅 {beastCasts.Count} 发");
        Assert.Equal(new[] { 8950, 9200, 9450, 9700, 9950, 10200, 10450 }, beastCasts.Take(7).ToArray());

        // 核验连发期间（9200ms / 9950ms / 10450ms）羊驼确实处于 FreezeMs > 0 冰冻态
        foreach (int checkMs in new[] { 9200, 9950, 10450 })
        {
            var snap = realRes.Timeline.First(t => t.TimeMs == checkMs);
            var beastFrame = snap.Cards.First(c => c.InstanceId == beast.InstanceId);
            Assert.True(beastFrame.IsFrozen && beastFrame.FreezeMs > 0,
                $"t={checkMs}ms 羊驼应在冰冻态下继续结算已排队多动，实际 FreezeMs={beastFrame.FreezeMs}");
        }

        // 7 次使用触发 Iceberg 叠加总计 7000ms 冻结，第 2 轮开火必须被冻结推迟（远晚于无冻结时的 17950ms）
        Assert.True(beastCasts[7] >= 24_900,
            $"7 次触发 Iceberg 叠加冻结应暂停下一轮冷却，第 2 轮首击应 >= 24900ms，实际 {beastCasts[7]}ms");

        // 2) 精确单次冻结对照：1000ms CD / Multicast=5 在 950ms 首击同帧被冻结 2000ms
        var sp1 = CreatePlayer("sp1", HeroNames.Vanessa, 5000);
        var sp2 = CreatePlayer("sp2", HeroNames.Dooley, 5000);
        var multi5 = CreateCustomItem(
            "w3_multi5_freeze", "Multi5Freeze",
            attrs: new() { ["CooldownMax"] = 1000, ["Multicast"] = 5, ["DamageAmount"] = 10 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });
        var singleFreezer = CreateCustomItem(
            "w3_freezer_2s", "Freezer2s",
            attrs: new() { ["CooldownMax"] = 1000, ["AmmoMax"] = 1, ["FreezeAmount"] = 2000 },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionCardFreeze","Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                }
            });
        sp1.Hand.TryAddAuto(multi5);
        sp2.Hand.TryAddAuto(singleFreezer);

        var singleRes = CombatSimulator.Simulate(
            repo, sp1, sp2, seed: 3002, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
            modifiers: new CombatModifiers { MaxDurationMsOverride = 6_000, SandstormEnabled = false });

        var casts = singleRes.Events
            .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == multi5.InstanceId)
            .Select(e => e.TimeMs)
            .ToList();

        // 首轮 5 发严格为 950 / 1200 / 1450 / 1700 / 1950ms（全程冻结中）；第 2 轮因 2000ms 冻结顺延至 3950ms
        Assert.True(casts.Count >= 6);
        Assert.Equal(new[] { 950, 1200, 1450, 1700, 1950 }, casts.Take(5).ToArray());
        Assert.Equal(3950, casts[5]);
    }

    // =========================================================================
    // B124-2：触类旁通——Destroy / Disable / 同帧禁用+修复 / Transform 立即终止待结算多动
    // =========================================================================

    [Fact]
    public void B124_QueuedMulticast_CancelledOnDestroyDisableSameTickRepairAndTransform()
    {
        var repo = Repo.Value;

        // (a) TActionCardDestroy 摧毁：第 1 发后在 1000ms 被摧毁，剩余 4 发彻底取消
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var victim = CreateDamageItem("w3_dest_victim", cooldownMs: 1000, damage: 10, multicast: 5, ammoMax: 1);
            var destroyer = CreateCustomItem(
                "w3_dest_src", "Destroyer",
                attrs: new() { ["CooldownMax"] = 1050, ["AmmoMax"] = 1 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardDestroy","Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                    }
                });
            p1.Hand.TryAddAuto(victim);
            p2.Hand.TryAddAuto(destroyer);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3011, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 4_000, SandstormEnabled = false });

            var casts = res.Events.Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == victim.InstanceId).ToList();
            Assert.Single(casts);
            Assert.Equal(950, casts[0].TimeMs);
        }

        // (b) TActionCardDisable 战中禁用（官方摧毁动作）：第 1 发后在 1000ms 被禁用，剩余 4 发彻底取消
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var victim = CreateDamageItem("w3_dis_victim", cooldownMs: 1000, damage: 10, multicast: 5, ammoMax: 1);
            var disabler = CreateCustomItem(
                "w3_dis_src", "Disabler",
                attrs: new() { ["CooldownMax"] = 1050, ["AmmoMax"] = 1 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardDisable","Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                    }
                });
            p1.Hand.TryAddAuto(victim);
            p2.Hand.TryAddAuto(disabler);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3012, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 4_000, SandstormEnabled = false });

            var casts = res.Events.Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == victim.InstanceId).ToList();
            Assert.Single(casts);
            Assert.Equal(950, casts[0].TimeMs);
        }

        // (c) 同帧禁用 + Immediate 立即修复：虽在同帧恢复存活并能走完下一轮冷却，但被中断的旧连发批次绝不得借尸还魂
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var victim = CreateDamageItem("w3_rep_victim", cooldownMs: 2000, damage: 10, multicast: 5, ammoMax: 2);
            var instantRepair = CreateCustomItem(
                "w3_instant_repair", "InstantRepair",
                attrs: new(),
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Priority = "Immediate",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardDisabled","Subject":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true}}"""),
                        Action = ParseNode("""{"$type":"TActionCardRepair","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true}}""")
                    }
                });
            var disabler = CreateCustomItem(
                "w3_rep_disabler", "RepDisabler",
                attrs: new() { ["CooldownMax"] = 2050, ["AmmoMax"] = 1 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardDisable","Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                    }
                });
            p1.Hand.TryAddAuto(victim);
            p1.Hand.TryAddAuto(instantRepair);
            p2.Hand.TryAddAuto(disabler);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3013, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 6_000, SandstormEnabled = false });

            var casts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == victim.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();

            // t=1950ms 首击 -> t=2000ms 同帧禁用并立即修复 -> 旧队列剩余 4 发全部作废（2200/2450/2700/2950 不得出现）
            Assert.DoesNotContain(casts, t => t > 1950 && t < 3950);
            // 修复生效后，第 2 轮在 t=3950ms 正常重新启动并打满新 5 发（共 1 + 5 = 6 发）
            Assert.Equal(new[] { 1950, 3950, 4200, 4450, 4700, 4950 }, casts.ToArray());
        }

        // (d) 战中变形（真实官方 Virus）：第 1 发后在 1000ms 被 Virus 变形替换，原卡剩余 4 发彻底取消
        {
            var virusTpl = repo.GetCard(OfficialVirusTemplateId)!;
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);

            var smallVictim = CreateDamageItem("w3_tf_victim", cooldownMs: 1000, damage: 10, multicast: 5, ammoMax: 1);
            var fastVirus = new CardInstance(virusTpl, CardTier.Silver, null, "w3_fast_virus");
            fastVirus.PermanentAdd["FlatCooldownReduction"] = 6950; // 8000 - 6950 = 1050ms -> 在 t=1000ms 触发变形

            p1.Hand.TryAddAuto(smallVictim);
            p2.Hand.TryAddAuto(fastVirus);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3014, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 4_000, SandstormEnabled = false });

            Assert.Contains(res.Events, e =>
                e.Type == CombatEventType.CardTransformed
                && e.Detail != null
                && e.Detail.StartsWith(smallVictim.InstanceId + "->", StringComparison.Ordinal));
            var oldCardCasts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == smallVictim.InstanceId)
                .ToList();
            Assert.Single(oldCardCasts);
            Assert.Equal(950, oldCardCasts[0].TimeMs);
        }
    }

    // =========================================================================
    // B124-3：触类旁通——Slow / Haste / 冷却变更不影响在途多动节拍；Charge/连波重叠严格 250ms 串行；击杀即时停队
    // =========================================================================

    [Fact]
    public void B124_QueuedMulticast_UnaffectedBySlowHasteCooldownChange_SerializesOverlap_AndStopsOnDeath()
    {
        var repo = Repo.Value;

        // (a) Slow 2000ms：仅减速第 2 轮冷却读条，绝不拉长已排队 4 连发（1950/2200/2450/2700ms）
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var multi4 = CreateDamageItem("w3_slow_m4", cooldownMs: 2000, damage: 5, multicast: 4, ammoMax: 2);
            var slower = CreateCustomItem(
                "w3_slower_2s", "Slower2s",
                attrs: new() { ["CooldownMax"] = 2000, ["AmmoMax"] = 1, ["SlowAmount"] = 2000 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardSlow","Target":{"$type":"TTargetCardSection","TargetSection":"OpponentHand"}}""")
                    }
                });
            p1.Hand.TryAddAuto(multi4);
            p2.Hand.TryAddAuto(slower);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3021, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 7_000, SandstormEnabled = false });

            var casts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == multi4.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();

            Assert.Equal(8, casts.Count);
            Assert.Equal(new[] { 1950, 2200, 2450, 2700 }, casts.Take(4).ToArray());
            // 2000ms Slow(0.5x) 期间只推进 1000ms，随后常速推进剩余 1000ms -> 第 2 轮在 4950ms 启动
            Assert.Equal(4950, casts[4]);
        }

        // (b) Haste 2000ms：仅加速第 2 轮冷却读条，绝不压缩已排队 4 连发（1950/2200/2450/2700ms）
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var multi4 = CreateDamageItem("w3_haste_m4", cooldownMs: 2000, damage: 5, multicast: 4, ammoMax: 2);
            var haster = CreateCustomItem(
                "w3_haster_2s", "Haster2s",
                attrs: new() { ["CooldownMax"] = 2000, ["AmmoMax"] = 1, ["HasteAmount"] = 2000 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardHaste","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true}}""")
                    }
                });
            p1.Hand.TryAddAuto(multi4);
            p1.Hand.TryAddAuto(haster);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3022, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 6_000, SandstormEnabled = false });

            var casts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == multi4.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();

            Assert.Equal(8, casts.Count);
            Assert.Equal(new[] { 1950, 2200, 2450, 2700 }, casts.Take(4).ToArray());
            // 2000ms Haste(2x) 仅需 1000ms 完成 2000ms CD -> 第 2 轮在 2950ms 启动
            Assert.Equal(2950, casts[4]);
        }

        // (c) 战中修改 CooldownMax（+2000ms）：仅影响第 2 轮周期，绝不改变在途 4 连发 250ms 间隔
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var multi4 = CreateDamageItem("w3_cdmod_m4", cooldownMs: 2000, damage: 5, multicast: 4, ammoMax: 2);
            var cdSlower = CreateCustomItem(
                "w3_cd_add_2s", "CdAdd2s",
                attrs: new() { ["CooldownMax"] = 2050, ["AmmoMax"] = 1 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""
                        {
                          "$type": "TActionCardModifyAttribute",
                          "AttributeType": "CooldownMax",
                          "Operation": "Add",
                          "Value": { "$type": "TFixedValue", "Value": 2000 },
                          "Target": { "$type": "TTargetCardSection", "TargetSection": "OpponentHand" }
                        }
                        """)
                    }
                });
            p1.Hand.TryAddAuto(multi4);
            p2.Hand.TryAddAuto(cdSlower);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3023, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 8_000, SandstormEnabled = false });

            var casts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == multi4.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();

            Assert.Equal(8, casts.Count);
            Assert.Equal(new[] { 1950, 2200, 2450, 2700 }, casts.Take(4).ToArray());
            // CD 涨到 4000ms 后第 2 轮于 5950ms 启动
            Assert.Equal(5950, casts[4]);
        }

        // (d) 1000ms CD + Multicast=5 波次首尾相接 & Charge 中途充能重叠：全部 10 发严格 250ms 串行，零同帧双发、零丢发
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var multi5 = CreateDamageItem("w3_overlap_m5", cooldownMs: 1000, damage: 5, multicast: 5, ammoMax: 2);
            var charger = CreateCustomItem(
                "w3_mid_charger", "MidCharger",
                attrs: new() { ["CooldownMax"] = 1300, ["AmmoMax"] = 1, ["ChargeAmount"] = 1000 },
                abilities: new()
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        ActiveIn = "HandOnly",
                        Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                        Action = ParseNode("""{"$type":"TActionCardCharge","Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true}}""")
                    }
                });
            p1.Hand.TryAddAuto(multi5);
            p1.Hand.TryAddAuto(charger);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3024, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 6_000, SandstormEnabled = false });

            var casts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == multi5.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();

            Assert.Equal(10, casts.Count);
            for (int i = 1; i < casts.Count; i++)
            {
                Assert.True(casts[i] - casts[i - 1] >= 250,
                    $"第 {i + 1} 发与第 {i} 发间距应 >= 250ms，实际 {casts[i - 1]}ms -> {casts[i]}ms");
            }
        }

        // (e) 无外源充能的 1000ms CD + Multicast=5 自然连波：第 1 波第 5 发 (1950ms) 与第 2 波满 CD (1950ms) 不得同帧双发，严格串行至 2200ms
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Dooley, 5000);
            var multi5 = CreateDamageItem("w3_natural_m5", cooldownMs: 1000, damage: 5, multicast: 5, ammoMax: 2);
            p1.Hand.TryAddAuto(multi5);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3025, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false,
                modifiers: new CombatModifiers { MaxDurationMsOverride = 5_000, SandstormEnabled = false });

            var casts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == multi5.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();

            Assert.Equal(new[] { 950, 1200, 1450, 1700, 1950, 2200, 2450, 2700, 2950, 3200 }, casts.ToArray());
        }

        // (f) 战中击杀提前结束：敌方仅 100 血，60 伤 5 连发在第 2 发击杀后必须立刻结束，剩余 3 发绝不再结算
        {
            var p1 = CreatePlayer("p1", HeroNames.Vanessa, 5000);
            var p2 = CreatePlayer("p2", HeroNames.Pygmalien, 100);
            var lethal5 = CreateDamageItem("w3_lethal_m5", cooldownMs: 1000, damage: 60, multicast: 5, ammoMax: 1);
            p1.Hand.TryAddAuto(lethal5);

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 3026, combatType: "PVP",
                recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

            var casts = res.Events
                .Where(e => e.Type == CombatEventType.CardFired && e.SourceCardInstanceId == lethal5.InstanceId)
                .Select(e => e.TimeMs)
                .ToList();

            Assert.Equal(new[] { 950, 1200 }, casts.ToArray());
            Assert.Equal("p1", res.WinnerPlayerId);
            Assert.Equal(1250, res.DurationMs);
        }
    }

    // =========================================================================
    // B121：战斗最大时长恢复官服 120s（2:00.00）、0..120s 纯正沙暴曲线与超时/平局结算全链路对齐
    // =========================================================================

    [Fact]
    public void B121_OfficialMaxDuration120s_PureSandstormCurve_AndExactTimeoutDrawRules()
    {
        var repo = Repo.Value;

        // 1) 常量硬锁定：对齐官方 BazaarConstants.skCombatSimMaxTime = 120_000（根除 300_000 5 分钟残留）
        Assert.Equal(120_000, CombatSimulator.OfficialCombatSimMaxTimeMs);
        Assert.Equal(120_000, CombatSimulator.MaxDurationMs);

        // 2) 双坦长局：双方都能扛住 0..120s 完整沙暴 -> 必须精确停在整秒 120_000ms (2:00.00)，零防永动畸变
        var tankP1 = CreatePlayer("player", HeroNames.Pygmalien, 5000);
        var tankP2 = CreatePlayer("opponent", HeroNames.Mak, 1000);
        tankP1.Hand.TryAddAuto(CreateShieldItem("w3_shield_a", cooldownMs: 1000, shield: 50000));
        tankP2.Hand.TryAddAuto(CreateShieldItem("w3_shield_b", cooldownMs: 1000, shield: 50000));

        var pvpTimeoutRes = CombatSimulator.Simulate(
            repo, tankP1, tankP2, seed: 3101, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false);

        Assert.Equal(120_000, pvpTimeoutRes.DurationMs);
        Assert.Equal(0, pvpTimeoutRes.DurationMs % 1000);
        Assert.True(pvpTimeoutRes.IsTimeout);
        Assert.False(pvpTimeoutRes.IsSimultaneousDeath);
        Assert.False(pvpTimeoutRes.IsDraw);
        Assert.Equal("player", pvpTimeoutRes.WinnerPlayerId);
        Assert.True(pvpTimeoutRes.Player1RemainingHp > 0 && pvpTimeoutRes.Player2RemainingHp > 0);
        Assert.Equal(0, pvpTimeoutRes.Anomalies?.SandstormAntiStallTicks ?? 0);

        // 校验 0..120s 完整原版沙暴曲线：20s 预警、30s 开吹首跳 1 伤、t<=35s 精确 30 跳 450 伤、全 120s 共 596 跳且末跳 119_850ms 为 1173 伤
        var warnEv = pvpTimeoutRes.Events.Single(e => e.Type == CombatEventType.SandstormWarning);
        Assert.Equal(20_000, warnEv.TimeMs);

        var sandTicks = pvpTimeoutRes.Events.Where(e => e.Type == CombatEventType.SandstormTick).ToList();
        Assert.Equal(596, sandTicks.Count);
        Assert.Equal(30_000, sandTicks[0].TimeMs);
        Assert.Equal(1, (int)sandTicks[0].Value);
        Assert.Equal(30, sandTicks.Count(t => t.TimeMs <= 35_000));
        Assert.Equal(450, sandTicks.Where(t => t.TimeMs <= 35_000).Sum(t => (int)t.Value));
        Assert.Equal(119_850, sandTicks[^1].TimeMs);
        Assert.Equal(1173, (int)sandTicks[^1].Value);

        // 3) 互换视角（低血方作 P1）与 PvE 超时：异步规则一律判当前玩家胜（Tie -> Player Win）
        var swappedRes = CombatSimulator.Simulate(
            repo, tankP2, tankP1, seed: 3101, combatType: "PVP",
            recordTimeline: false, recordEvents: false, syncPermanentChanges: false);
        Assert.Equal(120_000, swappedRes.DurationMs);
        Assert.True(swappedRes.IsTimeout);
        Assert.False(swappedRes.IsDraw);
        Assert.Equal("opponent", swappedRes.WinnerPlayerId);

        var pveTimeoutRes = CombatSimulator.Simulate(
            repo, tankP1, tankP2, seed: 3102, combatType: "PVE",
            recordTimeline: false, recordEvents: false, syncPermanentChanges: false);
        Assert.Equal(120_000, pveTimeoutRes.DurationMs);
        Assert.True(pveTimeoutRes.IsTimeout);
        Assert.False(pveTimeoutRes.IsDraw);
        Assert.Equal("player", pveTimeoutRes.WinnerPlayerId);

        // 4) 同步真人 PvP 透传 isDrawOverride=true 时：超时双存输出 IsDraw=true 且双方末帧均不置死、不发 CombatantDied
        var syncTimeoutSim = CombatSimConverter.ToCombatSim(
            pvpTimeoutRes,
            repo,
            new Dictionary<string, CardInstance>(),
            new Dictionary<string, CardInstance>(),
            Array.Empty<RunState.CardEntry>(),
            Array.Empty<RunState.CardEntry>(),
            isDrawOverride: true);
        Assert.True(syncTimeoutSim.IsDraw);
        Assert.False(syncTimeoutSim.Frames[^1].PlayerUpdates?.IsPlayerDead ?? false);
        Assert.False(syncTimeoutSim.Frames[^1].OpponentUpdates?.IsPlayerDead ?? false);
        Assert.DoesNotContain(syncTimeoutSim.Frames[^1].Events, e => e is CombatSimEventCombatantDied);

        // 5) 默认 CombatModifiers.FromRulesAndDay 保持 120s 官方上限（null -> 回落 MaxDurationMs = 120_000）
        var defaultMod = CombatModifiers.FromRulesAndDay(new CustomRunRuleSet(), day: 10, isBossRush: false, isPve: false);
        Assert.Null(defaultMod.MaxDurationMsOverride);
    }

    // =========================================================================
    // #2793-#2794：Day 37 无尽高频连携局不再在 ~1:07 (20k 事件) 截断停摆 + 10 亿血盾大治疗零 int32 溢出
    // =========================================================================

    [Fact]
    public void Wave3_HighFreqEndlessFight_DoesNotBlackoutPast20kEvents_AndOneBillionHpHealNeverOverflows()
    {
        var repo = Repo.Value;

        // 1) 三层事件预算常数锁定：软上限 >= 60k，可视动作硬上限 >= 90k，远超原 20k 截断悬崖
        Assert.True(CombatSimulator.MaxCombatEvents >= 60_000);
        Assert.True(CombatSimulator.HardMaxCombatEvents >= 90_000);

        // 2) 复现 M52A4C8DDC6E7.mp4 高频连携局（多张高频 x3 多动护盾/冻结/加速卡对抗高血坦克）：
        //    总事件数必然超过旧 20,000 硬上限，验证整场 120s 全程零截断且尾段依然正常发射 CardFired / FightEnded
        var p1 = CreatePlayer("player", HeroNames.Pygmalien, SafeMath.DefaultCombatMax);
        var p2 = CreatePlayer("opponent", HeroNames.Pygmalien, SafeMath.DefaultCombatMax);

        for (int i = 0; i < 8; i++)
        {
            p1.Hand.TryAddAuto(CreateCustomItem(
                $"w3_hf_engine_{i}", $"HfEngine{i}",
                attrs: new()
                {
                    ["CooldownMax"] = 1000,
                    ["Multicast"] = 3,
                    ["ShieldApplyAmount"] = 500_000,
                    ["HasteAmount"] = 1000,
                    ["FreezeAmount"] = 1000
                },
                abilities: new()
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
                            { "$type": "TActionPlayerShieldApply", "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" } },
                            { "$type": "TActionCardHaste", "Target": { "$type": "TTargetCardSection", "TargetSection": "SelfHand" } },
                            { "$type": "TActionCardFreeze", "Target": { "$type": "TTargetCardSection", "TargetSection": "OpponentHand" } }
                          ]
                        }
                        """)
                    }
                }));
        }
        p2.Hand.TryAddAuto(CreateShieldItem("w3_hf_opp_tank", cooldownMs: 1000, shield: 50_000_000));

        var hfRes = CombatSimulator.Simulate(
            repo, p1, p2, seed: 3201, combatType: "PVP",
            recordTimeline: false, recordEvents: true, syncPermanentChanges: false);

        Assert.Equal(120_000, hfRes.DurationMs);
        Assert.True(hfRes.Events.Count > 20_000,
            $"高频连携局必须顺利突破旧 20,000 硬上限而不停摆，实际 Events={hfRes.Events.Count}");
        Assert.Equal(0, hfRes.Anomalies?.EventTruncatedCount ?? 0);

        var lastCardFired = hfRes.Events.LastOrDefault(e => e.Type == CombatEventType.CardFired);
        Assert.NotNull(lastCardFired);
        Assert.True(lastCardFired!.TimeMs >= 118_000,
            $"尾段（118s~120s）必须持续发射 CardFired 驱动客户端动画，实际最后一次 CardFired 在 {lastCardFired.TimeMs}ms");
        Assert.Contains(hfRes.Events, e => e.Type == CombatEventType.FightEnded);

        // 3) 10 亿血量 + 10 亿护盾 + 9 亿单次治疗 + 血盾转化/清心吐纳海克斯：严禁 int32 加法溢负反杀
        var bigP1 = CreatePlayer("player", HeroNames.Pygmalien, SafeMath.DefaultCombatMax);
        var bigP2 = CreatePlayer("opponent", HeroNames.Vanessa, 5000);
        bigP1.Hand.TryAddAuto(CreateCustomItem(
            "w3_billion_healer", "BillionHealer",
            attrs: new()
            {
                ["CooldownMax"] = 1000,
                ["DamageAmount"] = 10_000
            },
            abilities: new()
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
                        { "$type": "TActionPlayerHeal", "ReferenceValue": { "$type": "TFixedValue", "Value": 1000000000 }, "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" } },
                        { "$type": "TActionPlayerShieldApply", "ReferenceValue": { "$type": "TFixedValue", "Value": 1000000000 }, "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" } },
                        { "$type": "TActionPlayerDamage", "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Opponent" } }
                      ]
                    }
                    """)
                }
            }));

        var bigMod = new CombatModifiers
        {
            P1HextechIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "hex_p_blood_to_aegis",
                "hex_s_cleanse_breath",
                "hex_s_field_bandage"
            },
            MaxDurationMsOverride = 10_000
        };
        var bigRes = CombatSimulator.Simulate(
            repo, bigP1, bigP2, seed: 3202, combatType: "PVP",
            recordTimeline: true, recordEvents: true, syncPermanentChanges: false,
            modifiers: bigMod);

        Assert.Equal("player", bigRes.WinnerPlayerId);
        Assert.Equal(SafeMath.DefaultCombatMax, bigRes.Player1RemainingHp);
        Assert.All(bigRes.Timeline, frame =>
        {
            Assert.True(frame.P1Hp > 0, $"10 亿血量超大治疗严禁 int32 溢负，t={frame.TimeMs}ms P1Hp={frame.P1Hp}");
            Assert.True(frame.P1Shield >= 0, $"10 亿护盾严禁 int32 溢负，t={frame.TimeMs}ms P1Shield={frame.P1Shield}");
        });
    }

    // =========================================================================
    // 测试辅助方法
    // =========================================================================

    private static PlayerState CreatePlayer(string id, string hero, int hp)
        => new(id, id, hero, initialHealthMax: hp, initialPrestige: 20, initialGold: 10, unlockedHandSlots: 10);

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static CardInstance CreateDamageItem(string id, int cooldownMs, int damage, int multicast, int ammoMax = 0)
    {
        var attrs = new Dictionary<string, double>
        {
            ["CooldownMax"] = cooldownMs,
            ["DamageAmount"] = damage,
            ["Multicast"] = multicast
        };
        if (ammoMax > 0)
            attrs["AmmoMax"] = ammoMax;

        return CreateCustomItem(
            id, id,
            attrs: attrs,
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""")
                }
            });
    }

    private static CardInstance CreateShieldItem(string id, int cooldownMs, int shield)
        => CreateCustomItem(
            id, id,
            attrs: new() { ["CooldownMax"] = cooldownMs, ["ShieldApplyAmount"] = shield },
            abilities: new()
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                    Action = ParseNode("""{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""")
                }
            });

    private static CardInstance CreateCustomItem(
        string id,
        string name,
        Dictionary<string, double>? attrs = null,
        Dictionary<string, AbilityDefinition>? abilities = null)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = attrs ?? new Dictionary<string, double>(),
            Abilities = abilities ?? new Dictionary<string, AbilityDefinition>(),
            Auras = new Dictionary<string, AuraDefinition>(),
            Tags = new List<string>()
        };
        return new CardInstance(tpl, CardTier.Bronze, null, id + "_inst");
    }
}
