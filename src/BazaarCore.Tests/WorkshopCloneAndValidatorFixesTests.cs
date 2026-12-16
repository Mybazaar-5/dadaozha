using System.Text;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Mods;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 创意工坊原版克隆占位符归一化与 ModValidator 效果分类标签一致性行为回归测试：
///   1. 克隆原版「肉干 (Jerky)」导出草稿：自动将 {ability.0}/{ability.1} 转为 {attr.HealAmount}/{attr.Custom_0}，0 占位符裸露；
///   2. 兼容已存旧 Mod：磁盘旧 JSON 含 {ability.0}/{ability.1} 经 ServerModHost 加载后，视觉绑定、运行时模板与词典均自动清洗；
///   3. 通用归一化契约：覆盖 {aura.X}（含恒等 Multiply 1.0 修饰器）、{ability.X.targets}、{aura.X.mod}、{item.Attr} 与毫秒固定值；
///   4. ModValidator 隐藏标签一致性：克隆 Lunch Box / Citrus / The Tome of Yyahan（TActionPlayerModifyAttribute HealthRegen）0 误报；
///   5. Aura / Quest 奖励动作识别 0 误报，同时无对应效果的冗余分类标签仍精准报 HIDDEN_TAG_WITHOUT_MATCHING_EFFECT。
/// </summary>
public sealed class WorkshopCloneAndValidatorFixesTests
{
    private const string JerkyTemplateId = "bf480fe7-530e-4a33-b494-1cb9a841f996";
    private const string LunchBoxTemplateId = "a01cd513-8d2b-45c7-b5ba-6d4dcdd23065";
    private const string CitrusTemplateId = "deaad0b0-27bc-4800-928f-0fdf443d2c2d";
    private const string TomeOfYyahanTemplateId = "c35bd10f-8ada-44e5-b32e-427787e6f0b6";

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static (ServerModHost Host, WorkshopValidatorService Validator, string TempRoot) CreateIsolatedWorkshop(
        Action<string>? seedModsDir = null)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_workshop_fix_{Guid.NewGuid():N}");
        string tempState = Path.Combine(tempRoot, "state");
        string tempMods = Path.Combine(tempRoot, "mods");
        Directory.CreateDirectory(tempState);
        Directory.CreateDirectory(tempMods);
        seedModsDir?.Invoke(tempMods);

