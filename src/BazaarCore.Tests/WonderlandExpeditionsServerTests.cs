using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// V4 四大 5H 奇境探险 + 「版本乱战」玩法 + 1s 卡顿齐爆帧压缩 + 禁忌缝合 + 四维背包 + 工坊历史克隆
/// 服务端全链路红→绿集成行为测试（直接挂载真实 GameData.db、historical_cards.pack 与 mods/wonderland-expeditions）。
/// </summary>
[Xunit.Collection("ShopEngineStaticState")]
public sealed class WonderlandExpeditionsServerTests
{
    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private sealed class WonderlandHarness : IDisposable
    {
        public string TempRoot { get; }
        public ServerModHost ModHost { get; }
        public WorkshopValidatorService Workshop { get; }
        public ServerModHost.RunModContext ModContext { get; }
        public GameDataRepository Repo => ModContext.Repository;
        public CardPool Pool => ModContext.Pool;
        public List<BazaarServer.Data.MonsterTemplate> Monsters => ModContext.Monsters;

        public WonderlandHarness(bool includeMirrorWorld = false)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_v4_srv_{Guid.NewGuid():N}");
            string tempState = Path.Combine(TempRoot, "state");
            string tempMods = Path.Combine(TempRoot, "mods");
            Directory.CreateDirectory(tempState);
            Directory.CreateDirectory(tempMods);

            CopyDirectory(
                Path.Combine(RepoRoot, "mods", "wonderland-expeditions"),
                Path.Combine(tempMods, "wonderland-expeditions"));
            if (includeMirrorWorld)
            {
                CopyDirectory(
                    Path.Combine(RepoRoot, "mods", "mirror-world"),
                    Path.Combine(tempMods, "mirror-world"));
            }

            ModHost = new ServerModHost(
                Fx.Repo,
                Fx.DataDir,
                tempState,
                Fx.CreateValidCardIdsCopy(),
                modsRootOverride: tempMods);

            var isolatedPool = Fx.Pool.CreateIsolatedOverlay(ModHost.ActiveRepository, ModHost.VisualBindingsByCustomId);
            var monstersCopy = MonsterPool.FromRepository(ModHost.ActiveRepository);
            ModHost.BindPools(isolatedPool, monstersCopy);
            var archIdx = CardArchetypeIndex.Build(isolatedPool, ModHost.ActiveRepository);

            Workshop = new WorkshopValidatorService(ModHost);
            ModContext = ModHost.ResolveRunModContext(
                RunContentSelection.Empty,
                isolatedPool,
                monstersCopy,
                archIdx);
        }

        public (RunState Run, RunEngine Engine, ShopEngine Shop, EncounterStepEngine StepEngine) CreateEngine(
            EHero hero = EHero.Vanessa,
            uint day = 7,
            uint hour = 1,
            int gold = 60,
            int healthMax = 1500,
            ushort unlockedSlots = 0b11_1111_1111,
            CustomRunRuleSet? customRules = null,
            PvpGhostPool? ghostPool = null,
            bool startSelectionDone = true,
            string? runId = null)
        {
            var normalizedRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized();
            var run = new RunState
            {
                RunId = runId ?? $"v4_run_{Guid.NewGuid():N}",
                Hero = hero,
                Day = day,
                Hour = hour,
                State = ERunState.Choice,
                UnlockedSlots = unlockedSlots,
                CustomRules = normalizedRules,
                RngSeed = 20261220,
            };
            run.HandGrid.UnlockedMask = unlockedSlots;
            run.PlayerAttributes[EPlayerAttributeType.Gold] = gold;
            run.PlayerAttributes[EPlayerAttributeType.HealthMax] = healthMax;
            run.PlayerAttributes[EPlayerAttributeType.Health] = healthMax;
            run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
            run.PlayerAttributes[EPlayerAttributeType.Level] = Math.Max(1, (int)day);

            var engine = new RunEngine(
                run,
                Pool,
                Monsters,
                Fx.LevelUps,
                Fx.Mode,
                Repo,
                ghostPool ?? Fx.Ghosts,
                archetypeIndex: ModContext.ArchetypeIndex,
                modHost: ModHost,
                runModContext: ModContext);

            if (startSelectionDone)
            {
                typeof(RunEngine)
                    .GetProperty(nameof(RunEngine.StartSelectionDone))!
                    .SetValue(engine, true);
            }

            var shop = (ShopEngine)typeof(RunEngine)
                .GetField("_shop", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(engine)!;
            var stepEngine = (EncounterStepEngine)typeof(RunEngine)
                .GetField("_stepEngine", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(engine)!;

            return (run, engine, shop, stepEngine);
        }

        public RunState.CardEntry AddOwnedItem(
            RunState run,
            string templateId,
            ETier tier,
            EInventorySection section,
            EContainerSocketId socket,
            EEnchantmentType? enchantment = null,
            string? instanceId = null,
            int sellPrice = 4)
        {
            var coreTpl = Repo.GetCard(templateId);
            Assert.NotNull(coreTpl);
            var core = new CardInstance(
                coreTpl!,
                ShopEngine.ToCoreTier(tier),
                enchantment?.ToString(),
                instanceId ?? ("itm_" + Guid.NewGuid().ToString("N")[..8]))
            {
                StartSlot = (int)socket,
            };

            Guid wireGuid = Guid.TryParse(templateId, out var parsed)
                ? parsed
                : StandaloneCardIdentity.ResolveWireGuid(templateId);

            var entry = new RunState.CardEntry
            {
                InstanceId = core.InstanceId,
                TemplateId = wireGuid,
                CustomCardId = Guid.TryParse(templateId, out _) ? null : templateId,
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(coreTpl!.Size),
                Tier = tier,
                Enchantment = enchantment,
                Owner = ECombatantId.Player,
                Section = section,
                Socket = socket,
            };
            entry.Attributes[ECardAttributeType.SellPrice] = sellPrice;
            entry.BindAlignedCoreCard(core);
            foreach (string tag in core.GetOfficialVisibleTags())
            {
                if (Enum.TryParse<ECardTag>(tag, true, out var parsedTag))
                    entry.Tags.Add(parsedTag);
            }
            if (core.GetAttribute("CooldownMax") is double cd && cd > 0)
                entry.Attributes[ECardAttributeType.CooldownMax] = (int)Math.Round(cd);
            if (core.GetAttribute("DamageAmount") is double dmg && dmg > 0)
                entry.Attributes[ECardAttributeType.DamageAmount] = (int)Math.Round(dmg);
            if (core.GetAttribute("ShieldApplyAmount") is double sh && sh > 0)
                entry.Attributes[ECardAttributeType.ShieldApplyAmount] = (int)Math.Round(sh);

            var grid = section == EInventorySection.Hand ? run.HandGrid : run.StashGrid;
            Assert.True(grid.TryPlaceOrShift(core, (int)socket) || grid.TryAddAuto(core),
                $"无法将测试卡牌 {templateId} 放入 {section} 槽 {(int)socket}");
            entry.Socket = (EContainerSocketId)core.StartSlot;
            run.Cards[entry.InstanceId] = entry;
            return entry;
        }

        public RunState.CardEntry EnterCustomEncounter(RunState run, RunEngine engine, string encounterId)
        {
            var tpl = Repo.GetCard(encounterId);
            Assert.NotNull(tpl);
            ECardType cardType = string.Equals(tpl!.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase)
                ? ECardType.CombatEncounter
                : ECardType.EventEncounter;
            Guid wireGuid = StandaloneCardIdentity.ResolveWireGuid(encounterId);
            string instId = "enc_" + Guid.NewGuid().ToString("N")[..8];
            var entry = new RunState.CardEntry
            {
                InstanceId = instId,
                TemplateId = wireGuid,
                CustomCardId = encounterId,
                Type = cardType,
                Size = ECardSize.Medium,
                Tier = ETier.Diamond,
                Owner = ECombatantId.Opponent,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_0,
            };
            run.Cards[instId] = entry;
            run.SelectionSet.Add(instId);
            run.State = ERunState.Choice;
            var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(instId) });
            Assert.Null(outcome.Error);
            return entry;
        }

