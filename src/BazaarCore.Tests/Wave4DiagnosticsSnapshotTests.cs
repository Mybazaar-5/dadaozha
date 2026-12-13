using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Diagnostics;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 4 P0 全要素实战黑匣子诊断升级全链路回归与跨端契约测试：
/// 1. 6 大排错金矿模块全字段验证（版本/GameData.db/模式/海克斯、盘面+背包+技能/多附魔 ExtraEnchantments/Tiny/AuraTags/光环环路、货架选项+悬空检测、FlightRecorder 去重、脱敏自校验）；
/// 2. 最近 20 盘完整战斗实战日志持久化滚动轮转（超过 20 盘自动淘汰最旧、重启重读零丢失、60k/90k 裁切与上限截断、0ms/终局全卡属性、Top-5 触发）；
/// 3. 脱敏自校验防火墙（Bearer Token / 密码哈希 / 邮箱 / 非回环私服 IP 100% 抹除且保留合法 JSON 与 127.0.0.1 / 16.7.0）；
/// 4. GET /api/diagnostics/incident-snapshot 真实 HTTP 鉴权与多租户隔离（回环免密、无效 Bearer 401、远程未鉴权 401、远程 Bearer 严格隔离他人对局与战斗日志、text/json 双格式）；
/// 5. PC Launcher / PC Hub / Android 三端接入与服务端挂载契约校验。
/// </summary>
public sealed class Wave4DiagnosticsSnapshotTests
{
    private static string ResolveMainRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln"))
                && Directory.Exists(Path.Combine(dir.FullName, "src", "BazaarServer")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能从测试目录定位 Bazaar.sln 根目录。");
    }

