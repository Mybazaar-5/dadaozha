using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 镜中世界（mirror-world）预设 Mod 契约与 Layer 1 防空白怪机制回归测试。
/// </summary>
public sealed class MirrorWorldModContractTests
{
    private const string DepletedDeviceTemplateId = "021639c0-4a9c-49d8-8254-6376994823e2";
    private const string KatanaTemplateId = "54f957f2-9522-486b-a7c6-bb234f74846c";
    private const string CutlassTemplateId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string EnergyPotionTemplateId = "54040bca-14e5-4f6d-bfa8-b67658adda0b";
    private const string FlurryOfBlowsSkillId = "304d505a-d914-4264-9142-b6efb7aca1ff";

    private static ModPackage LoadMirrorWorldPackage(out List<ModValidationIssue> scanIssues)
    {
        var shared = SharedGameDataFixture.Shared;
        string modDir = Path.Combine(shared.MainRepoRoot, "mods", "mirror-world");
        Assert.True(Directory.Exists(modDir), $"找不到内置镜中世界 Mod 目录：{modDir}");

        scanIssues = new List<ModValidationIssue>();
        var pkg = ModLoader.LoadSinglePackage(modDir, "mirror-world", scanIssues);
        Assert.NotNull(pkg);
        return pkg!;
    }

    [Fact]
    public void MirrorWorldMod_PassesValidation_WithZeroErrors()
    {
        var shared = SharedGameDataFixture.Shared;
        var pkg = LoadMirrorWorldPackage(out var scanIssues);

        Assert.DoesNotContain(scanIssues, i => i.Severity == ModValidationSeverity.Error);

        var (validPkgs, validateIssues, rejected) = ModValidator.ValidateAndSort(
            [pkg], shared.Repo, shared.ValidCardIds);

        Assert.Empty(rejected);
        Assert.Single(validPkgs);
        Assert.DoesNotContain(validateIssues, i => i.Severity == ModValidationSeverity.Error);

        var report = ModValidator.RunTenGateValidation(
            pkg, Array.Empty<ModPackage>(), shared.Repo, shared.ValidCardIds, runDynamicGates: false);
        Assert.True(report.Passed,
            "镜中世界 Mod 静态 8 闸门校验失败：" + string.Join("; ",
                report.Gates.SelectMany(g => g.Issues)
                    .Where(i => i.Severity == ModValidationSeverity.Error)
                    .Select(i => $"[G{i.GateId}:{i.Code}] {i.Message}")));
        Assert.Equal(0, report.ErrorCount);
    }

