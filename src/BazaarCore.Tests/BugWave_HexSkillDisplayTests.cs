using System.Reflection;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// B012（后半：部分海克斯在技能栏不显示，战斗中实际生效）全链路回归测试与 27 枚全库触类旁通不变量校验。
/// 覆盖：
///   1) 全部 27 枚白银/黄金/棱彩海克斯独立 Never 白名单 Skill 视觉壳（零碰撞、中立英雄、纯 Passive、唯一 ArtKey、品阶完整）；
///   2) 复现现场（黄金 秘法锻造 + 棱彩 黄金帝国/时空加速/双生回响）选完当下、战斗前后、Resume 全链路 4 枚唯一 TemplateId；
///   3) 与原版技能（含旧 3 壳 Aggressive/Cosmic Wind/Library Arsonist）共存零碰撞、同阶段三选一/刷新零误亮 CanFuse；
///   4) 老存档兼容自愈迁移（旧 3 共享 Donor GUID 快照经 Deserialize + Resume 自动升级为独立 GUID）；
///   5) PvP 幽灵/对手多枚同阶海克斯独立 Wire GUID 与无第三方 Mod 时的战报视觉绑定保活；
///   6) 全量 27 枚海克斯同局压力测试（27 枚均具备唯一 InstanceId/TemplateId，0 遗漏、0 幽灵、0 重复）。
/// </summary>
[Xunit.Collection("GlobalStaticState")]
public sealed class BugWave_HexSkillDisplayTests
{
    private const string LegacySilverDonorSkillId = "756024f8-ad19-4f9b-a3c1-3a93c285b5d1";
    private const string LegacyGoldDonorSkillId = "870ed8e7-9c1f-4be0-b84c-00ebcf475a74";
    private const string LegacyPrismaticDonorSkillId = "11a262fe-e1e7-4656-a07c-f6a3a1249352";

    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateFreshRun(
        CustomRunRuleSet rules,
        EHero hero = EHero.Pygmalien,
        int seed = 20261210)
    {
        var run = new RunState
        {
            RunId = "hex_disp_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules.CloneNormalized(),
            RngSeed = seed,
        };
        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());
        return (run, engine);
    }

    private static RunState.CardEntry CreateLegacyHextechSkillEntry(
        HextechAugmentMetadata aug,
        Guid forcedLegacyTemplateId,
        string instId,
        ECombatantId? owner)
    {
        ETier tier = aug.Tier switch
        {
            HextechTier.Silver => ETier.Silver,
            HextechTier.Gold => ETier.Gold,
            _ => ETier.Diamond,
        };
        var coreTier = ShopEngine.ToCoreTier(tier);
        var virtualTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(aug.Id)!;
        var coreInst = new CardInstance(virtualTpl, coreTier, enchantment: null, instanceId: instId);
        coreInst.BaseAttributes["BuyPrice"] = 0;
        coreInst.BaseAttributes["SellPrice"] = 0;
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = forcedLegacyTemplateId,
            CustomCardId = aug.VisualBindingId,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = tier,
            Owner = owner,
            Socket = null,
            Section = null,
            IsFreeCandidate = owner == null,
            CoreCard = coreInst,
        };
        entry.Attributes[ECardAttributeType.BuyPrice] = 0;
        entry.Attributes[ECardAttributeType.SellPrice] = 0;
        return entry;
    }

    [Fact]
    public void HextechCatalog_All27Augments_HaveUniqueWhitelistedNeverSkillShells_WithZeroOverlapAndCleanMetadata()
    {
        Assert.Equal(27, HextechAugmentCatalog.All.Count);

        // 收集全部玩家常规可获取技能（Always 商店技能、野怪技能、开局活动技能、搭档传送门技能）确保绝对零冲突
        var obtainableOrEventSkillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sk in Pool.Value.AllSkills)
        {
            var tpl = Repo.Value.GetCard(sk.Id);
            if (tpl != null && string.Equals(tpl.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase))
                obtainableOrEventSkillIds.Add(sk.Id);
        }
        foreach (var m in Repo.Value.MonstersById.Values)
        {
            foreach (var ms in m.Player.Skills)
            {
                if (!string.IsNullOrWhiteSpace(ms.TemplateId))
                    obtainableOrEventSkillIds.Add(ms.TemplateId);
            }
        }
        foreach (var ev in OfficialStartingEventCatalog.All)
        {
            if (!string.IsNullOrWhiteSpace(ev.CardId))
                obtainableOrEventSkillIds.Add(ev.CardId);
        }
        foreach (string partnerSkillId in OfficialStartingEventCatalog.PartnerSkillToHero.Keys)
            obtainableOrEventSkillIds.Add(partnerSkillId);

        var seenTemplateIds = new HashSet<Guid>();
        var seenArtKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var aug in HextechAugmentCatalog.All)
        {
            Assert.True(Guid.TryParse(aug.BaseVisualTemplateId, out Guid wireGuid) && wireGuid != Guid.Empty,
                $"海克斯 {aug.Id} 的 BaseVisualTemplateId 必须是合法非空 GUID");
            Assert.True(seenTemplateIds.Add(wireGuid),
                $"海克斯 {aug.Id} ({aug.NameZh}) 复用了重复底板 GUID {wireGuid}，会触发客户端 SkillPresentationManager._skillProxyLookup 键冲突");

            Assert.True(HextechAugmentCatalog.TryResolveCanonicalWireTemplateGuid(aug.VisualBindingId, out Guid canonicalGuid));
            Assert.Equal(wireGuid, canonicalGuid);

            // 必须在 GameData.db 与 valid_card_ids.json 白名单中真实存在
            var donorTpl = Repo.Value.GetCard(aug.BaseVisualTemplateId);
            Assert.NotNull(donorTpl);
            Assert.True(Pool.Value.IsAssetValid(aug.BaseVisualTemplateId),
                $"海克斯 {aug.Id} 底板 {aug.BaseVisualTemplateId} 必须通过 valid_card_ids.json 客户端资产白名单");
            Assert.False(MonsterPool.IsBlockedDebugOrBlankArtSkill(donorTpl),
                $"海克斯 {aug.Id} 底板 {aug.BaseVisualTemplateId} 绝不可命中空图/调试技能拦截");

            // 必须是 SpawningEligibility == Never 且不与任何商店/野怪/开局活动/搭档技能碰撞
            Assert.Equal("Skill", donorTpl!.Type);
            Assert.Equal("Never", donorTpl.SpawningEligibility);
            Assert.DoesNotContain(aug.BaseVisualTemplateId, obtainableOrEventSkillIds);

            // 必须支持该海克斯对应的生成品阶（白银=Silver、黄金=Gold、棱彩=Diamond）
            string requiredTier = aug.Tier switch
            {
                HextechTier.Silver => "Silver",
                HextechTier.Gold => "Gold",
                _ => "Diamond",
            };
            Assert.True(donorTpl.Tiers != null && donorTpl.Tiers.ContainsKey(requiredTier),
                $"海克斯 {aug.Id} 底板 {donorTpl.InternalName} 缺少所需品阶 {requiredTier}");

            // 中立英雄（Common 或多英雄，防止 CardTooltipData.GetTooltipHero 挂出错位单英雄角标）
            bool isNeutralHero = donorTpl.Heroes.Count != 1
                || string.Equals(donorTpl.Heroes[0], HeroNames.Common, StringComparison.OrdinalIgnoreCase);
            Assert.True(isNeutralHero,
                $"海克斯 {aug.Id} 底板 {donorTpl.InternalName} 仅归属单英雄 [{string.Join(",", donorTpl.Heroes)}]，会在提示卡挂出错误英雄角标");

            // 原版 Tooltip 必须全为 Passive，杜绝原版 Active 文本泄漏到海克斯提示卡
            if (donorTpl.Localization?.Tooltips != null)
            {
                Assert.All(donorTpl.Localization.Tooltips, tip =>
                    Assert.Equal("Passive", tip.TooltipType, ignoreCase: true));
            }

            // 必须具备唯一、非占位的真实 ArtKey
            Assert.False(string.IsNullOrWhiteSpace(donorTpl.ArtKey));
            Assert.DoesNotContain("Placeholder", donorTpl.ArtKey, StringComparison.OrdinalIgnoreCase);
            Assert.True(seenArtKeys.Add(donorTpl.ArtKey),
                $"海克斯 {aug.Id} 底板 {donorTpl.InternalName} 的 ArtKey={donorTpl.ArtKey} 与其他海克斯重复");

            // 模板级与实例级视觉绑定一致且强制借壳隔离
            Assert.True(HextechAugmentCatalog.TryResolveVisualBinding(aug.VisualBindingId, out var vb, "skl_inv_1"));
            Assert.NotNull(vb);
            Assert.True(vb!.IsCustomBorrowShell);
            Assert.Equal(HextechAugmentCatalog.VisualModId, vb.ModId);
            Assert.Equal(aug.BaseVisualTemplateId, vb.BaseVisualTemplateId);
            Assert.Equal(aug.BaseVisualTemplateId, Pool.Value.ResolveSafeWireTemplateId(aug.VisualBindingId));
        }

        Assert.Equal(27, seenTemplateIds.Count);
        Assert.Equal(27, seenArtKeys.Count);
    }

    [Fact]
    public void B012_Repro_OneGoldAndThreePrismaticAugments_AllEquipWithUniqueTemplateIds_AcrossSelectCombatAndResume()
    {
        // 精准复现现场截图：依次选择 [黄金] 秘法锻造 + [棱彩] 黄金帝国 + [棱彩] 时空加速 + [棱彩] 双生回响
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Pygmalien, seed: 20261211);
        Assert.Null(engine.StartRun().Error);

        // 先放一个旧版共享壳原版技能（Aggressive / Cosmic Wind / Library Arsonist），验证海克斯与它们完全共存零冲突
        foreach (string legacyVanillaId in new[] { LegacySilverDonorSkillId, LegacyGoldDonorSkillId, LegacyPrismaticDonorSkillId })
        {
            var vTpl = Repo.Value.GetCard(legacyVanillaId)!;
            var vTier = legacyVanillaId == LegacyPrismaticDonorSkillId ? ETier.Diamond : ETier.Gold;
            string vInst = "skl_vanilla_" + legacyVanillaId[..6];
            run.Cards[vInst] = new RunState.CardEntry
            {
                InstanceId = vInst,
                TemplateId = Guid.Parse(legacyVanillaId),
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = vTier,
                Owner = ECombatantId.Player,
                CoreCard = new CardInstance(vTpl, ShopEngine.ToCoreTier(vTier), null, vInst),
            };
        }

        string[] targetAugIds =
        [
            "hex_g_arcane_forging",   // [黄金] 秘法锻造
            "hex_p_infinite_wealth",  // [棱彩] 黄金帝国
            "hex_p_hyper_accel",      // [棱彩] 时空加速
            "hex_p_double_cast",      // [棱彩] 双生回响
        ];

        var equippedHexInstanceIds = new List<string>();
        var createCandidateMethod = typeof(ShopEngine).GetMethod("CreateHextechSkillCandidate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);

        for (int stage = 1; stage <= targetAugIds.Length; stage++)
        {
            var aug = HextechAugmentCatalog.TryGet(targetAugIds[stage - 1])!;
            run.State = ERunState.Encounter;
            run.IsInHextechSelection = true;
            run.PendingHextechStage = stage;
            run.SelectionsMadeInCurrentContext = 0;
            run.SelectionSet.Clear();
            run.HextechOfferIds.Clear();

            var cand = (RunState.CardEntry)createCandidateMethod.Invoke(shop, new object[] { aug })!;
            run.Cards[cand.InstanceId] = cand;
            run.SelectionSet.Add(cand.InstanceId);
            run.HextechOfferIds.Add(aug.Id);

            var selOut = engine.Handle(new SelectSkillCommand { InstanceId = new InstanceId(cand.InstanceId) });
            Assert.Null(selOut.Error);

            // 验证选完当下已下发 CardPurchased + PlayerSkillEquipped（可能位于 PreSplitGameSim 或 Events 中）
            var allEvents = new List<IGameSimEvent>();
            if (selOut.PreSplitGameSim?.Events != null) allEvents.AddRange(selOut.PreSplitGameSim.Events);
            if (selOut.AdditionalPreSplitGameSims != null)
            {
                foreach (var ps in selOut.AdditionalPreSplitGameSims)
                    if (ps.Events != null) allEvents.AddRange(ps.Events);
            }
            allEvents.AddRange(selOut.Events);

            Assert.Contains(allEvents, e => e is GameSimEventCardPurchased cp && cp.InstanceId == cand.InstanceId);
            Assert.Contains(allEvents, e => e is GameSimEventPlayerSkillEquipped pe && pe.InstanceId == cand.InstanceId);
            equippedHexInstanceIds.Add(cand.InstanceId);
        }

        Assert.Equal(4, run.ActiveHextechIds.Count);
        var ownedSkills = run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill).ToList();
        Assert.Equal(7, ownedSkills.Count); // 3 原版旧底板技能 + 4 枚海克斯
        Assert.Equal(7, ownedSkills.Select(s => s.TemplateId).Distinct().Count());
        Assert.Equal(7, ownedSkills.Select(s => s.InstanceId).Distinct().Count());

        // 验证无第三方 Mod 时 ServerModHost 为全部 4 枚海克斯提供独立实例视觉绑定
        string tempModRoot = Path.Combine(Path.GetTempPath(), "bazaar_hex_disp_mods_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempModRoot);
        try
        {
            var modHost = new ServerModHost(Repo.Value, tempModRoot, tempModRoot);
            var activeBindings = modHost.CollectActiveVisualBindings(run);
            foreach (string instId in equippedHexInstanceIds)
            {
                Assert.True(activeBindings.ContainsKey(instId), $"海克斯实例 {instId} 缺失视觉绑定");
                Assert.Equal(HextechAugmentCatalog.VisualModId, activeBindings[instId].ModId);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempModRoot)) Directory.Delete(tempModRoot, recursive: true); } catch { }
        }

        // 验证退出重进（Resume）快照 + 事件流完整下发 7 枚唯一 TemplateId 技能（无遗漏、无重复、无幽灵）
        string snapJson = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(snapJson, Repo.Value);
        var stateSync = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(restored);
        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(restored);

        var syncSkills = stateSync.Cards.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill).ToList();
        Assert.Equal(7, syncSkills.Count);
        Assert.Equal(7, syncSkills.Select(c => c.TemplateId).Distinct().Count());

        var resumeSpawnedSkills = resumeEvents
            .OfType<GameSimEventCardSpawned>()
            .Where(e => e.CombatantId == ECombatantId.Player && e.Type == ECardType.Skill)
            .ToList();
        var resumeEquippedSkills = resumeEvents
            .OfType<GameSimEventPlayerSkillEquipped>()
            .Where(e => e.Owner == ECombatantId.Player)
            .ToList();

        Assert.Equal(7, resumeSpawnedSkills.Count);
        Assert.Equal(7, resumeSpawnedSkills.Select(e => e.TemplateId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(7, resumeEquippedSkills.Count);
        foreach (string instId in equippedHexInstanceIds)
        {
            Assert.Contains(resumeSpawnedSkills, e => e.InstanceId == instId);
            Assert.Contains(resumeEquippedSkills, e => e.InstanceId == instId);
        }
    }

    [Fact]
    public void HextechOffer_SameTierThreeChoicesAndReroll_AllHaveDistinctTemplateIds_PreventingFalseCanFuse()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, _) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261212);
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);

        // 模拟玩家已持有 1 枚白银、1 枚黄金、1 枚棱彩，再连刷 3 轮海克斯三选一
        foreach (string preOwnedId in new[] { "hex_s_silver_spoon", "hex_g_arcane_forging", "hex_p_infinite_wealth" })
        {
            var meta = HextechAugmentCatalog.TryGet(preOwnedId)!;
            run.ActiveHextechIds.Add(meta.Id);
            string instId = "skl_pre_" + meta.Id;
            run.Cards[instId] = CreateLegacyHextechSkillEntry(meta, Guid.Parse(meta.BaseVisualTemplateId), instId, ECombatantId.Player);
        }

        var ownedTemplates = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .Select(c => c.TemplateId)
            .ToHashSet();

        for (int stage = 1; stage <= 4; stage++)
        {
            shop.DealHextechAugmentOffer(stage, isReroll: false);
            var offerEntries = run.SelectionSet.Select(id => run.Cards[id]).ToList();
            Assert.Equal(3, offerEntries.Count);
            Assert.Equal(3, offerEntries.Select(e => e.TemplateId).Distinct().Count());
            Assert.All(offerEntries, e => Assert.DoesNotContain(e.TemplateId, ownedTemplates));

            // 免费刷新一次同样保证 3 个独立 TemplateId 且不与已持有冲突
            run.HextechRerollCountInStage++;
            shop.DealHextechAugmentOffer(stage, isReroll: true);
            var rerollEntries = run.SelectionSet.Select(id => run.Cards[id]).ToList();
            Assert.Equal(3, rerollEntries.Count);
            Assert.Equal(3, rerollEntries.Select(e => e.TemplateId).Distinct().Count());
            Assert.All(rerollEntries, e => Assert.DoesNotContain(e.TemplateId, ownedTemplates));
        }
    }

    [Fact]
    public void LegacySaveMigration_OldSharedDonorTemplateIds_AutoMigrateOnDeserializeAndResume()
    {
        // 构造老版本存档：3 枚棱彩海克斯全部错误共享旧 PrismaticDonorSkillId（11a262fe-...）
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, _) = CreateFreshRun(rules, EHero.Pygmalien, seed: 20261213);
        run.State = ERunState.Choice;
        run.Day = 14;
        run.Hour = 2;
        run.HextechStageIndex = 4;

        var legacyItems = new[]
        {
            ("hex_g_arcane_forging", Guid.Parse(LegacyGoldDonorSkillId), "skl_legacy_1"),
            ("hex_p_infinite_wealth", Guid.Parse(LegacyPrismaticDonorSkillId), "skl_legacy_2"),
            ("hex_p_hyper_accel", Guid.Parse(LegacyPrismaticDonorSkillId), "skl_legacy_3"),
            ("hex_p_double_cast", Guid.Parse(LegacyPrismaticDonorSkillId), "skl_legacy_4"),
        };

        foreach (var (hexId, oldGuid, instId) in legacyItems)
        {
            var meta = HextechAugmentCatalog.TryGet(hexId)!;
            run.ActiveHextechIds.Add(meta.Id);
            run.Cards[instId] = CreateLegacyHextechSkillEntry(meta, oldGuid, instId, ECombatantId.Player);
        }

        // 序列化为旧版快照 JSON（此时 3 枚棱彩在 JSON 里仍为同一个旧 TemplateId）
        string legacyJson = RunSnapshotSerializer.Serialize(run);
        Assert.Contains(LegacyPrismaticDonorSkillId, legacyJson, StringComparison.OrdinalIgnoreCase);

        // 反序列化自动迁移规范化为各自独立唯一 TemplateId
        var migrated = RunSnapshotSerializer.Deserialize(legacyJson, Repo.Value);
        var migratedSkills = legacyItems.Select(x => migrated.Cards[x.Item3]).ToList();

        Assert.Equal(4, migratedSkills.Select(s => s.TemplateId).Distinct().Count());
        foreach (var (hexId, _, instId) in legacyItems)
        {
            var meta = HextechAugmentCatalog.TryGet(hexId)!;
            Assert.Equal(Guid.Parse(meta.BaseVisualTemplateId), migrated.Cards[instId].TemplateId);
        }

        // Resume StateSync 与 ResumeEvents 全部携带新唯一 TemplateId，客户端不再被 P1-44 剔除
        var stateSync = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(migrated);
        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(migrated);

        var syncSkillTpls = stateSync.Cards
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill)
            .Select(c => c.TemplateId)
            .ToList();
        Assert.Equal(4, syncSkillTpls.Count);
        Assert.Equal(4, syncSkillTpls.Distinct().Count());

        var spawnedSkillTpls = resumeEvents
            .OfType<GameSimEventCardSpawned>()
            .Where(e => e.CombatantId == ECombatantId.Player && e.Type == ECardType.Skill)
            .Select(e => e.TemplateId)
            .ToList();
        Assert.Equal(4, spawnedSkillTpls.Count);
        Assert.Equal(4, spawnedSkillTpls.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void OpponentGhostAndReplay_MultipleSameTierHextechSkills_KeepDistinctWireGuidsAndReplayVisualBindings()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, engine) = CreateFreshRun(rules, EHero.Vanessa, seed: 20261214);
        Assert.Null(engine.StartRun().Error);

        // 玩家持有 2 枚棱彩，对手幽灵持有 3 枚棱彩
        foreach (string pHex in new[] { "hex_p_infinite_wealth", "hex_p_hyper_accel" })
        {
            var m = HextechAugmentCatalog.TryGet(pHex)!;
            run.ActiveHextechIds.Add(m.Id);
            string pid = "skl_p_" + m.Id;
            run.Cards[pid] = CreateLegacyHextechSkillEntry(m, Guid.Parse(m.BaseVisualTemplateId), pid, ECombatantId.Player);
        }

        var createOppEntry = typeof(RunEngine).GetMethod("CreateTransientOpponentEntry", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var usedOppIds = new HashSet<string>(StringComparer.Ordinal);
        var oppEntries = new List<RunState.CardEntry>();
        foreach (string oppHex in new[] { "hex_p_double_cast", "hex_p_hyper_accel", "hex_p_frost_cataclysm" })
        {
            var vTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(oppHex)!;
            var ci = new CardInstance(vTpl, CardTier.Diamond, null, "opp_skl_" + oppHex);
            Assert.False(MonsterPool.IsBlockedDebugOrBlankArtSkill(ci.Template));
            var oe = (RunState.CardEntry)createOppEntry.Invoke(engine, new object?[] { ci, ECardType.Skill, null, null, usedOppIds })!;
            oppEntries.Add(oe);
        }

        // 对手 3 枚棱彩海克斯的 Wire TemplateId 必须 100% 唯一且有效
        Assert.Equal(3, oppEntries.Select(e => e.TemplateId).Distinct().Count());
        foreach (var oe in oppEntries)
        {
            Assert.True(Pool.Value.IsAssetValid(oe.TemplateId.ToString()));
            Assert.StartsWith(HextechAugmentCatalog.VisualBindingPrefix, oe.CustomCardId);
        }

        // 无任何第三方 Mod 时，战报视觉绑定 JSON 仍必须完整包含己方与对手全部 sys_hextech:* 视觉绑定
        var buildReplayBindings = typeof(RunEngine).GetMethod("BuildReplayVisualBindingsJson", BindingFlags.Instance | BindingFlags.NonPublic)!;
        string? replayJson = (string?)buildReplayBindings.Invoke(engine, new object?[] { oppEntries });
        Assert.False(string.IsNullOrWhiteSpace(replayJson));
        using var doc = JsonDocument.Parse(replayJson!);
        Assert.True(doc.RootElement.TryGetProperty("sys_hextech:hex_p_infinite_wealth", out _));
        Assert.True(doc.RootElement.TryGetProperty("sys_hextech:hex_p_hyper_accel", out _));
        Assert.True(doc.RootElement.TryGetProperty("sys_hextech:hex_p_double_cast", out _));
        Assert.True(doc.RootElement.TryGetProperty("sys_hextech:hex_p_frost_cataclysm", out _));
    }

    [Fact]
    public void All27HextechAugments_EquippedSimultaneously_Emit27DistinctSkillsWithoutDropsOrDuplicates()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var (run, _) = CreateFreshRun(rules, EHero.Pygmalien, seed: 20261215);
        run.State = ERunState.Choice;

        var createCandidateMethod = typeof(ShopEngine).GetMethod("CreateHextechSkillCandidate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);

        foreach (var aug in HextechAugmentCatalog.All)
        {
            var entry = (RunState.CardEntry)createCandidateMethod.Invoke(shop, new object[] { aug })!;
            entry.Owner = ECombatantId.Player;
            entry.IsFreeCandidate = false;
            run.Cards[entry.InstanceId] = entry;
            run.ActiveHextechIds.Add(aug.Id);
        }

        string json = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(json, Repo.Value);
        var stateSync = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(restored);
        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(restored);

        var syncSkills = stateSync.Cards.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill).ToList();
        Assert.Equal(27, syncSkills.Count);
        Assert.Equal(27, syncSkills.Select(c => c.TemplateId).Distinct().Count());
        Assert.Equal(27, syncSkills.Select(c => c.InstanceId).Distinct().Count());

        var spawnedSkills = resumeEvents
            .OfType<GameSimEventCardSpawned>()
            .Where(e => e.CombatantId == ECombatantId.Player && e.Type == ECardType.Skill)
            .ToList();
        var equippedSkills = resumeEvents
            .OfType<GameSimEventPlayerSkillEquipped>()
            .Where(e => e.Owner == ECombatantId.Player)
            .ToList();

        Assert.Equal(27, spawnedSkills.Count);
        Assert.Equal(27, spawnedSkills.Select(e => e.TemplateId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(27, equippedSkills.Count);
        Assert.Equal(27, equippedSkills.Select(e => e.InstanceId).Distinct(StringComparer.Ordinal).Count());
    }
}