    private static RunState BuildRichTestRun(
        GameDataRepository repo,
        CardPool pool,
        string runId,
        string? accountId = null)
    {
        var run = new RunState
        {
            RunId = runId,
            AccountId = accountId,
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Pygmalien,
            PlayMode = EPlayMode.Unranked,
            Day = 12,
            Hour = 4,
            State = ERunState.Encounter,
            Victories = 8,
            Defeats = 1,
            UnlockedSlots = 0b00_1111_1111,
            MasterSeed = 20261213,
            SeedText = "DIAG-SEED-01",
            StartSelectionDone = true,
            CurrentEncounterId = repo.AllEncounters.First().Id,
            RerollCost = 4,
            RerollsRemaining = 2,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.CustomRules.SpecialModeId = ESpecialModeId.MultiEnchant;
        run.CustomRules.IsEndless = true;
        run.CustomRules.MutatorIds.Add(MutatorCatalog.AllEnchanted);
        run.ActiveHextechIds.Add("hex_p_prismatic_armory");
        run.ActiveHextechIds.Add("hex_p_pocket_fold");
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 10);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, 5);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 120);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 18);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 14);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 3200);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 3200);

        // 手牌 1：带双附魔（主 Shielded + 副 Fiery）、Tiny 属性缩格、光环追加标签 Weapon 与高额数值
        var mediumTpl = repo.AllItems.First(c =>
            string.Equals(c.Size, "Medium", StringComparison.OrdinalIgnoreCase)
            && c.Enchantments != null
            && c.Enchantments.ContainsKey("Shielded")
            && c.Enchantments.ContainsKey("Fiery"));
        var handCoreA = new CardInstance(mediumTpl, CardTier.Diamond, instanceId: "itm_hand_a");
        handCoreA.StartSlot = 2;
        handCoreA.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        handCoreA.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: 3);
        handCoreA.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        handCoreA.ModifyAttribute("DamageAmount", "Add", 350, DurationTarget.Permanent);
        handCoreA.ModifyAttribute("ShieldApplyAmount", "Add", 1425, DurationTarget.Permanent);
        handCoreA.ModifyAttribute("BurnApplyAmount", "Add", 12, DurationTarget.Permanent);
        handCoreA.ModifyAttribute("SellPrice", "Add", 44, DurationTarget.Permanent);
        handCoreA.ModifyAttribute("Multicast", "Add", 2, DurationTarget.Permanent);
        handCoreA.ApplyAuraAddTag("Weapon");

        var handEntryA = new RunState.CardEntry
        {
            InstanceId = "itm_hand_a",
            TemplateId = Guid.Parse(mediumTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Enchantment = EEnchantmentType.Shielded,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_2,
        };
        handEntryA.Attributes[ECardAttributeType.SellPrice] = 44;
        handEntryA.BindAlignedCoreCard(handCoreA);
        run.Cards[handEntryA.InstanceId] = handEntryA;

        // 手牌 2：与手牌 1 形成局外光环双向成环依赖，测试无副作用环路检测
        var smallTpl = repo.AllItems.First(c =>
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(c.Id, mediumTpl.Id, StringComparison.OrdinalIgnoreCase));
        var handCoreB = new CardInstance(smallTpl, CardTier.Gold, instanceId: "itm_hand_b");
        handCoreB.StartSlot = 6;
        handCoreB.ModifyAttribute("ShieldApplyAmount", "Add", 999999, DurationTarget.Permanent);
        var handEntryB = new RunState.CardEntry
        {
            InstanceId = "itm_hand_b",
            TemplateId = Guid.Parse(smallTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_6,
        };
        handEntryB.Attributes[ECardAttributeType.SellPrice] = 999999;
        handEntryB.BindAlignedCoreCard(handCoreB);
        run.Cards[handEntryB.InstanceId] = handEntryB;

        run.LastOutOfCombatAuraTargets["itm_hand_a|aura_1"] = new HashSet<string>(StringComparer.Ordinal) { "C:itm_hand_b" };
        run.LastOutOfCombatAuraTargets["itm_hand_b|aura_2"] = new HashSet<string>(StringComparer.Ordinal) { "C:itm_hand_a" };

        // 背包 1 张 + 技能 1 张
        var stashCore = new CardInstance(smallTpl, CardTier.Silver, instanceId: "itm_stash_1");
        stashCore.StartSlot = 0;
        var stashEntry = new RunState.CardEntry
        {
            InstanceId = "itm_stash_1",
            TemplateId = Guid.Parse(smallTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Silver,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Stash,
            Socket = EContainerSocketId.Socket_0,
        };
        stashEntry.BindAlignedCoreCard(stashCore);
        run.Cards[stashEntry.InstanceId] = stashEntry;

        var skillTpl = repo.AllSkills.First();
        var skillCore = new CardInstance(skillTpl, CardTier.Diamond, instanceId: "skl_1");
        var skillEntry = new RunState.CardEntry
        {
            InstanceId = "skl_1",
            TemplateId = Guid.Parse(skillTpl.Id),
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            Section = null,
        };
        skillEntry.BindAlignedCoreCard(skillCore);
        run.Cards[skillEntry.InstanceId] = skillEntry;

        // 货架选项：1 个正常卡 + 1 个悬空实例 ID
        var shelfCore = new CardInstance(smallTpl, CardTier.Bronze, instanceId: "sel_opt_1");
        var shelfEntry = new RunState.CardEntry
        {
            InstanceId = "sel_opt_1",
            TemplateId = Guid.Parse(smallTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = null,
        };
        shelfEntry.Attributes[ECardAttributeType.BuyPrice] = 6;
        shelfEntry.BindAlignedCoreCard(shelfCore);
        run.Cards[shelfEntry.InstanceId] = shelfEntry;
        run.SelectionSet.Add("sel_opt_1");
        run.SelectionSet.Add("sel_dangling_ghost_999");

        return run;
    }

    private static CombatResult BuildSyntheticCombatResult(
        string winnerPlayerId,
        int durationMs,
        int totalEvents,
        int truncatedCount,
        int auraNonConvergentCount,
        bool circuitBroken)
    {
        var events = new List<CombatEvent>(totalEvents);
        // 构造若干真实 CardFired / DamageApplied / ShieldApplied 事件用于校验 Top-5 触发统计
        for (int i = 0; i < 12; i++)
        {
            events.Add(new CombatEvent
            {
                TimeMs = i * 500,
                Type = CombatEventType.CardFired,
                SourcePlayerId = "player",
                SourceCardInstanceId = "itm_hand_b",
            });
            events.Add(new CombatEvent
            {
                TimeMs = i * 500 + 10,
                Type = CombatEventType.ShieldApplied,
                SourcePlayerId = "player",
                SourceCardInstanceId = "itm_hand_b",
                Value = 5000,
            });
        }
        for (int i = 0; i < 6; i++)
        {
            events.Add(new CombatEvent
            {
                TimeMs = i * 1000,
                Type = CombatEventType.CardFired,
                SourcePlayerId = "player",
                SourceCardInstanceId = "itm_hand_a",
            });
            events.Add(new CombatEvent
            {
                TimeMs = i * 1000 + 10,
                Type = CombatEventType.DamageApplied,
                SourcePlayerId = "player",
                SourceCardInstanceId = "itm_hand_a",
                Value = 350,
            });
        }
        while (events.Count < totalEvents)
        {
            events.Add(new CombatEvent
            {
                TimeMs = durationMs - 10,
                Type = CombatEventType.CardAttributeModified,
                SourcePlayerId = "player",
                SourceCardInstanceId = "itm_hand_b",
            });
        }

        var anomalies = new CombatAnomalySummary(
            StatGainBudgetHits: 1,
            TickActionBudgetHits: 0,
            DispatchDepthHits: 0,
            IcdQueueDropped: 0,
            EventTruncatedCount: truncatedCount,
            NumericSanitizedCount: 0,
            AuraNonConvergentCount: auraNonConvergentCount,
            SandstormAntiStallTicks: 2,
            TotalActionCircuitBroken: circuitBroken,
            TotalActionsExecuted: totalEvents,
            AnomalyCodes: truncatedCount > 0
                ? new List<string> { "COMBAT_EVENT_TRUNCATED" }
                : new List<string>());

        return new CombatResult
        {
            WinnerPlayerId = winnerPlayerId,
            LoserPlayerId = winnerPlayerId == "player" ? "opponent" : "player",
            Player1Hero = "Pygmalien",
            Player2Hero = "Vanessa",
            DurationMs = durationMs,
            Player1RemainingHp = winnerPlayerId == "player" ? 2100 : 0,
            Player2RemainingHp = winnerPlayerId == "player" ? 0 : 880,
            Player1TotalDamageDealt = 4500,
            Player2TotalDamageDealt = 2200,
            Player1TotalShieldGained = 120000,
            Player2TotalShieldGained = 600,
            Events = events,
            Timeline = new List<CombatTickState>
            {
                new CombatTickState
                {
                    TimeMs = 0,
                    P1Hp = 3200, P1MaxHp = 3200, P1Shield = 0,
                    P2Hp = 3000, P2MaxHp = 3000, P2Shield = 0,
                },
                new CombatTickState
                {
                    TimeMs = durationMs,
                    P1Hp = winnerPlayerId == "player" ? 2100 : 0,
                    P1MaxHp = 3200,
                    P1Shield = 999999,
                    P1Burn = 12,
                    P2Hp = winnerPlayerId == "player" ? 0 : 880,
                    P2MaxHp = 3000,
                    P2Shield = 0,
                    SandstormActive = durationMs >= 30000,
                    SandstormNextDamage = durationMs >= 30000 ? 450 : 0,
                    Cards = new List<CardCooldownFrame>
                    {
                        new CardCooldownFrame
                        {
                            InstanceId = "itm_hand_a",
                            DamageAmount = 350,
                            ShieldApplyAmount = 1425,
                            BurnApplyAmount = 12,
                            SellPrice = 44,
                            CooldownMaxMs = 4000,
                            Multicast = 3,
                            Tags = new[] { "Property", "Weapon" },
                        },
                        new CardCooldownFrame
                        {
                            InstanceId = "itm_hand_b",
                            ShieldApplyAmount = 999999,
                            SellPrice = 999999,
                            CooldownMaxMs = 3000,
                            Tags = new[] { "Tool" },
                        },
                    },
                },
            },
            Anomalies = anomalies,
        };
    }

    [Fact]
    public void IncidentSnapshot_AllSixModules_CapturesMultiEnchantments_Tiny_AuraCycle_Hextech_AndShelf()
    {
        var fx = SharedGameDataFixture.Shared;
        var run = BuildRichTestRun(fx.Repo, fx.Pool, "run_diag_six_mod");
        var beforeAuraNonConv = CoreAnomalyCounters.Snapshot().AuraNonConvergent;

        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_diag_six_" + Guid.NewGuid().ToString("N"));
        try
        {
            var recorder = new FlightRecorderService(tempDir);
            recorder.RecordRunHeader(run);
            recorder.RecordAnomaly(run.RunId, "TEST_WIRE_FIX", "发现异常日志 Bearer secret_tok_999888 与私服 203.0.113.42");
            recorder.RecordAnomaly(run.RunId, "TEST_WIRE_FIX", "发现异常日志 Bearer secret_tok_999888 与私服 203.0.113.42");

            var snap = IncidentSnapshotBuilder.BuildSnapshot(
                activeRun: run,
                activeSession: null,
                repo: fx.Repo,
                modHost: null,
                ghostPool: null,
                errorRing: new DiagnosticsRingBuffer(),
                flightRecorder: recorder,
                persistence: null,
                serverStartTimestamp: 0,
                maxCombats: 20,
                maxFlightEvents: 40);

            // 验证只读快照检测成环光环时严禁误增 CoreAnomalyCounters
            Assert.Equal(beforeAuraNonConv, CoreAnomalyCounters.Snapshot().AuraNonConvergent);

            // Module 1: 运行态与 GameData.db + 模式 + 海克斯
            Assert.False(string.IsNullOrWhiteSpace(snap.Runtime.ServerVersion));
            Assert.True(snap.Runtime.GameData.TotalCards >= 3000);
            Assert.NotNull(snap.Runtime.ActiveMode);
            Assert.Equal("MultiEnchant", snap.Runtime.ActiveMode!.PrimaryMode);
            Assert.True(snap.Runtime.ActiveMode.IsEndless);
            Assert.Contains(snap.Runtime.ActiveHextechs, h => h.Id == "hex_p_prismatic_armory" && !string.IsNullOrWhiteSpace(h.NameZh));
            Assert.Contains(snap.Runtime.ActiveHextechs, h => h.Id == "hex_p_pocket_fold");

            // Module 2: 盘面 + 背包 + 技能 + 多附魔 + Tiny + AuraTags + 光环成环
            Assert.NotNull(snap.ActiveRun);
            Assert.Equal(2, snap.ActiveRun!.Hand.Count);
            Assert.Single(snap.ActiveRun.Stash);
            Assert.Single(snap.ActiveRun.Skills);

            var cardA = Assert.Single(snap.ActiveRun.Hand, c => c.InstanceId == "itm_hand_a");
            Assert.Equal(2, cardA.SlotIndex);
            Assert.True(cardA.IsTiny);
            Assert.Equal("Shielded", cardA.Enchantment);
            Assert.Contains("Fiery", cardA.ExtraEnchantments);
            Assert.Contains("Weapon", cardA.AuraTags);
            Assert.DoesNotContain("Tiny", cardA.BaseTags, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("Tiny", cardA.ExtraTags, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("Tiny", cardA.AuraTags, StringComparer.OrdinalIgnoreCase);
            int expectedShieldA = (int)Math.Round(run.Cards["itm_hand_a"].CoreCard!.GetAttribute("ShieldApplyAmount"));
            Assert.Equal(expectedShieldA, cardA.Shield);
            Assert.True(cardA.Shield >= 1425);
            Assert.Equal(44, cardA.Value);
            Assert.True(snap.ActiveRun.AuraState.HasActiveCyclicAura);
            Assert.True(snap.ActiveRun.AuraState.CyclicAuraCardNames.Count >= 2);

            // Module 4: FlightRecorder 去重与脱敏
            var dupAnom = Assert.Single(snap.FlightEvents, e => e.Code == "TEST_WIRE_FIX");
            Assert.Equal(2, dupAnom.RepeatCount);
            Assert.DoesNotContain("secret_tok_999888", dupAnom.Summary);
            Assert.DoesNotContain("203.0.113.42", dupAnom.Summary);

            // Module 5: 货架选项与悬空检测
            Assert.NotNull(snap.EncounterAndShelf);
            Assert.Equal(2, snap.EncounterAndShelf!.Options.Count);
            Assert.Contains(snap.EncounterAndShelf.Options, o => !o.Dangling && o.BuyPrice == 6);
            Assert.Contains(snap.EncounterAndShelf.Options, o => o.Dangling && o.InstanceId == "sel_dangling_ghost_999");

            // Module 6: Text & JSON 双格式渲染与脱敏自校验
            Assert.True(snap.Redaction.Verified);
            string text = IncidentSnapshotBuilder.RenderCompactText(snap);
            Assert.Contains("incident-snapshot-v2", text);
            Assert.Contains("ench=[Shielded,+Fiery]", text);
            Assert.Contains("+Tiny", text);
            Assert.Contains("+aura[Weapon]", text);
            Assert.Contains("<DANGLING>", text);
            Assert.Contains("[RedactionSelfCheck] Verified=True", text);
            Assert.DoesNotContain("secret_tok_999888", text);
            Assert.DoesNotContain("203.0.113.42", text);

            string json = IncidentSnapshotBuilder.RenderSafeJson(snap);
            using var doc = JsonDocument.Parse(json);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RecentCombatDiagStore_Persists20Combats_RotatesOldest_SurvivesRestart_AndCaptures60kTrimAndTop5()
    {
        var fx = SharedGameDataFixture.Shared;
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_diag_20c_" + Guid.NewGuid().ToString("N"));
        try
        {
            var recorder = new FlightRecorderService(tempDir);
            IncidentSnapshotBuilder.BindRuntimeServices(fx.Repo, null);

            var run = BuildRichTestRun(fx.Repo, fx.Pool, "run_20_combats", accountId: "acc_owner_1");
            for (int i = 1; i <= 25; i++)
            {
                run.Day = (uint)i;
                run.Hour = i % 2 == 0 ? 6u : 3u;
                bool isLast = i == 25;
                var combatResult = BuildSyntheticCombatResult(
                    winnerPlayerId: i % 3 == 0 ? "opponent" : "player",
                    durationMs: isLast ? 76550 : (8000 + i * 250),
                    totalEvents: isLast ? 62_000 : (30 + i),
                    truncatedCount: isLast ? 1234 : 0,
                    auraNonConvergentCount: isLast ? 2 : 0,
                    circuitBroken: isLast);

                recorder.RecordCombatCheckpoint(
                    run,
                    combatResult,
                    opponentLabel: $"Opp_{i:D2}",
                    isPvp: i % 2 == 0,
                    combatSeed: 1000 + i);
            }

            // 1. 内存中严格轮转保留最近 20 盘（第 6..25 盘，最新在前）
            Assert.Equal(RecentCombatDiagStore.MaxRecentCombats, recorder.CombatDiagnostics.Count);
            var inMem = recorder.CombatDiagnostics.GetRecent(20);
            Assert.Equal(20, inMem.Count);
            Assert.Equal(25u, inMem[0].Day);
            Assert.Equal(6u, inMem[^1].Day);

            // 2. 磁盘持久化文件存在且严格 20 行（不膨胀）
            string jsonlPath = Path.Combine(tempDir, "recent_combats_diag.jsonl");
            Assert.True(File.Exists(jsonlPath));
            var diskLines = File.ReadAllLines(jsonlPath, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
            Assert.Equal(20, diskLines.Length);

            // 3. 模拟服务端重启：重新实例化 RecentCombatDiagStore 从磁盘恢复全部 20 盘完整实战细节
            var reloadedStore = new RecentCombatDiagStore(jsonlPath);
            var reloaded = reloadedStore.GetRecent(20);
            Assert.Equal(20, reloaded.Count);

            var latest = reloaded[0];
            Assert.Equal(25u, latest.Day);
            Assert.Equal(76550, latest.DurationMs);
            Assert.Equal(62_000, latest.TotalEvents);
            Assert.True(latest.HitTieredTrim60k);
            Assert.False(latest.HitHardCap90k);
            Assert.Equal(1234, latest.EventTruncatedCount);
            Assert.Equal(2, latest.AuraNonConvergentCount);
            Assert.True(latest.HasCyclicAura);
            Assert.True(latest.TotalActionCircuitBroken);
            Assert.Equal(3200, latest.StartVitals.PlayerHp);
            Assert.Equal(999999, latest.EndVitals.PlayerShield);
            Assert.True(latest.EndVitals.SandstormActive);

            // 战前全卡多附魔 + 战终卡牌最终数值 + Top-5 触发
            var preA = Assert.Single(latest.PreCombatHand, c => c.InstanceId == "itm_hand_a");
            Assert.Equal("Shielded", preA.Enchantment);
            Assert.Contains("Fiery", preA.ExtraEnchantments);
            Assert.True(preA.IsTiny);

            var endB = Assert.Single(latest.EndCombatCards, c => c.InstanceId == "itm_hand_b");
            Assert.Equal(999999, endB.Shield);
            Assert.Equal(999999, endB.Value);

            Assert.True(latest.TopTriggeredCards.Count >= 2);
            Assert.Equal("itm_hand_b", latest.TopTriggeredCards[0].InstanceId);
            Assert.Equal(12, latest.TopTriggeredCards[0].FireCount);

            // 4. 20 盘整包紧凑文本输出完整可读且严格 <= 256 KB
            var snap = IncidentSnapshotBuilder.BuildSnapshot(
                activeRun: run,
                activeSession: null,
                repo: fx.Repo,
                modHost: null,
                ghostPool: null,
                errorRing: null,
                flightRecorder: recorder,
                persistence: null,
                serverStartTimestamp: 0,
                maxCombats: 20,
                combatStoreOverride: reloadedStore);
            string text = IncidentSnapshotBuilder.RenderCompactText(snap, IncidentSnapshotBuilder.HardMaxTextBytes);
            Assert.True(Encoding.UTF8.GetByteCount(text) <= IncidentSnapshotBuilder.HardMaxTextBytes);
            Assert.Contains("(20/20 盘", text);
            Assert.Contains("#1 [", text);
            Assert.Contains("#20 [", text);
            Assert.Contains("TRIM[60k=True,90k=False,dropped=1234]", text);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IncidentSnapshotRedactor_ScrubsAllSensitiveSecrets_AndPreservesValidJsonAndSafeValues()
    {
        string dirtyJson = """
        {
          "serverVersion": "16.7.0",
          "loopback": "http://127.0.0.1:8080",
          "auth": "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.SuperSecretPayloadToken12345",
          "planner": "pln_secret_session_abc12345",
          "passwordHash": "$2b$12$abcdefghijklmnopqrstuv1234567890ABCDEF",
          "email": "boss.player@private-mail.example.com",
          "privateServer": "http://203.0.113.42:8080/api/test",
          "lanServer": "http://192.168.10.42:9000",
          "credUrl": "https://admin:TopSecret999@198.51.100.77/upload",
          "localPath": "C:\\Users\\RealPlayerName\\AppData\\LocalLow"
        }
        """;

        var (clean, verify) = IncidentSnapshotRedactor.SanitizeAndVerify(dirtyJson);

        Assert.True(verify.Passed, "脱敏自校验必须通过，实际残留: " + string.Join(",", verify.DetectedCategories));
        Assert.Empty(IncidentSnapshotRedactor.DetectLeaks(clean));

        // 敏感内容 100% 抹除
        Assert.DoesNotContain("SuperSecretPayloadToken12345", clean);
        Assert.DoesNotContain("pln_secret_session_abc12345", clean);
        Assert.DoesNotContain("$2b$12$", clean);
        Assert.DoesNotContain("boss.player@private-mail.example.com", clean);
        Assert.DoesNotContain("203.0.113.42", clean);
        Assert.DoesNotContain("192.168.10.42", clean);
        Assert.DoesNotContain("198.51.100.77", clean);
        Assert.DoesNotContain("TopSecret999", clean);
        Assert.DoesNotContain("RealPlayerName", clean);

        // 合法非敏感信息完整保留且 JSON 结构合法可解析
        Assert.Contains("16.7.0", clean);
        Assert.Contains("127.0.0.1", clean);
        using var doc = JsonDocument.Parse(clean);
        Assert.Equal("16.7.0", doc.RootElement.GetProperty("serverVersion").GetString());
    }

    [Fact]
    public async Task IncidentSnapshotEndpoint_EnforcesAuth_Loopback_MultiTenantIsolation_AndFormats()
    {
        var fx = SharedGameDataFixture.Shared;
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_diag_ep_" + Guid.NewGuid().ToString("N"));
        string stateDir = Path.Combine(tempDir, "state");
        Directory.CreateDirectory(stateDir);

        string dbPath = Path.Combine(stateDir, "bazaar.db");
        var db = new Persistence(dbPath);
        var accounts = new AccountStore(db);
        var sessions = new SessionStore();
        var plannerSessions = new PlannerSessionStore();
        var diagRing = new DiagnosticsRingBuffer();
        var combatStore = new RecentCombatDiagStore(Path.Combine(stateDir, "recent_combats_diag.jsonl"));

        var loginA = accounts.LoginByNameWithSecret("diag_alice", "Secret#123", allowAutoBindSecret: true);
        var loginB = accounts.LoginByNameWithSecret("diag_bob", "Secret#456", allowAutoBindSecret: true);
        Assert.True(loginA.Ok && loginA.Account != null && loginA.Tokens != null);
        Assert.True(loginB.Ok && loginB.Account != null && loginB.Tokens != null);

        string accIdA = loginA.Account!.AccountId.ToString("N");
        string accIdB = loginB.Account!.AccountId.ToString("N");
        string bearerA = loginA.Tokens!.AccessToken;

        var sessA = sessions.Create(accIdA, "diag_alice", new InitializeRunCommand { PlayMode = EPlayMode.Unranked, SelectedHero = EHero.Pygmalien });
        var sessB = sessions.Create(accIdB, "diag_bob", new InitializeRunCommand { PlayMode = EPlayMode.Unranked, SelectedHero = EHero.Vanessa });
        var runA = BuildRichTestRun(fx.Repo, fx.Pool, sessA.RunId, accIdA);
        var runB = BuildRichTestRun(fx.Repo, fx.Pool, sessB.RunId, accIdB);
        SessionRegistry.Attach(sessA.Sid, runA, null!);
        SessionRegistry.Attach(sessB.Sid, runB, null!);

        // 分别记录 A 与 B 的战斗日志
        var combatA = IncidentSnapshotBuilder.BuildCombatDiagRecord(
            runA, BuildSyntheticCombatResult("player", 12000, 40, 0, 0, false), "Opp_For_Alice", true, 101, combatStore, fx.Repo, null);
        var combatB = IncidentSnapshotBuilder.BuildCombatDiagRecord(
            runB, BuildSyntheticCombatResult("opponent", 15000, 50, 0, 0, false), "Opp_For_Bob", true, 202, combatStore, fx.Repo, null);
        combatStore.Record(combatA);
        combatStore.Record(combatB);

        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(accounts);
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton(plannerSessions);
        builder.Services.AddSingleton(diagRing);
        builder.Services.AddSingleton<GameDataRepository>(fx.Repo);

        var app = builder.Build();
        IncidentSnapshotEndpoints.Map(app, combatStoreOverride: combatStore);

        try
        {
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            // 1. 本机直连回环免密（JSON 格式）
            using (var resp = await http.GetAsync("/api/diagnostics/incident-snapshot?format=json&combats=20"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("no-store", resp.Headers.CacheControl?.ToString());
                string body = await resp.Content.ReadAsStringAsync();
                var root = JsonNode.Parse(body)!;
                Assert.True(root["ok"]!.GetValue<bool>());
                Assert.Equal("incident-snapshot-v2", root["schemaVersion"]!.GetValue<string>());
                Assert.Equal(2, root["recentCombats"]!.AsArray().Count);
            }

            // 2. 本机直连回环免密（Text 格式）
            using (var resp = await http.GetAsync("/api/diagnostics/incident-snapshot?format=text&combats=20"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("text/plain", resp.Content.Headers.ContentType?.MediaType);
                string text = await resp.Content.ReadAsStringAsync();
                Assert.Contains("大盗扎实战黑匣子快照", text);
                Assert.Contains("[RedactionSelfCheck] Verified=True", text);
                Assert.Contains("Opp_For_Alice", text);
            }

            // 3. 携带无效 Bearer Token：即便回环也必须 401 绝不降级
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/diagnostics/incident-snapshot"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "invalid_forged_token_xyz");
                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 4. 非回环（反代头）无凭证：必须 401
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/diagnostics/incident-snapshot"))
            {
                req.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 5. 非回环携带 Alice 的有效 Bearer：仅返回 Alice 的活局与 Alice 的战斗日志，绝不泄露 Bob 与 Token/IP
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/diagnostics/incident-snapshot?format=json&combats=20"))
            {
                req.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerA);
                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                string body = await resp.Content.ReadAsStringAsync();
                var root = JsonNode.Parse(body)!;
                Assert.Equal(runA.RunId, root["activeRun"]!["runId"]!.GetValue<string>());
                var combats = root["recentCombats"]!.AsArray();
                Assert.Single(combats);
                Assert.Equal("Opp_For_Alice", combats[0]!["opponentName"]!.GetValue<string>());
                Assert.DoesNotContain("Opp_For_Bob", body);
                Assert.DoesNotContain(runB.RunId, body);
                Assert.DoesNotContain(bearerA, body);
                Assert.DoesNotContain("203.0.113.9", body);
            }
        }
        finally
        {
            SessionRegistry.Detach(sessA.Sid);
            SessionRegistry.Detach(sessB.Sid);
            try { await app.StopAsync(); } catch { }
            await app.DisposeAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TriClientIntegrationContract_Server_PcLauncher_Hub_AndAndroid_AllWireIncidentSnapshot()
    {
        string repoRoot = ResolveMainRepoRoot();

        // 1. 服务端路由挂载与 FlightRecorder 自动落盘挂钩
        string moduleSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarServer", "Endpoints", "MultiplayerEndpointModule.cs"));
        Assert.Contains("IncidentSnapshotEndpoints.Map(app);", moduleSrc, StringComparison.Ordinal);

        string flightSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarServer", "Diagnostics", "FlightRecorderService.cs"));
        Assert.Contains("RecentCombatDiagStore", flightSrc, StringComparison.Ordinal);
        Assert.Contains("IncidentSnapshotBuilder.RecordCombatFromCheckpoint", flightSrc, StringComparison.Ordinal);

        // 2. PC BazaarLauncher 接入与 256KB / gzip / 强脱敏
        string pcBundlerSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarLauncher", "Core", "PcDiagnosticsBundler.cs"));
        Assert.Contains("/api/diagnostics/incident-snapshot?format=text&combats=20", pcBundlerSrc, StringComparison.Ordinal);
        Assert.Contains("256 * 1024", pcBundlerSrc, StringComparison.Ordinal);
        Assert.Contains("<REDACTED_EMAIL>", pcBundlerSrc, StringComparison.Ordinal);
        Assert.Contains("<REDACTED_IP>", pcBundlerSrc, StringComparison.Ordinal);

        // 3. PC BazaarHub 接入：精简文本 + ZIP 同步附带 incident_snapshot.txt & .json
        string hubDiagSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarHub", "Services", "DiagnosticsExportService.cs"));
        Assert.Contains("TryFetchServerIncidentSnapshotAsync", hubDiagSrc, StringComparison.Ordinal);
        Assert.Contains("/api/diagnostics/incident-snapshot?format=", hubDiagSrc, StringComparison.Ordinal);
        Assert.Contains("\"incident_snapshot.txt\"", hubDiagSrc, StringComparison.Ordinal);
        Assert.Contains("\"incident_snapshot.json\"", hubDiagSrc, StringComparison.Ordinal);
        Assert.Contains("<REDACTED_EMAIL>", hubDiagSrc, StringComparison.Ordinal);
        Assert.Contains("<REDACTED_IP>", hubDiagSrc, StringComparison.Ordinal);

        // 4. Android BazaarDiagnostics.java 跨仓契约校验
        string androidDiagPath = Path.Combine(Directory.GetParent(repoRoot)?.FullName ?? repoRoot, "thebazaar-android", "launcher-java", "com", "bazaar", "selfhosted", "BazaarDiagnostics.java");
        if (File.Exists(androidDiagPath))
        {
            string androidSrc = File.ReadAllText(androidDiagPath);
            Assert.Contains("/api/diagnostics/incident-snapshot?format=text&combats=20", androidSrc, StringComparison.Ordinal);
            Assert.Contains("fetchLocalIncidentSnapshot", androidSrc, StringComparison.Ordinal);
            Assert.Contains("256 * 1024", androidSrc, StringComparison.Ordinal);
            Assert.Contains("[REDACTED_EMAIL]", androidSrc, StringComparison.Ordinal);
            Assert.Contains("[REDACTED_IP]", androidSrc, StringComparison.Ordinal);
        }
    }
}