    [Fact]
    public void MirrorWorldMod_EventsAndSteps_UseZeroShellStandaloneIdentity_WithExactTiers()
    {
        var shared = SharedGameDataFixture.Shared;
        var pkg = LoadMirrorWorldPackage(out _);
        var eventsById = pkg.Events.ToDictionary(e => e.EventId, StringComparer.OrdinalIgnoreCase);

        var expectedTiers = new Dictionary<string, (string ExpectedType, string ExpectedTier)>
        {
            ["mirror-world:enc_mirror_entrance"] = ("EventEncounter", "Legendary"),
            ["mirror-world:enc_mirror_vault"] = ("EventEncounter", "Legendary"),
            ["mirror-world:enc_mirror_boss_victory_bridge"] = ("EventEncounter", "Legendary"),
            ["mirror-world:enc_mirror_boss"] = ("CombatEncounter", "Legendary"),
            ["mirror-world:enc_mirror_altar"] = ("EventEncounter", "Diamond"),
            ["mirror-world:enc_mirror_merchant_silver"] = ("EventEncounter", "Diamond"),
            ["mirror-world:enc_mirror_merchant_dark"] = ("EventEncounter", "Diamond"),
            ["mirror-world:enc_outpost_silver"] = ("CombatEncounter", "Gold"),
            ["mirror-world:enc_outpost_dark"] = ("CombatEncounter", "Gold"),
            ["mirror-world:enc_outpost_prism"] = ("CombatEncounter", "Gold"),
        };

        var seenGuids = new HashSet<Guid>();
        foreach (var (eventId, (expectedType, expectedTier)) in expectedTiers)
        {
            Assert.True(eventsById.TryGetValue(eventId, out var ev), $"缺少镜中世界事件 '{eventId}'");
#pragma warning disable CS0618
            Assert.True(string.IsNullOrWhiteSpace(ev!.BaseVisualTemplateId),
                $"零借壳规范下事件 '{eventId}' 不得再声明废弃的 baseVisualTemplateId");
#pragma warning restore CS0618
            Assert.Equal(expectedType, ev.EventType);
            Assert.Equal(expectedTier, ev.StartingTier);
            Assert.True(StandaloneCardIdentity.HasValidNeutralArtKey(ev.EventType, "Medium"));

            Guid wireGuid = StandaloneCardIdentity.ResolveWireGuid(ev.EventId);
            Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(wireGuid));
            Assert.True(seenGuids.Add(wireGuid), $"事件 '{eventId}' 独立 UUIDv5 重复");
            Assert.Null(shared.Repo.GetCard(wireGuid.ToString("D")));

            foreach (var step in ev.Steps)
            {
#pragma warning disable CS0618
                Assert.True(string.IsNullOrWhiteSpace(step.BaseVisualTemplateId),
                    $"零借壳规范下步骤 '{step.CustomId}' 不得再声明废弃的 baseVisualTemplateId");
#pragma warning restore CS0618
                Assert.True(StandaloneCardIdentity.HasValidNeutralArtKey(step.Type, step.Size));
                Guid stepGuid = StandaloneCardIdentity.ResolveWireGuid(step.CustomId);
                Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(stepGuid));
                Assert.True(seenGuids.Add(stepGuid), $"步骤 '{step.CustomId}' 独立 UUIDv5 重复");
                Assert.Null(shared.Repo.GetCard(stepGuid.ToString("D")));
            }
        }
    }

    [Fact]
    public void MirrorWorldMod_OutpostAndFallbackBossMonsters_BuildPopulatedBoards_AndSimulateCombat()
    {
        var shared = SharedGameDataFixture.Shared;
        var pkg = LoadMirrorWorldPackage(out _);

        // 构造含 mirror-world 自定义卡牌（如 skill_mirror_resonance）的隔离仓库以供终局 Boss 兜底与战斗验证
        var customCardTemplates = pkg.Cards
            .Select(c => c.ToCardTemplate(pkg.Manifest.Id))
            .ToList();
        var customMonsters = pkg.Events
            .Where(e => e.CombatMonster != null)
            .Select(e => e.CombatMonster!)
            .ToList();
        var overlayRepo = shared.Repo.CreateWithOverlay(customCardTemplates, customMonsters);

        var eventsById = pkg.Events.ToDictionary(e => e.EventId, StringComparer.OrdinalIgnoreCase);

        string[] outpostEventIds =
        [
            "mirror-world:enc_outpost_silver",
            "mirror-world:enc_outpost_dark",
            "mirror-world:enc_outpost_prism"
        ];

        // 构造一个标准的 Day 12 测试玩家对抗各前哨怪与终局 Boss 兜底
        PlayerState BuildChallengerPlayer()
        {
            var p = new PlayerState("test_player", "Challenger", HeroNames.Vanessa, 2600, 20, 0, 10)
            {
                Level = 12
            };
            p.Hand.UnlockedMask = 1023;
            p.Hand.TryPlaceOrShift(new CardInstance(overlayRepo.GetCard(KatanaTemplateId)!, CardTier.Diamond), 0);
            p.Hand.TryPlaceOrShift(new CardInstance(overlayRepo.GetCard(CutlassTemplateId)!, CardTier.Diamond), 2);
            p.Hand.TryPlaceOrShift(new CardInstance(overlayRepo.GetCard(EnergyPotionTemplateId)!, CardTier.Gold), 4);
            p.Skills.Add(new CardInstance(overlayRepo.GetCard(FlurryOfBlowsSkillId)!, CardTier.Gold));
            p.PrepareForCombat();
            return p;
        }

        foreach (string evId in outpostEventIds)
        {
            var ev = eventsById[evId];
            Assert.NotNull(ev.CombatMonster);

            var monsterState = CombatSimulator.BuildMonsterPlayerState(overlayRepo, ev.CombatMonster!);

            Assert.True(monsterState.HealthMax >= 2000,
                $"{evId} 血量过低：{monsterState.HealthMax}");
            Assert.True(monsterState.Hand.Cards.Count >= 4,
                $"{evId} 装备数量不足：{monsterState.Hand.Cards.Count}");
            Assert.True(monsterState.Skills.Count >= 1,
                $"{evId} 缺少技能：{monsterState.Skills.Count}");
            Assert.DoesNotContain(monsterState.Hand.Cards,
                c => string.Equals(c.Template.Id, DepletedDeviceTemplateId, StringComparison.OrdinalIgnoreCase));

            int occupiedSlots = monsterState.Hand.Cards.Sum(c => c.SlotWidth);
            Assert.InRange(occupiedSlots, 8, 10);

            var result = CombatSimulator.Simulate(
                overlayRepo,
                BuildChallengerPlayer(),
                monsterState,
                seed: 20261213,
                combatType: "PVE",
                recordTimeline: false,
                recordEvents: true);

            Assert.True(result.DurationMs > 0, $"{evId} 战斗时长异常");
            Assert.False(result.IsTimeout, $"{evId} 战斗不应超时卡死");
            Assert.NotEmpty(result.Events);
            Assert.True(result.Player2TotalDamageDealt > 0 || result.Player2TotalShieldGained > 0,
                $"{evId} 野怪未产生任何有效伤害或护盾（dmg={result.Player2TotalDamageDealt}, shield={result.Player2TotalShieldGained}）");
        }

        // 同时验证终局 Boss 兜底盘面与专属传奇技能
        var bossEv = eventsById["mirror-world:enc_mirror_boss"];
        Assert.Equal("DayStartPlayerMirror", bossEv.BossType);
        Assert.NotNull(bossEv.CombatMonster);
        var bossState = CombatSimulator.BuildMonsterPlayerState(overlayRepo, bossEv.CombatMonster!);
        Assert.True(bossState.HealthMax >= 3000, $"终局 Boss 兜底血量不足：{bossState.HealthMax}");
        Assert.True(bossState.Hand.Cards.Count >= 4, $"终局 Boss 兜底装备不足：{bossState.Hand.Cards.Count}");
        Assert.Contains(bossState.Skills,
            s => string.Equals(s.Template.Id, "mirror-world:skill_mirror_resonance", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(bossState.Hand.Cards,
            c => string.Equals(c.Template.Id, DepletedDeviceTemplateId, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MonsterTemplate_NormalizeLegacyFlatFields_MigratesFlatJson_AndValidatorBlocksEmptyCombatMonster()
    {
        var shared = SharedGameDataFixture.Shared;

        // 1. 验证旧版扁平 JSON 能够被无损归一化到标准 Player 结构并补齐递增 SocketId
        const string legacyJson = """
        {
          "Id": "legacy-mod:mon_flat_guard",
          "Name": "扁平旧版守卫",
          "Health": 1800,
          "Level": 11,
          "Board": [
            { "TemplateId": "54f957f2-9522-486b-a7c6-bb234f74846c", "Tier": "Gold" },
            { "TemplateId": "54040bca-14e5-4f6d-bfa8-b67658adda0b", "Tier": "Diamond" }
          ],
          "Skills": [
            { "TemplateId": "304d505a-d914-4264-9142-b6efb7aca1ff", "Tier": "Gold" }
          ]
        }
        """;

        var monster = JsonSerializer.Deserialize<MonsterTemplate>(legacyJson);
        Assert.NotNull(monster);

        bool migrated = monster!.NormalizeLegacyFlatFields();
        Assert.True(migrated);
        Assert.Equal("扁平旧版守卫", monster.InternalName);
        Assert.Equal(1800, monster.Player.Attributes["HealthMax"]);
        Assert.Equal(1800, monster.Player.Attributes["Health"]);
        Assert.Equal(11, monster.Player.Attributes["Level"]);
        Assert.Equal(2, monster.Player.Hand.Items.Count);
        Assert.Equal("Socket_0", monster.Player.Hand.Items[0].SocketId);
        Assert.Equal("Socket_1", monster.Player.Hand.Items[1].SocketId);
        Assert.Single(monster.Player.Skills);
        Assert.Equal(FlurryOfBlowsSkillId, monster.Player.Skills[0].TemplateId);
        Assert.Null(monster.LegacyExtensionData);

        // 幂等性：再次调用不发生重复变更
        Assert.False(monster.NormalizeLegacyFlatFields());

        var builtState = CombatSimulator.BuildMonsterPlayerState(shared.Repo, monster);
        Assert.Equal(1800, builtState.HealthMax);
        Assert.Equal(11, builtState.Level);
        Assert.Equal(2, builtState.Hand.Cards.Count);
        Assert.Single(builtState.Skills);

        // 2. 验证 ModValidator 硬门禁拦截 0 装备空白 CombatEncounter（非 DayStartPlayerMirror）
        var emptyMonsterPkg = new ModPackage
        {
            RootDirectory = Path.GetTempPath(),
            Manifest = new ModManifest
            {
                Id = "empty-mob-test",
                Name = "空白怪拦截测试",
                Version = "1.0.0",
                Scope = "multiplayer-safe"
            },
            Events =
            {
                new CustomEventDefinition
                {
                    EventId = "empty-mob-test:enc_blank_mob",
                    EventType = "CombatEncounter",
                    StartingTier = "Gold",
                    TitleZh = "空白守卫",
                    DescZh = "故意缺失装备的空白怪测试夹具",
                    CombatMonster = new MonsterTemplate
                    {
                        Id = "empty-mob-test:mon_blank",
                        InternalName = "空白守卫",
                        Player = new MonsterPlayerData
                        {
                            Attributes = new Dictionary<string, double> { ["HealthMax"] = 1000, ["Level"] = 5 }
                        }
                    }
                }
            }
        };

        var (_, issues, rejected) = ModValidator.ValidateAndSort(
            [emptyMonsterPkg], shared.Repo, shared.ValidCardIds);
        Assert.Contains("empty-mob-test", rejected);
        Assert.Contains(issues, i =>
            i.Severity == ModValidationSeverity.Error
            && i.Code == "COMBAT_MONSTER_EMPTY_LOADOUT");

        // 3. 验证 DayStartPlayerMirror 动态镜像 Boss 豁免静态装备硬拦截
        var dynamicMirrorPkg = new ModPackage
        {
            RootDirectory = Path.GetTempPath(),
            Manifest = new ModManifest
            {
                Id = "mirror-exempt-test",
                Name = "镜像 Boss 豁免测试",
                Version = "1.0.0",
                Scope = "multiplayer-safe"
            },
            Events =
            {
                new CustomEventDefinition
                {
                    EventId = "mirror-exempt-test:enc_dyn_mirror",
                    EventType = "CombatEncounter",
                    StartingTier = "Gold",
                    TitleZh = "动态镜像测试",
                    DescZh = "动态玩家镜像豁免静态空盘面拦截",
                    BossType = "DayStartPlayerMirror",
                    CombatMonster = new MonsterTemplate
                    {
                        Id = "mirror-exempt-test:mon_dyn_mirror",
                        InternalName = "动态镜像"
                    }
                }
            }
        };

        var (_, mirrorIssues, _) = ModValidator.ValidateAndSort(
            [dynamicMirrorPkg], shared.Repo, shared.ValidCardIds);
        Assert.DoesNotContain(mirrorIssues, i => i.Code == "COMBAT_MONSTER_EMPTY_LOADOUT");
    }

    [Fact]
    public void MirrorWorldMod_CustomCards_AreZeroShellStandalone_WithZeroToxicTagsAndValidArtKeys()
    {
        var shared = SharedGameDataFixture.Shared;
        var pkg = LoadMirrorWorldPackage(out _);
        Assert.NotEmpty(pkg.Cards);

        var toxicTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Unsellable",
            "WillAutoSellOnExit",
            "NonInteractable"
        };

        var items = pkg.Cards
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.True(items.Count >= 2, $"mirror-world 应至少包含 2 张自定义 Item，实际={items.Count}");

        foreach (var card in pkg.Cards)
        {
#pragma warning disable CS0618
            Assert.True(string.IsNullOrWhiteSpace(card.BaseVisualTemplateId),
                $"零借壳规范下自定义卡 '{card.CustomId}' 不得再声明废弃的 baseVisualTemplateId");
#pragma warning restore CS0618
            Assert.True(StandaloneCardIdentity.HasValidNeutralArtKey(card.Type, card.Size),
                $"自定义卡 '{card.CustomId}' (Type={card.Type}, Size={card.Size}) 无法命中 CleanArtKeyRegistry");

            Guid wireGuid = StandaloneCardIdentity.ResolveWireGuid(card.CustomId);
            Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(wireGuid));
            Assert.Null(shared.Repo.GetCard(wireGuid.ToString("D")));

            var tpl = card.ToCardTemplate(pkg.Manifest.Id);
            var allTags = (tpl.HiddenTags ?? Enumerable.Empty<string>())
                .Concat(tpl.Tags ?? Enumerable.Empty<string>());
            Assert.DoesNotContain(allTags, t => toxicTags.Contains(t));
            Assert.DoesNotContain("Tiny", allTags, StringComparer.OrdinalIgnoreCase);
        }

        // 镜影拓印仪必须以独立 Medium Legendary 物品生成，具备合法中性 ArtKey 且可售零毒标签
        var replicator = pkg.Cards.Single(c =>
            string.Equals(c.CustomId, "mirror-world:item_mirror_replicator", StringComparison.OrdinalIgnoreCase));
        var replicatorTpl = replicator.ToCardTemplate(pkg.Manifest.Id);
        Assert.Equal("Item", replicatorTpl.Type);
        Assert.Equal("Medium", replicatorTpl.Size);
        Assert.Equal("Legendary", replicatorTpl.StartingTier);
        Assert.Equal(StandaloneCardIdentity.CleanArtKeyRegistry[("Item", "Medium")],
            StandaloneCardIdentity.ResolveNeutralArtKey(replicatorTpl.Type, replicatorTpl.Size));
    }

    [Fact]
    public void ModValidator_IgnoresDeprecatedDepletedDeviceShell_EmitsInfoOnly_AndKeepsItemSellable()
    {
        var shared = SharedGameDataFixture.Shared;

        static ModPackage BuildSingleItemPkg(string modId, CustomCardDefinition card) => new()
        {
            RootDirectory = Path.GetTempPath(),
            Manifest = new ModManifest
            {
                Id = modId,
                Name = modId,
                Version = "1.0.0",
                Scope = "multiplayer-safe"
            },
            Cards = { card }
        };

        // 零借壳架构下，老 Mod 即使残留废弃 baseVisualTemplateId=Depleted Device，引擎 100% 忽略绝不借壳：
        // Gate #3 仅出 Info 级 DEPRECATED_BASE_VISUAL_ID，不报错拒载，生成卡 100% 可售零 Unsellable 毒标签
#pragma warning disable CS0618
        var legacySellableItem = new CustomCardDefinition
        {
            CustomId = "legacy-shell-compat:item_clone_legacy",
            BaseVisualTemplateId = DepletedDeviceTemplateId,
            Type = "Item",
            Size = "Medium",
            StartingTier = "Legendary",
            SpawningEligibility = "GuidOnly",
            Heroes = ["Common"],
            Tags = ["Relic", "Tech"],
            HiddenTags = ["Passive"],
            TitleZh = "兼容旧包拓印仪",
            DescZh = "老包残留废弃 Depleted Device 壳字段，零借壳引擎应忽略该字段并保持完全可售。",
            CustomSellEffect = "ExactCloneLeftmostItem",
            Attributes = new Dictionary<string, double>
            {
                ["BuyPrice"] = 24,
                ["SellPrice"] = 12
            }
        };
#pragma warning restore CS0618

        var pkg = BuildSingleItemPkg("legacy-shell-compat", legacySellableItem);
        var (validPkgs, issues, rejected) = ModValidator.ValidateAndSort([pkg], shared.Repo, shared.ValidCardIds);
        Assert.Empty(rejected);
        Assert.Single(validPkgs);
        Assert.DoesNotContain(issues, i => i.Severity == ModValidationSeverity.Error);
        Assert.Contains(issues, i =>
            i.Severity == ModValidationSeverity.Info
            && i.Code == "DEPRECATED_BASE_VISUAL_ID"
            && i.GateId == 3);

        var rep = ModValidator.RunTenGateValidation(
            pkg, Array.Empty<ModPackage>(), shared.Repo, shared.ValidCardIds, runDynamicGates: false);
        Assert.True(rep.Passed);
        Assert.Equal(0, rep.ErrorCount);
        Assert.Contains(rep.Gates[2].Issues, i =>
            i.Severity == ModValidationSeverity.Info
            && i.Code == "DEPRECATED_BASE_VISUAL_ID");

        var synthesizedTpl = legacySellableItem.ToCardTemplate("legacy-shell-compat");
        Assert.DoesNotContain("Unsellable", synthesizedTpl.HiddenTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Unsellable", synthesizedTpl.Tags, StringComparer.OrdinalIgnoreCase);

        byte[] jsonBytes = StandaloneCardIdentity.SynthesizeCardJsonBytes(synthesizedTpl);
        using var doc = JsonDocument.Parse(jsonBytes);
        Assert.Equal(
            StandaloneCardIdentity.ResolveWireGuidString(legacySellableItem.CustomId),
            doc.RootElement.GetProperty("Id").GetString(),
            ignoreCase: true);
        Assert.NotEqual(DepletedDeviceTemplateId, doc.RootElement.GetProperty("Id").GetString(), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            doc.RootElement.GetProperty("HiddenTags").EnumerateArray().Select(e => e.GetString()),
            t => string.Equals(t, "Unsellable", StringComparison.OrdinalIgnoreCase));
    }
}