        public CardTemplate FindVanillaItem(
            string? size = null,
            string? requiredTag = null,
            string? hero = null,
            bool requireActiveCooldown = true,
            HashSet<string>? excludeIds = null)
        {
            return Repo.CardsById.Values
                .Where(c => Guid.TryParse(c.Id, out _)
                    && string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                    && (size == null || string.Equals(c.Size, size, StringComparison.OrdinalIgnoreCase))
                    && (requiredTag == null || c.Tags.Contains(requiredTag, StringComparer.OrdinalIgnoreCase))
                    && (hero == null || c.Heroes.Contains(hero, StringComparer.OrdinalIgnoreCase))
                    && (excludeIds == null || !excludeIds.Contains(c.Id))
                    && c.Tiers.Count > 0
                    && (!requireActiveCooldown || c.Tiers.Values.Any(t => t.Attributes.GetValueOrDefault("CooldownMax", 0) is >= 1000 and <= 6000)))
                .OrderBy(c => c.Id, StringComparer.Ordinal)
                .First();
        }

        public List<(string TemplateId, List<string> StateKeys)> FindMultiRevisionVanillaItems(int count)
        {
            var catalog = ModHost.HistoricalCatalog;
            Assert.True(catalog.IsLoaded, "测试环境必须已加载 historical_cards.pack");
            var list = new List<(string, List<string>)>();
            foreach (var tpl in Repo.CardsById.Values.OrderBy(c => c.Id, StringComparer.Ordinal))
            {
                if (!Guid.TryParse(tpl.Id, out _)) continue;
                if (!string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(tpl.Size, "Small", StringComparison.OrdinalIgnoreCase)) continue;
                if (!catalog.TryGetCardDetail(tpl.Id, out var detail) || detail == null || detail.Revisions.Count < 2)
                    continue;
                list.Add((tpl.Id, detail.Revisions.Select(r => r.StateKey).ToList()));
                if (list.Count >= count) break;
            }
            Assert.True(list.Count >= count, $"至少需要 {count} 张含多历史版本的 Small 物品，实际仅找到 {list.Count} 张");
            return list;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Assert.True(Directory.Exists(sourceDir), $"Missing source mod directory: {sourceDir}");
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
            }
            foreach (string dir in Directory.GetDirectories(sourceDir))
            {
                CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
            }
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(TempRoot))
                    Directory.Delete(TempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 1. 1.0 秒卡顿齐爆帧压缩通道（CombatSimConverter.ToCombatSim）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void CombatSimConverter_OpeningLagBurst1000ms_FreezesFirst20Frames_BurstsAt1000ms_AndPreservesFinalState()
    {
        // 从真实库取一张低冷却武器，把开战冷却设为 400ms，确保 0..1000ms 内确定产生多次真实触发与伤害事件
        var baseWeapon = Fx.Repo.CardsById.Values
            .Where(c => Guid.TryParse(c.Id, out _)
                && string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase)
                && c.Tags.Contains("Weapon", StringComparer.OrdinalIgnoreCase)
                && c.Tiers != null
                && c.Tiers.TryGetValue("Diamond", out var dt)
                && dt.Attributes != null
                && dt.Attributes.GetValueOrDefault("CooldownMax", 0) > 0
                && dt.Attributes.GetValueOrDefault("DamageAmount", 0) > 0)
            .OrderBy(c => c.Tiers!["Diamond"].Attributes!["CooldownMax"])
            .First();

        var p1 = PlayerStateFactory.Create("p1", "TesterP1", "Vanessa", initialHealthMax: 400, unlockedHandSlots: 10);
        var p2 = PlayerStateFactory.Create("p2", "TesterP2", "Pygmalien", initialHealthMax: 400, unlockedHandSlots: 10);
        var p1Card = new CardInstance(baseWeapon, CardTier.Diamond, null, "p1_fast_wpn");
        var p2Card = new CardInstance(baseWeapon, CardTier.Diamond, null, "p2_fast_wpn");
        // 将开局冷却加速到 400ms，确保在 0..1000ms 窗口内必然触发 2 次真实伤害事件
        double origCd = p1Card.GetAttribute("CooldownMax");
        p1Card.PermanentAdd["CooldownMax"] = 400 - origCd;
        p1Card.PermanentAdd["DamageAmount"] = 40;
        p1Card.RebuildTierAndEnchantmentData();
        p2Card.PermanentAdd["CooldownMax"] = 450 - origCd;
        p2Card.PermanentAdd["DamageAmount"] = 30;
        p2Card.RebuildTierAndEnchantmentData();

        Assert.True(p1.Hand.TryPlaceOrShift(p1Card, 0));
        Assert.True(p2.Hand.TryPlaceOrShift(p2Card, 0));

        var simResult = CombatSimulator.Simulate(
            Fx.Repo,
            p1,
            p2,
            seed: 424242,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false);

        var p1Entry = new RunState.CardEntry
        {
            InstanceId = p1Card.InstanceId,
            TemplateId = Guid.Parse(baseWeapon.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        p1Entry.BindAlignedCoreCard(p1Card);

        var p2Entry = new RunState.CardEntry
        {
            InstanceId = p2Card.InstanceId,
            TemplateId = Guid.Parse(baseWeapon.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Opponent,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        p2Entry.BindAlignedCoreCard(p2Card);

        var p1Map = new Dictionary<string, CardInstance> { [p1Card.InstanceId] = p1Card };
        var p2Map = new Dictionary<string, CardInstance> { [p2Card.InstanceId] = p2Card };

        var baseline = CombatSimConverter.ToCombatSim(
            simResult, Fx.Repo, p1Map, p2Map, [p1Entry], [p2Entry], openingLagBurstMs: 0);
        var lagBurst = CombatSimConverter.ToCombatSim(
            simResult, Fx.Repo, p1Map, p2Map, [p1Entry], [p2Entry], openingLagBurstMs: 1000);

        Assert.Equal(baseline.Winner, lagBurst.Winner);
        Assert.Equal(baseline.Loser, lagBurst.Loser);
        Assert.Equal(baseline.Frames.Count, lagBurst.Frames.Count);
        Assert.True(lagBurst.Frames.Count > 21, $"测试战斗帧数应大于 21 帧，实际={lagBurst.Frames.Count}");

        // 基线在 0..1000ms 内确实发生了战斗触发事件
        int baselineEarlyEvents = baseline.Frames.Take(21).Sum(f => f.Events?.Count ?? 0);
        Assert.True(baselineEarlyEvents > 0, "基准 0..1000ms 窗口内必须有真实战斗事件以验证压缩");

        // 开启 1000ms 卡顿齐爆后：前 20 帧（0..950ms，索引 0..19）完全冻结，无事件、无血量/卡牌属性差分
        for (int i = 0; i < 20; i++)
        {
            var frame = lagBurst.Frames[i];
            Assert.True(frame.Events == null || frame.Events.Count == 0, $"冻结帧 #{i} 不得包含战斗事件");
            Assert.Null(frame.PlayerUpdates);
            Assert.Null(frame.OpponentUpdates);
            Assert.True(frame.CardUpdates == null || frame.CardUpdates.Count == 0, $"冻结帧 #{i} 不得包含卡牌属性差分");
        }

        // 第 20 帧（t = 1000ms）一口气释放 0..1000ms 全部齐爆事件与血量差分
        var burstFrame = lagBurst.Frames[20];
        Assert.NotNull(burstFrame.Events);
        Assert.True(burstFrame.Events!.Count >= baselineEarlyEvents,
            $"t=1000ms 齐爆帧应完整包含前 1000ms 事件（基线={baselineEarlyEvents}，齐爆={burstFrame.Events.Count}）");
        Assert.True(burstFrame.PlayerUpdates != null || burstFrame.OpponentUpdates != null,
            "t=1000ms 齐爆帧必须输出累计的血量/战斗体属性差分");

        // 逐帧模拟计算最终血量（HealthAdjustments 与显式 Health 属性覆盖），断言两条通道终态 100% 一致
        static int ReplayFinalHp(CombatSim sim, int initialHp, bool isPlayer)
        {
            int hp = initialHp;
            foreach (var f in sim.Frames)
            {
                var upd = isPlayer ? f.PlayerUpdates : f.OpponentUpdates;
                if (upd == null) continue;
                if (upd.HealthAdjustments != null)
                {
                    foreach (var adj in upd.HealthAdjustments)
                        hp += adj.Amount;
                }
                if (upd.Attributes != null && upd.Attributes.TryGetValue(EPlayerAttributeType.Health, out var attrUpd))
                    hp = attrUpd.CurrentValue;
            }
            return hp;
        }
        Assert.Equal(ReplayFinalHp(baseline, 400, true), ReplayFinalHp(lagBurst, 400, true));
        Assert.Equal(ReplayFinalHp(baseline, 400, false), ReplayFinalHp(lagBurst, 400, false));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 2. 多探险轮换防撞池（严避 Day 6/9/10/12 + 确定性加权 + OncePerRun + 无尽轮换）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void RotatingExpeditionPool_AvoidsOfficialAndMirrorDays_DeterministicWeighted_OncePerRun_AndEndlessRotation()
    {
        using var h = new WonderlandHarness(includeMirrorWorld: true);
        var (run, _, _, _) = h.CreateEngine(day: 7, hour: 1, runId: "fixed_seed_rotation_run");

        var allSets = h.ModHost.Registry.LoadedPackages
            .SelectMany(p => p.ReplacementSets)
            .ToList();

        var wonderlandSets = allSets
            .Where(s => s.SetId.StartsWith("wonderland-expeditions:", StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.ScheduleMode, "RotatingExpeditionPool", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(4, wonderlandSets.Count);

        // 1) 严避官方探险日 Day 6/9/10 与镜中世界 Day 12
        foreach (int blockedDay in new[] { 6, 9, 10, 12 })
        {
            foreach (var rs in wonderlandSets)
            {
                Assert.False(ShopEngine.MatchesModReplacementSetDay(blockedDay, rs, isEndless: false),
                    $"轮换探险 {rs.SetId} 绝不能在 Day {blockedDay} 触发");
            }
        }

        // Day 12 必须命中 FixedDay 的镜中世界，而非奇境轮换池
        var day12Pick = ShopEngine.SelectModReplacementSetForSlot4(allSets, day: 12, hour: 1, isEndless: false, run);
        Assert.NotNull(day12Pick);
        Assert.StartsWith("mirror-world:", day12Pick!.SetId, StringComparison.OrdinalIgnoreCase);

        // 2) Day 7/8/11/13 确定性加权抽选 1 个奇境（同一 RunId+Day 幂等）
        var day7PickA = ShopEngine.SelectModReplacementSetForSlot4(allSets, day: 7, hour: 1, isEndless: false, run);
        var day7PickB = ShopEngine.SelectModReplacementSetForSlot4(allSets, day: 7, hour: 1, isEndless: false, run);
        Assert.NotNull(day7PickA);
        Assert.NotNull(day7PickB);
        Assert.Equal(day7PickA!.SetId, day7PickB!.SetId);
        Assert.StartsWith("wonderland-expeditions:", day7PickA.SetId, StringComparison.OrdinalIgnoreCase);

        // 3) OncePerRun 防重：标记已完成后不再被抽中；且 set_graft_focused 共享入口也阻断 set_graft_chaos
        run.CompletedExpeditionSetIds.Add(day7PickA.SetId);
        var day7AfterDone = ShopEngine.SelectModReplacementSetForSlot4(allSets, day: 7, hour: 1, isEndless: false, run);
        Assert.NotNull(day7AfterDone);
        Assert.NotEqual(day7PickA.SetId, day7AfterDone!.SetId);

        run.CompletedExpeditionSetIds.Add("wonderland-expeditions:set_graft_focused");
        run.CompletedExpeditionSetIds.Add("wonderland-expeditions:enc_graft_entrance");
        var onlyGraftList = allSets
            .Where(s => s.SetId.Equals("wonderland-expeditions:set_graft_chaos", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Null(ShopEngine.SelectModReplacementSetForSlot4(onlyGraftList, day: 8, hour: 1, isEndless: false, run));

        // 4) 常规阶段 4 个奇境全部完成后，Day 11 不再重复刷出；
        //    无尽模式 day > max(dayPool)=13 时按 EndlessRepeatIntervalDays=6（Day 19/25/31/37）轮换放出全部 4 座不连撞！
        run.CompletedExpeditionSetIds.Clear();
        foreach (var rs in wonderlandSets)
            run.CompletedExpeditionSetIds.Add(rs.SetId);

        Assert.Null(ShopEngine.SelectModReplacementSetForSlot4(wonderlandSets, day: 11, hour: 1, isEndless: false, run));

        var endlessPicks = new List<string>();
        foreach (int endlessDay in new[] { 19, 25, 31, 37 })
        {
            var picked = ShopEngine.SelectModReplacementSetForSlot4(wonderlandSets, day: endlessDay, hour: 1, isEndless: true, run);
            Assert.NotNull(picked);
            endlessPicks.Add(picked!.SetId);
        }
        Assert.Equal(4, endlessPicks.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    // ════════════════════════════════════════════════════════════════════════
    // 3. 奇境一（第 11 次修复）：三标签盲抽 + 盲盒黑市提示 + 购入翻正揭晓
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Wonderland1_YellowFog_TagBlindChoice_BlindBoxShopHints_AndPurchaseReveal()
    {
        using var h = new WonderlandHarness();
        var (run, engine, _, _) = h.CreateEngine(day: 7, hour: 1, gold: 80);

        // 给玩家手牌放置 1 件含 Weapon 标签的物品，断言三标签盲抽至少命中 1 个玩家手牌已有标签
        var weaponTpl = h.FindVanillaItem(size: "Small", requiredTag: "Weapon");
        var ownedItem = h.AddOwnedItem(run, weaponTpl.Id, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_0);
        var handVisibleTags = new HashSet<string>(ownedItem.CoreCard!.GetOfficialVisibleTags(), StringComparer.OrdinalIgnoreCase);

        // H1：进入黄雾入口
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_fog_entrance");
        Assert.Contains("UpperYellowFog", run.ActiveStageEffects);
        Assert.Equal(3, run.PendingTagBlindChoices.Count);
        int hitIdx = run.PendingTagBlindChoices.FindIndex(t => handVisibleTags.Contains(t));
        Assert.True(hitIdx >= 0, $"三标签盲抽 [{string.Join(", ", run.PendingTagBlindChoices)}] 至少应命中 1 个玩家手牌已有标签 [{string.Join(", ", handVisibleTags)}]");
        string matchedTag = run.PendingTagBlindChoices[hitIdx];
        Assert.Equal(3, run.DynamicStepTextOverrides.Count);

        // 验证 ServerModHost.CollectActiveVisualBindings 正确为 3 个动态步骤注入中文标签预览文案
        var entryBindings = h.ModHost.CollectActiveVisualBindings(run);
        var step0Entry = run.SelectionSet.Select(id => run.Cards[id]).First();
        Assert.True(entryBindings.TryGetValue(step0Entry.InstanceId, out var step0Binding));
        Assert.Contains("选择标签：", step0Binding!.TitleZh);

        // 选中命中手牌的那一个标签步骤直入 H1 盲盒黑市
        var chosenStep = run.SelectionSet.Select(id => run.Cards[id]).ElementAt(hitIdx);
        var pickTagOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(chosenStep.InstanceId) });
        Assert.Null(pickTagOut.Error);

        Assert.Equal(matchedTag, run.ActiveTagFilter, ignoreCase: true);
        Assert.Equal("wonderland-expeditions:set_yellow_fog", run.ActiveReplacementSetId);
        Assert.Equal("wonderland-expeditions:enc_fog_blind_shop", run.CurrentEncounterId);
        Assert.Contains("UpperYellowFog", run.ActiveStageEffects);
        Assert.Contains("BlindBoxCards", run.ActiveStageEffects);

        // 货架物品全部登记入 BlindBoxInstanceIds，赠送 1 次免费刷新
        var blindShelfItems = run.SelectionSet
            .Select(id => run.Cards[id])
            .Where(c => c.Type == ECardType.Item)
            .ToList();
        Assert.NotEmpty(blindShelfItems);
        Assert.All(blindShelfItems, item => Assert.Contains(item.InstanceId, run.BlindBoxInstanceIds));
        Assert.Equal(1, run.PendingShopFreeRerollsRemaining);
        Assert.Equal(0u, run.RerollCost);

        // 执行 0 金免费刷新后余额不变、货架重新打上盲盒标记
        int goldBeforeReroll = run.PlayerAttributes[EPlayerAttributeType.Gold];
        var rerollOut = engine.Handle(new RerollCommand());
        Assert.Null(rerollOut.Error);
        Assert.Equal(goldBeforeReroll, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.NotEmpty(run.BlindBoxInstanceIds);

        // 购入第一件盲盒卡：瞬间从 BlindBoxInstanceIds 揭晓移除且递增 VisualBindingsRevision
        var targetBlind = run.SelectionSet.Select(id => run.Cards[id]).First(c => c.Type == ECardType.Item);
        long revBeforeBuy = run.VisualBindingsRevision;
        var buyOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(targetBlind.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(buyOut.Error);
        Assert.DoesNotContain(targetBlind.InstanceId, run.BlindBoxInstanceIds);
        Assert.True(run.VisualBindingsRevision > revBeforeBuy);
        Assert.Equal(ECombatantId.Player, run.Cards[targetBlind.InstanceId].Owner);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 4. 奇境一 H2：三选一换位预览 + 跨尺寸合法排布 + 手牌焊死拦截 + PvP 结束解锁
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Wonderland1_PreviewAndSwapThreeItems_HandLockBlocksMoveAndSell_AndPvpUnlocks()
    {
        using var h = new WonderlandHarness();
        var (run, engine, _, _) = h.CreateEngine(day: 7, hour: 2, gold: 40);

        // 放 1 中型 + 2 小型手牌物品，验证跨尺寸换位 100% 合法零叠格
        var medTpl = h.FindVanillaItem(size: "Medium");
        var sm1Tpl = h.FindVanillaItem(size: "Small");
        var sm2Tpl = h.FindVanillaItem(size: "Small", excludeIds: new HashSet<string> { sm1Tpl.Id });
        var stashTpl = h.FindVanillaItem(size: "Small", excludeIds: new HashSet<string> { sm1Tpl.Id, sm2Tpl.Id });

        var cMed = h.AddOwnedItem(run, medTpl.Id, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_0);
        var cSm1 = h.AddOwnedItem(run, sm1Tpl.Id, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_3);
        var cSm2 = h.AddOwnedItem(run, sm2Tpl.Id, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_5);
        var cStash = h.AddOwnedItem(run, stashTpl.Id, ETier.Bronze, EInventorySection.Stash, EContainerSocketId.Socket_0);

        // 进入错位回档装置
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_fog_swap_lock");
        Assert.Equal(3, run.PendingHandSwapPlans.Count);
        Assert.Equal(3, run.DynamicStepTextOverrides.Count);
        Assert.All(run.DynamicStepTextOverrides.Values, ov => Assert.Contains("方案", ov.DescZh));

        // 选中方案一执行换位并焊死手牌
        var plan0Step = run.SelectionSet.Select(id => run.Cards[id]).First();
        var swapOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(plan0Step.InstanceId) });
        Assert.Null(swapOut.Error);

        // 1) 换位后 HandGrid 零叠格且三卡全部在合法格子
        var occupied = new HashSet<int>();
        foreach (var card in run.HandGrid.Cards)
        {
            for (int s = card.StartSlot; s < card.StartSlot + card.SlotWidth; s++)
            {
                Assert.True(occupied.Add(s), $"换位后槽位 {s} 发生叠格冲突！");
            }
        }
        Assert.Equal(3, run.HandGrid.Cards.Count);

        // 2) 手牌已焊死至今日 PvP 结束
        Assert.Equal(run.Day, run.HandLockedUntilPvpDay);
        Assert.True(run.IsHandLockedNow);
        Assert.Contains("BoardLockedChains", run.ActiveStageEffects);

        // 3) 尝试拖动或卖出 Hand 中物品被单点拦截，返回清晰中文提示
        var moveHandErr = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(cSm1.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_9],
        });
        Assert.NotNull(moveHandErr.Error);
        Assert.Contains("焊死", moveHandErr.Error!.Message);

        var sellHandErr = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(cMed.InstanceId) });
        Assert.NotNull(sellHandErr.Error);
        Assert.Contains("焊死", sellHandErr.Error!.Message);

        // 4) Stash 内移动与卖出仍然允许（不影响背包操作）
        var moveStashOk = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(cStash.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = [EContainerSocketId.Socket_4],
        });
        Assert.Null(moveStashOk.Error);

        // 5) 模拟当日 PvP 结束：自动解除手牌锁链与舞台特效
        run.Hour = (uint)Fx.Mode.HoursInADay;
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string pvpInstId = "pvp_unlock_test";
        run.Cards[pvpInstId] = new RunState.CardEntry
        {
            InstanceId = pvpInstId,
            TemplateId = Guid.Parse(ShopEngine.Hour6PvpCardId),
            Type = ECardType.PvpEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Opponent,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        run.SelectionSet.Add(pvpInstId);
        var pvpOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpInstId) });
        Assert.Null(pvpOut.Error);

        Assert.Null(run.HandLockedUntilPvpDay);
        Assert.False(run.IsHandLockedNow);
        Assert.DoesNotContain("BoardLockedChains", run.ActiveStageEffects);

        // 解锁后可以正常拖动 Hand 物品
        var moveAfterUnlock = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(cSm2.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_9],
        });
        Assert.Null(moveAfterUnlock.Error);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 5. 奇境二 & 「版本乱战」：定格锚赠送保护 + 每日乱战 + 摇号机费用翻倍 + 永恒时空钉
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Wonderland2_VersionChaos_AnchorProtection_SlotMachineDoubling_AndEternalPin()
    {
        using var h = new WonderlandHarness();
        var rules = new CustomRunRuleSet();
        rules.MutatorIds.Add(MutatorCatalog.VersionChaos);

        var (run, engine, _, _) = h.CreateEngine(
            day: 1,
            hour: 1,
            gold: 60,
            customRules: rules,
            startSelectionDone: false);

        // 1) 开启「版本乱战」开局自动赠送 1 格不可误卖神器「版本定格锚」
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        var anchor = run.Cards.Values.FirstOrDefault(c =>
            string.Equals(c.CustomCardId, HistoricalChaosService.VersionAnchorTemplateId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(anchor);

        var sellAnchorErr = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(anchor!.InstanceId) });
        Assert.NotNull(sellAnchorErr.Error);

        // 标记开局完成并切到正常对局态，放置 2 件拥有 >=2 历史版本的真实 Small 卡（左 A、右 B）
        typeof(RunEngine).GetProperty(nameof(RunEngine.StartSelectionDone))!.SetValue(engine, true);
        run.State = ERunState.Choice;

        var multiRevCards = h.FindMultiRevisionVanillaItems(2);
        string leftTplId = multiRevCards[0].TemplateId;
        string rightTplId = multiRevCards[1].TemplateId;

        // 把定格锚挪进 Stash 方便控制 Hand 最右侧物品为 rightTplId（定格锚位于 Stash 同样提供最右保护！）
        if (anchor.Section == EInventorySection.Hand && anchor.CoreCard != null)
        {
            run.HandGrid.Remove(anchor.CoreCard);
            Assert.True(run.StashGrid.TryAddAuto(anchor.CoreCard));
            anchor.Section = EInventorySection.Stash;
            anchor.Socket = (EContainerSocketId)anchor.CoreCard.StartSlot;
        }

        h.AddOwnedItem(run, leftTplId, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_0);
        var rightItem = h.AddOwnedItem(run, rightTplId, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_8);

        // 设定最右卡当前处于其第 0 个历史版本
        string protectedKey = multiRevCards[1].StateKeys[0];
        run.CustomRules.HistoricalCardOverrides ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        run.CustomRules.HistoricalCardOverrides[rightTplId] = protectedKey;

        // 2) 每日版本乱战：验证最右侧物品严格受到保护不被覆盖，而其他多版本模板会被切版
        var day2Overrides = HistoricalChaosService.BuildDailyVersionChaosOverrides(
            run, h.ModHost.HistoricalCatalog, day: 2, out _, out _);
        Assert.True(day2Overrides.Count > 1, "全库多版本卡应被版本乱战切版");
        Assert.Equal(protectedKey, day2Overrides[rightTplId]);

        // 3) 档案馆 H3 摇号机：费用按 2 -> 4 -> 8 -> 16 翻倍，IsReselectable=true 可连摇，余额不足精准拒绝
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 40;
        run.VersionRerollCount = 0;
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_archive_slot_machine");

        int[] expectedFees = [2, 4, 8, 16];
        string? prevStateKey = run.CustomRules.HistoricalCardOverrides.GetValueOrDefault(rightTplId);
        for (int pull = 0; pull < expectedFees.Length; pull++)
        {
            int goldBefore = run.PlayerAttributes[EPlayerAttributeType.Gold];
            var rerollStep = run.SelectionSet
                .Select(id => run.Cards[id])
                .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_archive_reroll_rightmost", StringComparison.OrdinalIgnoreCase));

            var pullOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(rerollStep.InstanceId) });
            Assert.Null(pullOut.Error);
            Assert.Equal(goldBefore - expectedFees[pull], run.PlayerAttributes[EPlayerAttributeType.Gold]);
            Assert.Equal(pull + 1, run.VersionRerollCount);
            // 仍在摇号机内可连续摇号
            Assert.Equal("wonderland-expeditions:enc_archive_slot_machine", run.CurrentEncounterId);

            string? newStateKey = run.CustomRules.HistoricalCardOverrides?.GetValueOrDefault(rightTplId);
            Assert.False(string.IsNullOrWhiteSpace(newStateKey));
            Assert.NotEqual(prevStateKey, newStateKey);
            prevStateKey = newStateKey;
        }

        // 第 5 次需 32 金，当前仅剩 40 - (2+4+8+16) = 10 金 → 必须拦截并返回金币不足提示
        var fifthStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_archive_reroll_rightmost", StringComparison.OrdinalIgnoreCase));
        var brokeOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(fifthStep.InstanceId) });
        Assert.NotNull(brokeOut.Error);
        Assert.Contains("32", brokeOut.Error!.Message);

        // 4) 档案馆 H5 永恒时空钉：把最右物品永久加入 PinnedHistoricalTemplates 并获得 +25% 远古觉醒加成
        string pinnedVersionBefore = run.CustomRules.HistoricalCardOverrides![rightTplId];
        int attrSumBefore = rightItem.Attributes
            .Where(kv => kv.Key is ECardAttributeType.DamageAmount or ECardAttributeType.ShieldApplyAmount
                or ECardAttributeType.BurnApplyAmount or ECardAttributeType.PoisonApplyAmount or ECardAttributeType.HealAmount)
            .Sum(kv => kv.Value);

        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_archive_vault");
        var pinStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_archive_pin_forever", StringComparison.OrdinalIgnoreCase));
        var pinOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pinStep.InstanceId) });
        Assert.Null(pinOut.Error);
        Assert.Contains(rightTplId, run.PinnedHistoricalTemplates);

        // 即使把 rightItem 移到最左侧（不再受最右保护），次日版本乱战仍严格跳过 PinnedHistoricalTemplates！
        run.HandGrid.Remove(rightItem.CoreCard!);
        var leftCard = run.Cards.Values.First(c => c.TemplateId == Guid.Parse(leftTplId));
        run.HandGrid.Remove(leftCard.CoreCard!);
        Assert.True(run.HandGrid.TryPlaceOrShift(rightItem.CoreCard!, 0));
        rightItem.Socket = EContainerSocketId.Socket_0;
        Assert.True(run.HandGrid.TryPlaceOrShift(leftCard.CoreCard!, 9));
        leftCard.Socket = EContainerSocketId.Socket_9;

        var day3Chaos = HistoricalChaosService.BuildDailyVersionChaosOverrides(
            run, h.ModHost.HistoricalCatalog, day: 3, out _, out _);
        Assert.Equal(pinnedVersionBefore, day3Chaos[rightTplId]);
        if (attrSumBefore > 0)
        {
            int attrSumAfter = rightItem.Attributes
                .Where(kv => kv.Key is ECardAttributeType.DamageAmount or ECardAttributeType.ShieldApplyAmount
                    or ECardAttributeType.BurnApplyAmount or ECardAttributeType.PoisonApplyAmount or ECardAttributeType.HealAmount)
                .Sum(kv => kv.Value);
            Assert.True(attrSumAfter > attrSumBefore, "永恒时空钉应赋予最右物品 +25% 远古觉醒加成");
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 6. 奇境三（禁忌缝合工坊）：三配方缝合 + 实例 Tooltip + 快照往返 + 不足两卡兜底 + Boss 现场缝合
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Wonderland3_ForbiddenSoulGraft_Recipes_Tooltips_SnapshotRoundtrip_Fallback_AndPoolGhostBoss()
    {
        using var h = new WonderlandHarness();
        var (run, engine, _, _) = h.CreateEngine(day: 8, hour: 3, gold: 50);

        // 放最左 Large 主卡 A、中间旁观卡 C、最右 Small 附魔副卡 B
        var largeTpl = h.FindVanillaItem(size: "Large");
        var midWatchTpl = h.FindVanillaItem(size: "Small");
        var donorTpl = h.FindVanillaItem(size: "Small", excludeIds: new HashSet<string> { midWatchTpl.Id });

        var host = h.AddOwnedItem(run, largeTpl.Id, ETier.Gold, EInventorySection.Hand, EContainerSocketId.Socket_0);
        var bystander = h.AddOwnedItem(run, midWatchTpl.Id, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_4);
        var donor = h.AddOwnedItem(run, donorTpl.Id, ETier.Gold, EInventorySection.Hand, EContainerSocketId.Socket_8, enchantment: EEnchantmentType.Fiery);

        // 1) H3 选定 CompactCarrier 配方（极致压缩载具：3 格主卡缩为 1 格！）
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_graft_recipe");
        var compactStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_graft_recipe_compact", StringComparison.OrdinalIgnoreCase));
        var recipeOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(compactStep.InstanceId) });
        Assert.Null(recipeOut.Error);
        Assert.Equal("CompactCarrier", run.ActiveGraftRecipeId);

        // 2) H5 禁忌灵魂缝合祭坛：确认动态预览文案与执行缝合（开启稳定器验证免疫冷却惩罚）
        run.GraftStabilizerOwned = true;
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_graft_altar");
        var executeStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_graft_execute_soul", StringComparison.OrdinalIgnoreCase));
        Assert.True(run.DynamicStepTextOverrides.TryGetValue(executeStep.InstanceId, out var graftPreview));
        Assert.Contains("【缝合预览】", graftPreview!.DescZh);

        var graftOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(executeStep.InstanceId) });
        Assert.Null(graftOut.Error);

        // 断言副卡已被消耗、主卡缩成 Small、携带 GraftedData 与合并附魔
        Assert.False(run.Cards.ContainsKey(donor.InstanceId));
        Assert.Equal(ECardSize.Small, host.Size);
        Assert.NotNull(host.GraftedData);
        Assert.Equal(donorTpl.Id, host.GraftedData!.DonorTemplateId);
        Assert.Equal("CompactCarrier", host.GraftedData.RecipeId);
        Assert.Contains("Fiery", host.CoreCard!.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);

        // 3) 实例级 Tooltip 合成：仅主卡获得【缝合】标题与【灵魂缝合·...】副段，旁观卡零污染
        var bindings = h.ModHost.CollectActiveVisualBindings(run);
        Assert.True(bindings.TryGetValue(host.InstanceId, out var hostBinding));
        Assert.StartsWith("【缝合】", hostBinding!.TitleZh);
        Assert.Contains("×", hostBinding.TitleZh);
        Assert.Contains(hostBinding.PassiveTooltipsZh, tip => tip.Contains("【灵魂缝合·", StringComparison.Ordinal));
        Assert.False(bindings.TryGetValue(bystander.InstanceId, out var bysBinding) && bysBinding.TitleZh.StartsWith("【缝合】"));

        // 4) RunSnapshotSerializer 100% 无损往返（含 GraftedData 与全部 15 个 V4 状态字段）
        run.HandLockedUntilPvpDay = 8;
        run.HandLockedBannerZh = "测试焊死横幅";
        run.AddStageEffect("UpperYellowFog");
        run.ActiveStageBannerZh = "黄雾笼罩中";
        run.BlindBoxInstanceIds.Add("blind_test_1");
        run.ActiveTagFilter = "Weapon";
        run.CompletedExpeditionSetIds.Add("wonderland-expeditions:set_yellow_fog");
        run.PinnedHistoricalTemplates.Add(donorTpl.Id);
        run.VersionRerollCount = 3;
        run.TrialFaultModuleId = "lag_burst";
        run.OpeningLagBurstMs = 1000;
        run.IsGoldenNostalgiaDay = true;
        run.DailyVersionChaosSummaryZh = "黄金怀旧日测试";

        string snapshotJson = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(snapshotJson, h.Repo);
        Assert.NotNull(restored);
        Assert.Equal((uint)8, restored!.HandLockedUntilPvpDay);
        Assert.Equal("测试焊死横幅", restored.HandLockedBannerZh);
        Assert.Contains("UpperYellowFog", restored.ActiveStageEffects);
        Assert.Equal("黄雾笼罩中", restored.ActiveStageBannerZh);
        Assert.Contains("blind_test_1", restored.BlindBoxInstanceIds);
        Assert.Equal("Weapon", restored.ActiveTagFilter);
        Assert.Contains("wonderland-expeditions:set_yellow_fog", restored.CompletedExpeditionSetIds);
        Assert.Contains(donorTpl.Id, restored.PinnedHistoricalTemplates);
        Assert.Equal(3, restored.VersionRerollCount);
        Assert.Equal("CompactCarrier", restored.ActiveGraftRecipeId);
        Assert.True(restored.GraftStabilizerOwned);
        Assert.Equal("lag_burst", restored.TrialFaultModuleId);
        Assert.Equal(1000, restored.OpeningLagBurstMs);
        Assert.True(restored.IsGoldenNostalgiaDay);
        Assert.Equal("黄金怀旧日测试", restored.DailyVersionChaosSummaryZh);

        var restoredHost = restored.Cards[host.InstanceId];
        Assert.NotNull(restoredHost.GraftedData);
        Assert.Equal(donorTpl.Id, restoredHost.GraftedData!.DonorTemplateId);
        Assert.NotNull(restoredHost.CoreCard?.GraftedData);
        Assert.Equal(ECardSize.Small, restoredHost.Size);

        // 5) 不足 2 件手牌执行 ExecuteSoulGraft 安全返还 +15 金不崩服
        var (soloRun, soloEngine, _, _) = h.CreateEngine(day: 8, hour: 5, gold: 10);
        h.AddOwnedItem(soloRun, midWatchTpl.Id, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_0);
        h.EnterCustomEncounter(soloRun, soloEngine, "wonderland-expeditions:enc_graft_altar");
        var soloExecStep = soloRun.SelectionSet
            .Select(id => soloRun.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_graft_execute_soul", StringComparison.OrdinalIgnoreCase));
        var soloOut = soloEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(soloExecStep.InstanceId) });
        Assert.Null(soloOut.Error);
        Assert.Equal(25, soloRun.PlayerAttributes[EPlayerAttributeType.Gold]);

        // 6) PoolGhostBoss 扩展：PoolGhostAutoGraftTopTwo & PoolGhostShrinkAllToSmall
        PlayerState BuildThreeCardBossBase()
        {
            var ps = PlayerStateFactory.Create("boss_base", "GraftTargetGhost", "Vanessa", initialHealthMax: 1200, unlockedHandSlots: 10);
            ps.Hand.TryPlaceOrShift(new CardInstance(largeTpl, CardTier.Gold, null, "b_large"), 0);
            ps.Hand.TryPlaceOrShift(new CardInstance(donorTpl, CardTier.Gold, "Fiery", "b_donor"), 4);
            ps.Hand.TryPlaceOrShift(new CardInstance(midWatchTpl, CardTier.Silver, null, "b_small"), 6);
            return ps;
        }

        var graftBossEnc = h.Repo.GetCard("wonderland-expeditions:enc_graft_boss");
        Assert.NotNull(graftBossEnc);
        var graftBoss = PlayerStateFactory.BuildPoolGhostBossPlayer(
            graftBossEnc!,
            runDay: 8,
            ghosts: null,
            repo: h.Repo,
            combatSeed: 1234,
            historicalCatalog: h.ModHost.HistoricalCatalog,
            fallbackBuilder: BuildThreeCardBossBase,
            out var oppGrafted,
            out _);
        Assert.NotNull(oppGrafted);
        Assert.True(oppGrafted!.Count >= 1);
        Assert.Equal(2, graftBoss.Hand.Cards.Count); // 原 3 张缝合最强 2 张后剩 2 张
        Assert.Contains(graftBoss.Hand.Cards, c => c.GraftedData != null);

        var shrinkBossEnc = h.Repo.GetCard("wonderland-expeditions:enc_4d_boss");
        Assert.NotNull(shrinkBossEnc);
        var shrinkBoss = PlayerStateFactory.BuildPoolGhostBossPlayer(
            shrinkBossEnc!,
            runDay: 8,
            ghosts: null,
            repo: h.Repo,
            combatSeed: 5678,
            historicalCatalog: h.ModHost.HistoricalCatalog,
            fallbackBuilder: BuildThreeCardBossBase,
            out _,
            out _);
        Assert.All(shrinkBoss.Hand.Cards, c => Assert.Equal(1, c.SlotWidth));
    }

    // ════════════════════════════════════════════════════════════════════════
    // 7. 奇境四（四维背包）：7折直入背包 + 锻炉三动作与兜底 + 坍缩奇点卖出 + CombatStashSnapshot 注入
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Wonderland4_4DStash_WholesaleDiscountDirectToStash_ForgeActions_CollapseSingularity_AndCombatStashSnapshot()
    {
        using var h = new WonderlandHarness();
        var (run, engine, _, _) = h.CreateEngine(day: 11, hour: 1, gold: 100);

        // 1) H1 满仓共振翼（GrantHeroItemsToStash）：往空背包赠 2 件流派卡
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_4d_entrance");
        var grantWingStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_4d_resonance_wing", StringComparison.OrdinalIgnoreCase));
        var wingOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(grantWingStep.InstanceId) });
        Assert.Null(wingOut.Error);
        int stashAfterWing = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash);
        Assert.Equal(2, stashAfterWing);

        // 2) H2 七折清仓直入背包（DiscountPct=30, PurchaseDirectToStash=true）
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_4d_wholesale");
        var shelfItem = run.SelectionSet.Select(id => run.Cards[id]).First(c => c.Type == ECardType.Item);
        var buyToStashOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfItem.InstanceId),
            Section = EInventorySection.Hand, // 即便客户端请求放手牌，也强制直入 Stash
        });
        Assert.Null(buyToStashOut.Error);
        Assert.Equal(EInventorySection.Stash, run.Cards[shelfItem.InstanceId].Section);

        // 3) H3 锻炉动作验证：ShrinkLeftmostBigItem（大件缩格 + 全小卡兜底）、UpgradeStashItems（升级 + 空包兜底）、DoubleStashSellPrice
        var bigTpl = h.FindVanillaItem(size: "Large");
        var bigItem = h.AddOwnedItem(run, bigTpl.Id, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_0);
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_4d_forge");
        var shrinkStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_4d_shrink_leftmost", StringComparison.OrdinalIgnoreCase));
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(shrinkStep.InstanceId) }).Error);
        Assert.Equal(ECardSize.Medium, bigItem.Size);

        // DoubleStashSellPrice：背包卖价全部翻倍
        Dictionary<string, int> stashBeforeDouble = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash)
            .ToDictionary(c => c.InstanceId, c => Math.Max(1, c.Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 1)));
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_4d_forge");
        var doubleStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_4d_double_stash_sell", StringComparison.OrdinalIgnoreCase));
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(doubleStep.InstanceId) }).Error);
        foreach (var (cid, prevSell) in stashBeforeDouble)
        {
            Assert.Equal(prevSell * 2, run.Cards[cid].Attributes.GetValueOrDefault(ECardAttributeType.SellPrice, 0));
        }

        // 全小卡 ShrinkLeftmostBigItem 兜底（升级 + CD -10%）与空包 UpgradeStashItems 兜底（赠 1 金卡 +10 金）
        var (fbRun, fbEngine, _, _) = h.CreateEngine(day: 11, hour: 3, gold: 20);
        var smTpl = h.FindVanillaItem(size: "Small", requireActiveCooldown: true);
        var smCard = h.AddOwnedItem(fbRun, smTpl.Id, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_0);
        int cdBefore = smCard.Attributes.GetValueOrDefault(ECardAttributeType.CooldownMax, 0);

        h.EnterCustomEncounter(fbRun, fbEngine, "wonderland-expeditions:enc_4d_forge");
        var fbShrink = fbRun.SelectionSet.Select(id => fbRun.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_4d_shrink_leftmost", StringComparison.OrdinalIgnoreCase));
        Assert.Null(fbEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(fbShrink.InstanceId) }).Error);
        Assert.True(smCard.Tier > ETier.Bronze);
        if (cdBefore > 0)
            Assert.True(smCard.Attributes.GetValueOrDefault(ECardAttributeType.CooldownMax, cdBefore) < cdBefore);

        h.EnterCustomEncounter(fbRun, fbEngine, "wonderland-expeditions:enc_4d_forge");
        var fbUpgradeEmpty = fbRun.SelectionSet.Select(id => fbRun.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_4d_upgrade_stash", StringComparison.OrdinalIgnoreCase));
        Assert.Null(fbEngine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(fbUpgradeEmpty.InstanceId) }).Error);
        Assert.Equal(30, fbRun.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Contains(fbRun.Cards.Values, c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash && c.Tier == ETier.Gold);

        // 4) 卖出「坍缩奇点」（CustomSellEffect == "ShrinkAllHandItems"）：2/3 格全部缩 1 档
        var singularity = h.AddOwnedItem(run, "wonderland-expeditions:item_collapse_singularity", ETier.Legendary, EInventorySection.Stash, EContainerSocketId.Socket_9);
        Assert.Equal(ECardSize.Medium, bigItem.Size);
        var sellSingularityOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(singularity.InstanceId) });
        Assert.Null(sellSingularityOut.Error);
        Assert.Equal(ECardSize.Small, bigItem.Size);

        // 全小卡状态下再卖 1 颗坍缩奇点：全队手牌物品核心属性永久 +25%
        var smDmgTpl = h.FindVanillaItem(size: "Small", requiredTag: "Weapon");
        var (allSmRun, allSmEngine, _, _) = h.CreateEngine(day: 11, hour: 5, gold: 20);
        var smDmgCard = h.AddOwnedItem(allSmRun, smDmgTpl.Id, ETier.Gold, EInventorySection.Hand, EContainerSocketId.Socket_0);
        smDmgCard.Attributes[ECardAttributeType.DamageAmount] = 40;
        smDmgCard.CoreCard!.PermanentAdd["DamageAmount"] = 40 - smDmgCard.CoreCard.GetAttribute("DamageAmount");
        smDmgCard.CoreCard.RebuildTierAndEnchantmentData();
        double dmgBefore = smDmgCard.CoreCard!.GetAttribute("DamageAmount");
        var sing2 = h.AddOwnedItem(allSmRun, "wonderland-expeditions:item_collapse_singularity", ETier.Legendary, EInventorySection.Stash, EContainerSocketId.Socket_0);
        Assert.Null(allSmEngine.Handle(new SellCardCommand { InstanceId = new InstanceId(sing2.InstanceId) }).Error);
        Assert.True(smDmgCard.CoreCard!.GetAttribute("DamageAmount") > dmgBefore, "全 1 格卖坍缩奇点应触发全队核心属性 +25% 兜底");

        // 5) PlayerStateFactory.AttachCombatStashSnapshot 注入独立只读深拷贝快照（供四维遗物读取且零污染）
        var buildMethod = typeof(RunEngine).GetMethod("BuildCorePlayerFromRun",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(buildMethod);
        var combatPlayer = (PlayerState)buildMethod!.Invoke(engine, null)!;
        int expectedStashCount = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Stash && c.Type == ECardType.Item);
        Assert.Equal(expectedStashCount, combatPlayer.CombatStashSnapshot.Count);
        Assert.True(combatPlayer.CombatStashSnapshot.Count >= 3);
        foreach (var snapCard in combatPlayer.CombatStashSnapshot)
        {
            var orig = run.Cards[snapCard.InstanceId].CoreCard!;
            Assert.NotSame(orig, snapCard);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 8. 工坊后端历史图鉴克隆 API（检索 + 版本详情 + 零借壳克隆）
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void WorkshopHistoricalCardApi_SearchDetailAndZeroBorrowShellClone()
    {
        using var h = new WonderlandHarness();
        Assert.True(h.ModHost.HistoricalCatalog.IsLoaded);

        // 1) 检索历史卡牌列表
        var searchRes = h.Workshop.SearchHistoricalCards(query: "", limit: 20);
        string searchJson = JsonSerializer.Serialize(searchRes, GameDatabaseLoader.JsonOptions);
        using var searchDoc = JsonDocument.Parse(searchJson);
        Assert.True(searchDoc.RootElement.GetProperty("ok").GetBoolean());
        var items = searchDoc.RootElement.GetProperty("items");
        Assert.True(items.GetArrayLength() > 0);

        string firstTid = items[0].GetProperty("templateId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(firstTid));

        // 2) 拉取单卡历史版本详情
        var detailRes = h.Workshop.GetHistoricalCardDetail(firstTid);
        string detailJson = JsonSerializer.Serialize(detailRes, GameDatabaseLoader.JsonOptions);
        using var detailDoc = JsonDocument.Parse(detailJson);
        Assert.True(detailDoc.RootElement.GetProperty("ok").GetBoolean());
        var revisions = detailDoc.RootElement.GetProperty("revisions");
        Assert.True(revisions.GetArrayLength() >= 2);
        string firstStateKey = revisions[0].GetProperty("stateKey").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(firstStateKey));

        // 3) 克隆指定历史版本为零借壳原生 CustomCardDefinition
        var (ok, statusCode, err, payload) = h.Workshop.CloneHistoricalCardAsCustomDraft(
            templateId: firstTid,
            stateKey: firstStateKey,
            modId: "retro-lab",
            requestedCustomId: "classic_clone_1");
        Assert.True(ok, err ?? "历史图鉴克隆失败");
        Assert.Equal(200, statusCode);

        string cloneJson = JsonSerializer.Serialize(payload, GameDatabaseLoader.JsonOptions);
        using var cloneDoc = JsonDocument.Parse(cloneJson);
        Assert.True(cloneDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("retro-lab:classic_clone_1", cloneDoc.RootElement.GetProperty("customId").GetString());

        var cardEl = cloneDoc.RootElement.GetProperty("card");
        // 严格零借壳：绝不写 baseVisualTemplateId
        Assert.True(
            !cardEl.TryGetProperty("baseVisualTemplateId", out var bvt)
            || bvt.ValueKind == JsonValueKind.Null
            || string.IsNullOrWhiteSpace(bvt.GetString()),
            "历史图鉴克隆产物严禁携带 baseVisualTemplateId");

        var clonedDef = JsonSerializer.Deserialize<CustomCardDefinition>(cardEl.GetRawText(), GameDatabaseLoader.JsonOptions);
        Assert.NotNull(clonedDef);
        Assert.Equal("retro-lab:classic_clone_1", clonedDef!.CustomId);
        Assert.NotEmpty(clonedDef.TitleZh);
        Assert.True(clonedDef.Tiers != null && clonedDef.Tiers.Count > 0);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 9. H4 试用故障模块（选定 + 终局战后自动清零）+ /api/mods/active-bindings 侧信道契约
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public async System.Threading.Tasks.Task Wonderland1_H4_TrialFaultModule_AutoClearsAfterBossFight_AndActiveBindingsPayloadMatchesDualClientContract()
    {
        using var h = new WonderlandHarness();
        var (run, engine, _, _) = h.CreateEngine(day: 7, hour: 4, gold: 40);
        var wpnTpl = h.FindVanillaItem(size: "Small", requiredTag: "Weapon");
        h.AddOwnedItem(run, wpnTpl.Id, ETier.Diamond, EInventorySection.Hand, EContainerSocketId.Socket_0);

        // 1) H4 试用故障模块：选定 lag_burst 写入 run.TrialFaultModuleId
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_fog_trial");
        var lagTrialStep = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => string.Equals(c.CustomCardId, "wonderland-expeditions:step_fog_trial_lag_burst", StringComparison.OrdinalIgnoreCase));
        var pickTrialOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(lagTrialStep.InstanceId) });
        Assert.Null(pickTrialOut.Error);
        Assert.Equal("lag_burst", run.TrialFaultModuleId);

        // 2) 进入 H5 终局战 enc_fog_boss：战后 TrialFaultModuleId 与 OpeningLagBurstMs 自动清零
        h.EnterCustomEncounter(run, engine, "wonderland-expeditions:enc_fog_boss");
        Assert.Null(run.TrialFaultModuleId);
        Assert.Equal(0, run.OpeningLagBurstMs);
        Assert.DoesNotContain("OpeningLagOverlay", run.ActiveStageEffects);

        // 3) 直接驱动 ModEndpoints.BuildActiveBindingsResponse 验证真实 JSON 响应体 7 个双端侧信道字段
        run.AddStageEffect("UpperYellowFog");
        run.AddStageEffect("BlindBoxCards");
        run.AddStageEffect("BoardLockedChains");
        run.ActiveStageBannerZh = "黄雾异界测试横幅";
        run.HandLockedUntilPvpDay = run.Day;
        run.HandLockedBannerZh = "手牌已焊死 · 完成今日对决后解锁";
        run.OpeningLagBurstMs = 1000;

        var shelfBlind = new RunState.CardEntry
        {
            InstanceId = "blind_contract_1",
            TemplateId = Guid.Parse(wpnTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Gold,
            Owner = ECombatantId.Opponent,
        };
        shelfBlind.Attributes[ECardAttributeType.BuyPrice] = 12;
        run.Cards[shelfBlind.InstanceId] = shelfBlind;
        run.BlindBoxInstanceIds.Add(shelfBlind.InstanceId);

        using var db = new BazaarServer.Storage.Persistence(Path.Combine(h.TempRoot, "acc.sqlite"));
        var accounts = new BazaarServer.Accounts.AccountStore(db);
        var sessions = new BazaarServer.Game.SessionStore();
        string testSid = "sid_v4_test_" + Guid.NewGuid().ToString("N")[..8];
        SessionRegistry.Attach(testSid, run, engine);
        try
        {
            var httpCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            var bodyMs = new MemoryStream();
            httpCtx.Response.Body = bodyMs;
            var services = new ServiceCollection();
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
            httpCtx.RequestServices = services.BuildServiceProvider();

            var buildRespMethod = typeof(ModEndpoints).GetMethod(
                "BuildActiveBindingsResponse",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(buildRespMethod);
            var resultObj = (Microsoft.AspNetCore.Http.IResult)buildRespMethod!.Invoke(
                null,
                [httpCtx, null, run.RunId, null, accounts, sessions, null, h.ModHost])!;
            await resultObj.ExecuteAsync(httpCtx);

            bodyMs.Position = 0;
            using var respDoc = await JsonDocument.ParseAsync(bodyMs);
            var root = respDoc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Contains("UpperYellowFog", root.GetProperty("activeStageEffects").EnumerateArray().Select(e => e.GetString()));
            Assert.Contains("BlindBoxCards", root.GetProperty("activeStageEffects").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal("黄雾异界测试横幅", root.GetProperty("stageBannerZh").GetString());
            Assert.Contains("blind_contract_1", root.GetProperty("blindBoxInstanceIds").EnumerateArray().Select(e => e.GetString()));

            var hintEl = root.GetProperty("blindBoxHints").GetProperty("blind_contract_1");
            Assert.Equal("Medium", hintEl.GetProperty("size").GetString());
            Assert.Equal("Gold", hintEl.GetProperty("tier").GetString());
            Assert.Equal(12, hintEl.GetProperty("buyPrice").GetInt32());

            Assert.True(root.GetProperty("handLockedUntilPvp").GetBoolean());
            Assert.Equal("手牌已焊死 · 完成今日对决后解锁", root.GetProperty("handLockedBannerZh").GetString());
            Assert.Equal(1000, root.GetProperty("openingLagBurstMs").GetInt32());
        }
        finally
        {
            SessionRegistry.Detach(testSid);
        }
    }
}