        var modHost = new ServerModHost(
            Fx.Repo,
            Fx.DataDir,
            tempState,
            Fx.CreateValidCardIdsCopy(),
            modsRootOverride: tempMods);
        var validator = new WorkshopValidatorService(modHost);
        return (modHost, validator, tempRoot);
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static CustomCardDefinition ExtractCloneDraft(object? blueprintPayload)
    {
        Assert.NotNull(blueprintPayload);
        string json = JsonSerializer.Serialize(blueprintPayload, GameDatabaseLoader.JsonOptions);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("cloneDraftTemplate", out var draftEl));
        var draft = JsonSerializer.Deserialize<CustomCardDefinition>(draftEl.GetRawText(), GameDatabaseLoader.JsonOptions);
        Assert.NotNull(draft);
        return draft!;
    }

    [Fact]
    public void ExportBaseCardBlueprint_JerkyClone_NormalizesAbilityPlaceholdersToAttrTokens()
    {
        var (_, validator, tempRoot) = CreateIsolatedWorkshop();
        try
        {
            var payload = validator.ExportBaseCardBlueprint(JerkyTemplateId);
            var draft = ExtractCloneDraft(payload);

            Assert.NotEmpty(draft.ActiveTooltipsZh);
            Assert.NotEmpty(draft.PassiveTooltipsZh);

            string allTips = string.Join("\n", draft.ActiveTooltipsZh.Concat(draft.PassiveTooltipsZh));
            Assert.DoesNotContain("{ability.", allTips, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{aura.", allTips, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("{attr.HealAmount}", string.Join("\n", draft.ActiveTooltipsZh), StringComparison.Ordinal);
            Assert.Contains("{attr.Custom_0}", string.Join("\n", draft.PassiveTooltipsZh), StringComparison.Ordinal);

            // 转为运行时 CardTemplate 后同样 0 残留
            var runtimeTpl = draft.ToCardTemplate("test-mod");
            Assert.NotNull(runtimeTpl.Localization?.Tooltips);
            foreach (var tip in runtimeTpl.Localization!.Tooltips!)
            {
                string txt = tip.Content?.Text ?? string.Empty;
                Assert.DoesNotContain("{ability.", txt, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("{aura.", txt, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            CleanupDir(tempRoot);
        }
    }

    [Fact]
    public void ServerModHost_LegacySavedModWithAbilityPlaceholders_AutoNormalizedOnLoad()
    {
        var jerkyVanilla = Fx.Repo.GetCard(JerkyTemplateId);
        Assert.NotNull(jerkyVanilla);

        const string modId = "legacy-jerky-pack";
        const string customCardId = "legacy-jerky-pack:jerky_custom";

        var (modHost, validator, tempRoot) = CreateIsolatedWorkshop(modsDir =>
        {
            string pkgDir = Path.Combine(modsDir, modId);
            string cardsDir = Path.Combine(pkgDir, "cards");
            Directory.CreateDirectory(cardsDir);

            var manifest = new ModManifest
            {
                Id = modId,
                Name = "旧版克隆肉干兼容测试包",
                Version = "1.0.0",
                Author = "test",
                Description = "验证已存旧 Mod 中残留的旧占位符在加载与打开工作区时自动清洗",
                EnabledByDefault = true,
            };
            File.WriteAllText(
                Path.Combine(pkgDir, "mod.json"),
                JsonSerializer.Serialize(manifest, GameDatabaseLoader.JsonOptions),
                Encoding.UTF8);

            // 构造模拟旧版工坊落盘的肉干克隆卡（原文含未转换的 {ability.0} 与 {ability.1}）
            var legacyCard = new CustomCardDefinition
            {
                CustomId = customCardId,
                Type = "Item",
                Size = jerkyVanilla!.Size,
                StartingTier = jerkyVanilla.StartingTier,
                SpawningEligibility = "Always",
                Heroes = new List<string>(jerkyVanilla.Heroes),
                Tags = jerkyVanilla.Tags.Where(CardTagContract.IsOfficialVisibleCardTag).ToList(),
                HiddenTags = new List<string>(jerkyVanilla.HiddenTags),
                TitleZh = "旧版魔改肉干",
                TitleEn = "Legacy Custom Jerky",
                DescZh = "旧版克隆肉干：{ability.0}",
                ActiveTooltipsZh = ["治疗{ability.0}生命值"],
                PassiveTooltipsZh = ["当你赢得一场与野怪的战斗时，此物品永久+{ability.1}最大弹药量"],
                Tiers = jerkyVanilla.Tiers,
                Abilities = new Dictionary<string, AbilityDefinition>(jerkyVanilla.Abilities),
                Auras = new Dictionary<string, AuraDefinition>(jerkyVanilla.Auras),
            };
            File.WriteAllText(
                Path.Combine(cardsDir, "jerky_custom.json"),
                JsonSerializer.Serialize(legacyCard, GameDatabaseLoader.JsonOptions),
                Encoding.UTF8);
        });

        try
        {
            // 1. ServerModHost 加载后视觉绑定（供 PC/Android 下发）必须已自动清洗
            Assert.True(modHost.VisualBindingsByCustomId.TryGetValue(customCardId, out var binding));
            Assert.NotNull(binding);
            Assert.Contains("{attr.HealAmount}", string.Join("\n", binding!.ActiveTooltipsZh), StringComparison.Ordinal);
            Assert.Contains("{attr.Custom_0}", string.Join("\n", binding.PassiveTooltipsZh), StringComparison.Ordinal);
            Assert.DoesNotContain("{ability.", binding.DescZh ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{ability.", string.Join("\n", binding.ActiveTooltipsZh), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{ability.", string.Join("\n", binding.PassiveTooltipsZh), StringComparison.OrdinalIgnoreCase);

            // 2. 运行时 ActiveRepository 模板同样已自动清洗
            string wireId = StandaloneCardIdentity.ResolveWireGuidString(customCardId);
            var loadedTpl = modHost.ActiveRepository.GetCard(wireId) ?? modHost.ActiveRepository.GetCard(customCardId);
            Assert.NotNull(loadedTpl);
            var tipTexts = loadedTpl!.Localization?.Tooltips?.Select(t => t.Content?.Text ?? string.Empty).ToList() ?? [];
            Assert.NotEmpty(tipTexts);
            Assert.All(tipTexts, txt =>
            {
                Assert.DoesNotContain("{ability.", txt, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("{aura.", txt, StringComparison.OrdinalIgnoreCase);
            });

            // 3. 工坊重新打开旧 Mod 工作区时，cards 节点同样返回已清洗草稿（含 {attr.HealAmount}/{attr.Custom_0} 且 0 残留）
            var (found, wsPayload) = validator.LoadModWorkspace(modId);
            Assert.True(found);
            Assert.NotNull(wsPayload);
            string wsJson = JsonSerializer.Serialize(wsPayload, GameDatabaseLoader.JsonOptions);
            using var wsDoc = JsonDocument.Parse(wsJson);
            Assert.True(wsDoc.RootElement.TryGetProperty("workspace", out var wsEl)
                || wsDoc.RootElement.TryGetProperty("Workspace", out wsEl));
            Assert.True(wsEl.TryGetProperty("cards", out var cardsEl)
                || wsEl.TryGetProperty("Cards", out cardsEl));
            var wsCards = JsonSerializer.Deserialize<List<CustomCardDefinition>>(cardsEl.GetRawText(), GameDatabaseLoader.JsonOptions);
            Assert.NotNull(wsCards);
            Assert.Single(wsCards!);
            var reloadedCard = wsCards![0];
            string reloadedDisplayText = string.Join(
                "\n",
                new[] { reloadedCard.DescZh ?? string.Empty, reloadedCard.DescEn ?? string.Empty }
                    .Concat(reloadedCard.ActiveTooltipsZh)
                    .Concat(reloadedCard.PassiveTooltipsZh)
                    .Concat(reloadedCard.ActiveTooltipsEn ?? [])
                    .Concat(reloadedCard.PassiveTooltipsEn ?? []));
            Assert.DoesNotContain("{ability.", reloadedDisplayText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("{aura.", reloadedDisplayText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("{attr.HealAmount}", reloadedDisplayText, StringComparison.Ordinal);
            Assert.Contains("{attr.Custom_0}", reloadedDisplayText, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(tempRoot);
        }
    }

    [Fact]
    public void NormalizeTooltipPlaceholdersForCard_CoversAuraIdentityModifierTargetsModAndDurationFixed()
    {
        var card = new CustomCardDefinition
        {
            CustomId = "test-mod:placeholder_matrix",
            Type = "Item",
            Size = "Medium",
            StartingTier = "Silver",
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Custom_0"] = 5,
                ["Custom_1"] = 10,
                ["HasteTargets"] = 2,
                ["DamageAmount"] = 30,
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Action = new RuleNode
                    {
                        Type = "TActionCardHaste",
                        ReferenceValue = new RuleNode
                        {
                            Type = "TFixedValue",
                            RawValueNode = JsonSerializer.SerializeToElement(2000.0),
                        },
                    }
                },
            },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "DamageAmount",
                        ReferenceValue = new RuleNode
                        {
                            Type = "TReferenceValueCardAttribute",
                            AttributeType = "Custom_0",
                            Target = new RuleNode { Type = "TTargetCardSelf" },
                            Modifier = new ValueModifierNode
                            {
                                ModifyMode = "Multiply",
                                Value = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(1.0) },
                                ShouldRound = true,
                            }
                        }
                    }
                },
                ["1"] = new AuraDefinition
                {
                    Id = "1",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "DamageAmount",
                        ReferenceValue = new RuleNode
                        {
                            Type = "TReferenceValueCardCount",
                            Modifier = new ValueModifierNode
                            {
                                ModifyMode = "Multiply",
                                Value = new RuleNode
                                {
                                    Type = "TReferenceValueCardAttribute",
                                    AttributeType = "Custom_1",
                                    Target = new RuleNode { Type = "TTargetCardSelf" },
                                }
                            }
                        }
                    }
                },
            },
            ActiveTooltipsZh = ["加速 {ability.0.targets} 件相邻物品 {ability.0} 秒，造成 {item.DamageAmount} 伤害"],
            PassiveTooltipsZh = ["相邻武器 +{aura.0} 伤害；每有一件工具 +{aura.1.mod} 伤害"],
        };

        Assert.True(card.NormalizeTooltipPlaceholders());
        Assert.Equal("加速 {attr.HasteTargets} 件相邻物品 2 秒，造成 {attr.DamageAmount} 伤害", card.ActiveTooltipsZh[0]);
        Assert.Equal("相邻武器 +{attr.Custom_0} 伤害；每有一件工具 +{attr.Custom_1} 伤害", card.PassiveTooltipsZh[0]);
    }

    [Fact]
    public void ModValidator_ClonedVanillaRegenItems_LunchBoxCitrusTomeOfYyahan_ZeroFalsePositiveHiddenTagWarnings()
    {
        var (_, validator, tempRoot) = CreateIsolatedWorkshop();
        try
        {
            var pkg = new ModPackage
            {
                Manifest = new ModManifest
                {
                    Id = "test-regen-clones",
                    Name = "原版再生卡克隆验证包",
                    Version = "1.0.0",
                    Author = "test",
                    Description = "验证克隆 Lunch Box / Citrus / The Tome of Yyahan 均零误报黄字",
                },
                RootDirectory = tempRoot,
            };

            (string TplId, string CustomId)[] targets =
            [
                (LunchBoxTemplateId, "test-regen-clones:lunch_box_custom"),
                (CitrusTemplateId, "test-regen-clones:citrus_custom"),
                (TomeOfYyahanTemplateId, "test-regen-clones:tome_yyahan_custom"),
            ];

            foreach (var (tplId, cid) in targets)
            {
                var draft = ExtractCloneDraft(validator.ExportBaseCardBlueprint(tplId));
                draft.CustomId = cid;
                // 确认克隆后也不含 {ability.*} 残留
                string tips = string.Join("\n", draft.ActiveTooltipsZh.Concat(draft.PassiveTooltipsZh));
                Assert.DoesNotContain("{ability.", tips, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("{aura.", tips, StringComparison.OrdinalIgnoreCase);
                pkg.Cards.Add(draft);
            }

            var (_, issues, _) = ModValidator.ValidateAndSort([pkg], Fx.Repo, Fx.CreateValidCardIdsCopy());
            var hiddenTagWarnings = issues
                .Where(i => string.Equals(i.Code, "HIDDEN_TAG_WITHOUT_MATCHING_EFFECT", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.Empty(hiddenTagWarnings);
        }
        finally
        {
            CleanupDir(tempRoot);
        }
    }

    [Fact]
    public void ModValidator_CheckItemHiddenTagConsistency_RecognizesAuraAndQuestRewards_WhileFlaggingTrulyUnusedTags()
    {
        var pkg = new ModPackage
        {
            Manifest = new ModManifest
            {
                Id = "test-hidden-tag-audit",
                Name = "隐藏效果分类标签边界验证包",
                Version = "1.0.0",
                Author = "test",
                Description = "验证 Aura 与 Quest 奖励识别 0 误报，且真正未生效标签仍精准拦截",
            },
            RootDirectory = Path.GetTempPath(),
        };

        // 1. 仅靠 Aura 施加 HealthRegen + BurnApplyAmount -> 勾 Regen / Burn 不应误报
        pkg.Cards.Add(new CustomCardDefinition
        {
            CustomId = "test-hidden-tag-audit:aura_regen_burn",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Heroes = [HeroNames.Common],
            Tags = ["Food"],
            HiddenTags = ["Regen", "Burn"],
            TitleZh = "光环再生灼烧炉",
            DescZh = "提供再生与灼烧光环。",
            PassiveTooltipsZh = ["获得 3 再生，相邻物品获得 +2 灼烧"],
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionPlayerModifyAttribute",
                        AttributeType = "HealthRegen",
                        ReferenceValue = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(3.0) },
                    }
                },
                ["1"] = new AuraDefinition
                {
                    Id = "1",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "BurnApplyAmount",
                        ReferenceValue = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(2.0) },
                    }
                },
            }
        });

        // 2. 仅靠 Quest 奖励技能施加 Poison -> 勾 Poison 不应误报
        pkg.Cards.Add(new CustomCardDefinition
        {
            CustomId = "test-hidden-tag-audit:quest_poison_relic",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Heroes = [HeroNames.Common],
            Tags = ["Relic"],
            HiddenTags = ["Poison"],
            TitleZh = "剧毒任务圣物",
            DescZh = "完成任务后解锁剧毒效果。",
            PassiveTooltipsZh = ["任务完成后对敌人施加剧毒"],
            Quests =
            [
                new QuestDefinition
                {
                    Entries =
                    [
                        new QuestEntry
                        {
                            AttributeType = "Quest_1",
                            Target = 3,
                            Reward = new QuestReward
                            {
                                Abilities = new Dictionary<string, AbilityDefinition>
                                {
                                    ["q0"] = new AbilityDefinition
                                    {
                                        Id = "q0",
                                        Action = new RuleNode { Type = "TActionPlayerPoisonApply" }
                                    }
                                }
                            }
                        }
                    ]
                }
            ]
        });

        // 3. 反例：纯伤害武器误勾选 Poison / Heal / Regen -> 必须精准报 3 条 HIDDEN_TAG_WITHOUT_MATCHING_EFFECT
        pkg.Cards.Add(new CustomCardDefinition
        {
            CustomId = "test-hidden-tag-audit:pure_damage_dirty_tags",
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Heroes = [HeroNames.Common],
            Tags = ["Weapon"],
            HiddenTags = ["Damage", "Poison", "Heal", "Regen"],
            TitleZh = "误勾标签纯伤短剑",
            DescZh = "仅造成伤害，不含剧毒/治疗/再生。",
            ActiveTooltipsZh = ["造成 {attr.DamageAmount} 点伤害"],
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["CooldownMax"] = 4000,
                ["DamageAmount"] = 20,
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode { Type = "TActionPlayerDamage" },
                }
            }
        });

        var (_, issues, _) = ModValidator.ValidateAndSort([pkg], Fx.Repo, Fx.CreateValidCardIdsCopy());
        var hiddenTagWarnings = issues
            .Where(i => string.Equals(i.Code, "HIDDEN_TAG_WITHOUT_MATCHING_EFFECT", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.DoesNotContain(hiddenTagWarnings, i => string.Equals(i.TargetId, "test-hidden-tag-audit:aura_regen_burn", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(hiddenTagWarnings, i => string.Equals(i.TargetId, "test-hidden-tag-audit:quest_poison_relic", StringComparison.OrdinalIgnoreCase));

        var dirtyCardWarnings = hiddenTagWarnings
            .Where(i => string.Equals(i.TargetId, "test-hidden-tag-audit:pure_damage_dirty_tags", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(3, dirtyCardWarnings.Count);
        Assert.Contains(dirtyCardWarnings, i => i.Message.Contains("Poison", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dirtyCardWarnings, i => i.Message.Contains("Heal", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dirtyCardWarnings, i => i.Message.Contains("Regen", StringComparison.OrdinalIgnoreCase));
    }
}
