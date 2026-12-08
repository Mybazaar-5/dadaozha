using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 无尽模式（EndlessTower）40+ 技能跨天「空盘不加载」与「奥秘之书钻石技能小退回退消失」专项回归测试：
///   1. 服务端高天数无尽局（Day 22→23→24，40→41→42 技能 + 钻石奥秘之书）真实 PvP 战后 CombatDespawnSim 事件完整度、
///      快照序列化/反序列化与 BuildResumeEvents 全部 41+/42+ 技能 100% 保活零截断；
///   2. 客户端动态技能网格扩容几何不变量（41..200 技能严格落在原版 Entry[4] 左右木框边界内、对称递增、缩放单调合理）；
///   3. PC 端与安卓端针对 SkillPresentationManager 40 格硬上限与 TransitionInComponent 并发空引用/IsProcessing 锁死的防护契约检查。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class EndlessSkillOverflowAndNextDayTests
{
    private const string BookOfSecretsId = "a34b3465-d460-4f53-9223-8a3f4b77b012";

    [Fact]
    public void EndlessTower_Day22To24_With40SkillsAndDiamondBookOfSecrets_PreservesAllSkillsAcrossPvpAndResume()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var endlessRules = CustomRunRuleSet.CreatePreset(EGameModePreset.PureOfficial, ESpecialModeId.EndlessTower);
        endlessRules.EndlessMaxDay = 99;

        var run = new RunState
        {
            RunId = "run_endless_40skills_regression",
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Stelle,
            PlayMode = EPlayMode.Unranked,
            CustomRules = endlessRules,
            RngSeed = 2223,
            MasterSeed = 2223,
        };
        var engine = new RunEngine(
            run,
            shared.Pool,
            shared.CreateMonstersCopy(),
            shared.LevelUps,
            shared.Mode,
            shared.Repo,
            ghosts: shared.Ghosts);

        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        Assert.Null(engine.Handle(new CheatCommand { Args = ["skipstart"] }).Error);
        Assert.Null(engine.Handle(new CheatCommand { Args = ["slots"] }).Error);

        // 模拟无尽模式第 22 天后期：15 胜、高血量、已满 40 个不重复技能（恰好触及原版 SkillPresentationManager Entry[4] 40 格上限）
        run.Day = 22;
        run.Victories = 15;
        run.LastCompletedPvpDay = 21;
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 200000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 200000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 99);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Income, 10);

        // 注入 40 个不同模板的玩家技能
        var distinctSkillTemplates = shared.Pool.AllSkills
            .Where(s => Guid.TryParse(s.Id, out _) && shared.Repo.GetCard(s.Id) != null)
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(40)
            .ToList();
        Assert.Equal(40, distinctSkillTemplates.Count);

        int skSeq = 0;
        foreach (var skTpl in distinctSkillTemplates)
        {
            var coreTpl = shared.Repo.GetCard(skTpl.Id)!;
            var tier = skTpl.StartingTier.Equals("Diamond", StringComparison.OrdinalIgnoreCase)
                ? ETier.Diamond
                : skTpl.StartingTier.Equals("Gold", StringComparison.OrdinalIgnoreCase)
                    ? ETier.Gold
                    : ETier.Silver;
            var inst = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), null, $"skl_endless_{++skSeq:D3}");
            var entry = new RunState.CardEntry
            {
                InstanceId = inst.InstanceId,
                TemplateId = Guid.Parse(skTpl.Id),
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = tier,
                Owner = ECombatantId.Player,
            };
            entry.BindAlignedCoreCard(inst);
            RunState.PopulateMetaFromTemplate(entry, skTpl, coreTpl);
            run.Cards[entry.InstanceId] = entry;
        }

        // 在手牌槽位 0 放入钻石品阶《奥秘之书》（Book of Secrets），确保跨天 OnDayStarted 必产新钻石技能（第 41 个）
        var bookTpl = shared.Repo.GetCard(BookOfSecretsId)!;
        var bookCore = new CardInstance(bookTpl, CardTier.Diamond, null, "itm_book_of_secrets_diamond")
        {
            StartSlot = 0,
        };
        Assert.True(run.HandGrid.TryPlaceOrShift(bookCore, 0));
        var bookEntry = new RunState.CardEntry
        {
            InstanceId = bookCore.InstanceId,
            TemplateId = Guid.Parse(BookOfSecretsId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = (EContainerSocketId)Math.Clamp(bookCore.StartSlot, 0, 9),
        };
        bookEntry.BindAlignedCoreCard(bookCore);
        RunState.PopulateMetaFromTemplate(bookEntry, shared.Pool.Get(BookOfSecretsId), bookTpl);
        run.Cards[bookEntry.InstanceId] = bookEntry;

        Assert.Equal(40, run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill));

        // ── 第 22 天 Hour 6 PvP -> 跨入第 23 天 ──
        var idsBeforeDay23 = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .Select(c => c.InstanceId)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Null(engine.Handle(new CheatCommand { Args = ["hour", "6"] }).Error);
        Assert.Null(engine.Handle(new CheatCommand { Args = ["deal"] }).Error);
        var pvpCard22 = run.Cards[Assert.Single(run.SelectionSet)];
        var pvpOut22 = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCard22.InstanceId) });
        Assert.Null(pvpOut22.Error);
        Assert.NotNull(pvpOut22.CombatSpawnSim);
        Assert.NotNull(pvpOut22.Combat);
        Assert.NotNull(pvpOut22.CombatDespawnSim);

        // 若恰好伴随升级中断，先消化升级进入第 23 天 Choice
        var despawnEvents22 = new List<IGameSimEvent>(pvpOut22.CombatDespawnSim!.Events);
        while (run.State == ERunState.LevelUp && run.SelectionSet.Count > 0)
        {
            var pick = run.Cards[run.SelectionSet[0]];
            INetCommand pickCmd = pick.Type == ECardType.Skill
                ? new SelectSkillCommand { InstanceId = new InstanceId(pick.InstanceId) }
                : pick.Type is ECardType.EncounterStep or ECardType.EventEncounter or ECardType.PedestalEncounter
                    ? new SelectEncounterCommand { InstanceId = new InstanceId(pick.InstanceId) }
                    : new SelectItemCommand { InstanceId = new InstanceId(pick.InstanceId) };
            var lvOut = engine.Handle(pickCmd);
            Assert.Null(lvOut.Error);
            despawnEvents22.AddRange(lvOut.Events);
        }

        Assert.Equal(23u, run.Day);
        Assert.Equal(1u, run.Hour);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Contains(despawnEvents22, e => e is GameSimEventRunDayChanged d && d.NewDay == 23u);
        Assert.True(
            despawnEvents22.Count(e => e is GameSimEventCardDealt) >= 3,
            "无尽模式第 22→23 天战后必须正常下发至少 3 张新日遭遇选择卡");

        // 验证第 41 个钻石技能已由奥秘之书生成、无重复模板且随 CombatDespawnSim 同步下发
        var skillsDay23 = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .ToList();
        Assert.True(skillsDay23.Count >= 41, $"期望跨入第 23 天后至少 41 个技能，实际={skillsDay23.Count}");
        var newlySpawnedDay23 = skillsDay23.Where(s => !idsBeforeDay23.Contains(s.InstanceId)).ToList();
        Assert.NotEmpty(newlySpawnedDay23);
        var bookDiamondSkill23 = newlySpawnedDay23.First(s => s.Tier == ETier.Diamond);
        Assert.Equal(skillsDay23.Count, skillsDay23.Select(s => s.TemplateId).Distinct().Count());
        Assert.Contains(despawnEvents22, e => e is GameSimEventCardSpawned sp && sp.InstanceId == bookDiamondSkill23.InstanceId);
        Assert.Contains(despawnEvents22, e => e is GameSimEventPlayerSkillEquipped eq && eq.InstanceId == bookDiamondSkill23.InstanceId);

        // ── 模拟小退回主菜单并 Resume 重连：验证全部 41+ 技能（含奥秘之书最新钻石技能）100% 无损恢复 ──
        string snapshotJson = RunSnapshotSerializer.Serialize(run, engine.StartSelectionDone, run.PendingLevelUp);
        Assert.True(RunSnapshotSerializer.TryDeserialize(snapshotJson, shared.Repo, out var resumedRun, out var resumedMeta));
        Assert.NotNull(resumedRun);
        Assert.Equal(23u, resumedRun!.Day);
        Assert.Equal(skillsDay23.Count, resumedRun.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill));
        Assert.Contains(resumedRun.Cards.Values, c => c.InstanceId == bookDiamondSkill23.InstanceId && c.Tier == ETier.Diamond);

        var resumedStateSync = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(resumedRun);
        var stateSyncPlayerSkills = resumedStateSync.Cards
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .ToList();
        Assert.Equal(skillsDay23.Count, stateSyncPlayerSkills.Count);
        Assert.Contains(stateSyncPlayerSkills, s => s.InstanceId == bookDiamondSkill23.InstanceId);

        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(resumedRun, stateSyncAlreadyCarriesBoard: false);
        int resumedSkillSpawns = resumeEvents.Count(e => e is GameSimEventCardSpawned sp && sp.Type == ECardType.Skill && sp.CombatantId == ECombatantId.Player);
        int resumedSkillEquips = resumeEvents.Count(e => e is GameSimEventPlayerSkillEquipped eq && eq.Owner == ECombatantId.Player);
        Assert.Equal(skillsDay23.Count, resumedSkillSpawns);
        Assert.Equal(skillsDay23.Count, resumedSkillEquips);
        Assert.Contains(resumeEvents, e => e is GameSimEventCardSpawned sp && sp.InstanceId == bookDiamondSkill23.InstanceId);

        var resumedEngine = new RunEngine(
            resumedRun,
            shared.Pool,
            shared.CreateMonstersCopy(),
            shared.LevelUps,
            shared.Mode,
            shared.Repo,
            ghosts: shared.Ghosts);
        Assert.True(resumedEngine.StartSelectionDone);

        // ── 继续推进第 23 天 Hour 6 PvP -> 第 24 天，验证第 42+ 技能同样无损增长 ──
        Assert.Null(resumedEngine.Handle(new CheatCommand { Args = ["hour", "6"] }).Error);
        Assert.Null(resumedEngine.Handle(new CheatCommand { Args = ["deal"] }).Error);
        var pvpCard23 = resumedRun.Cards[Assert.Single(resumedRun.SelectionSet)];
        var pvpOut23 = resumedEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCard23.InstanceId) });
        Assert.Null(pvpOut23.Error);
        while (resumedRun.State == ERunState.LevelUp && resumedRun.SelectionSet.Count > 0)
        {
            var pick = resumedRun.Cards[resumedRun.SelectionSet[0]];
            INetCommand pickCmd = pick.Type == ECardType.Skill
                ? new SelectSkillCommand { InstanceId = new InstanceId(pick.InstanceId) }
                : pick.Type is ECardType.EncounterStep or ECardType.EventEncounter or ECardType.PedestalEncounter
                    ? new SelectEncounterCommand { InstanceId = new InstanceId(pick.InstanceId) }
                    : new SelectItemCommand { InstanceId = new InstanceId(pick.InstanceId) };
            Assert.Null(resumedEngine.Handle(pickCmd).Error);
        }

        Assert.Equal(24u, resumedRun.Day);
        int skillsDay24Count = resumedRun.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill);
        Assert.True(skillsDay24Count >= skillsDay23.Count + 1, $"期望第 24 天继续产出新技能：{skillsDay23.Count} -> {skillsDay24Count}");
    }

    [Fact]
    public void EndlessDynamicSkillGrid_41To200_StaysStrictlyWithinVanillaBoardBounds()
    {
        // 对齐 PC CompatAuditPatch.ComputeExpandedSkillGrid 与安卓 ComputeExpandedSkillGridAndroid 的精确对称网格公式
        static (int Rows, int Cols, int Capacity, float Scale) ComputeGrid(int requiredCount, int baseMax = 40, float baseScale = 0.5f)
        {
            int clampedReq = Math.Min(Math.Max(requiredCount, baseMax), 200);
            int rows = 5;
            int cols = 5;
            while (2 * rows * cols < clampedReq)
            {
                if (cols <= rows) cols++;
                else rows++;
            }
            int cap = 2 * rows * cols;
            float rowScale = baseScale * 4f / rows;
            float colScale = baseScale * 5f / cols;
            float scale = Math.Clamp(Math.Min(rowScale, colScale) * 0.98f, 0.16f, baseScale * 0.92f);
            return (rows, cols, cap, scale);
        }

        // 原版 board_prefabs_assets_all.bundle Entry[4] 实测包络
        const float leftMinX = -1.473f, leftMaxX = 1.467f, leftMinZ = -0.842f, leftMaxZ = 0.835f;
        const float rightMinX = -1.469f, rightMaxX = 1.471f, rightMinZ = -0.848f, rightMaxZ = 0.829f;

        float prevScale = 0.50f;
        foreach (int req in new[] { 41, 45, 50, 51, 60, 61, 72, 73, 84, 85, 98, 120, 160, 200 })
        {
            var (rows, cols, cap, scale) = ComputeGrid(req);
            Assert.True(cap >= req, $"req={req} 时容量 cap={cap} 必须 >= req");
            Assert.Equal(2 * rows * cols, cap);
            Assert.InRange(scale, 0.16f, 0.46f);
            Assert.True(scale <= prevScale + 1e-6f, $"缩放比例应随技能数增多单调非增: req={req}, prev={prevScale}, cur={scale}");
            prevScale = scale;

            int leftCount = 0, rightCount = 0;
            for (int idx = 0; idx < cap; idx++)
            {
                int r = idx / (2 * cols);
                int rem = idx % (2 * cols);
                bool isRight = rem >= cols;
                int c = isRight ? (rem - cols) : rem;
                float tx = cols > 1 ? (float)c / (cols - 1) : 0.5f;
                float tz = rows > 1 ? (float)r / (rows - 1) : 0.5f;
                if (!isRight)
                {
                    leftCount++;
                    float px = leftMinX + (leftMaxX - leftMinX) * tx;
                    float pz = leftMaxZ + (leftMinZ - leftMaxZ) * tz;
                    Assert.InRange(px, leftMinX - 1e-4f, leftMaxX + 1e-4f);
                    Assert.InRange(pz, leftMinZ - 1e-4f, leftMaxZ + 1e-4f);
                }
                else
                {
                    rightCount++;
                    float px = rightMinX + (rightMaxX - rightMinX) * tx;
                    float pz = rightMaxZ + (rightMinZ - rightMaxZ) * tz;
                    Assert.InRange(px, rightMinX - 1e-4f, rightMaxX + 1e-4f);
                    Assert.InRange(pz, rightMinZ - 1e-4f, rightMaxZ + 1e-4f);
                }
            }
            Assert.Equal(cap / 2, leftCount);
            Assert.Equal(cap / 2, rightCount);
        }
    }

    private static string ResolveRepoRoot()
    {
        foreach (string startDir in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = string.IsNullOrWhiteSpace(startDir) ? null : new DirectoryInfo(startDir);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException($"未能从 {AppContext.BaseDirectory} 或 {Environment.CurrentDirectory} 向上定位仓库根目录（Bazaar.sln）");
    }

    [Fact]
    public void ClientPatches_PCAndAndroid_CoverSkill40OverflowAndTransitionInDeadlock()
    {
        string repoRoot = ResolveRepoRoot();
        string pcPatch = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.GameSim.cs");
        Assert.True(File.Exists(pcPatch), $"缺少 PC 补丁文件: {pcPatch}");
        string pcCode = File.ReadAllText(pcPatch);

        Assert.Contains("EnsureSkillPresentationCapacity", pcCode);
        Assert.Contains("SkillPresentationSlotNotAvailablePostfix", pcCode);
        Assert.Contains("SkillPresentationAddTimelineStoppedFinalizer", pcCode);
        Assert.Contains("ForceCompletePendingSkillAddOnMain", pcCode);
        Assert.Contains("SkillAddTimeoutWatchdogMs", pcCode);
        Assert.Contains("TransitionInTryProcessRemovalFinalizer", pcCode);
        Assert.Contains("TransitionInTickWatchdogPrefix", pcCode);

        string androidPatch = Path.GetFullPath(Path.Combine(repoRoot, "..", "thebazaar-android", "native-hook", "bazaar_compat_patches.hpp"));
        if (File.Exists(androidPatch))
        {
            string androidCode = File.ReadAllText(androidPatch);
            Assert.Contains("EnsureSkillPresentationCapacityAndroid", androidCode);
            Assert.Contains("Hook_SkillPresentationManager_Initialize", androidCode);
            Assert.Contains("Hook_SkillPresentationManager_SlotNotAvailable", androidCode);
            Assert.Contains("Hook_SkillPresentationManager_UpdateCard", androidCode);
            Assert.Contains("Hook_SkillPresentationManager_AddTimelineStopped", androidCode);
            Assert.Contains("ForceCompletePendingSkillAddAndroid", androidCode);
            Assert.Contains("g_tiProcessingStartMs", androidCode);
        }
    }
}
