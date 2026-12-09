using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Advisor;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 军师背包摘要（StashDigestBuilder）专项单测：
/// 验证 LKI 零噪音过滤（彻底剔除当铺/口香糖机等泛经济误报）、A 类打野/战斗防遗忘上场提醒（含 LKI 12 卡 + 仙女雕像 + 满层蕨叶蜘蛛 + PvP 专属 + Mod 卡）、
/// B 类每小时变值货币（Crypto 含附魔双倍上限 + 多件编号 + Hammer 买 10 工具 + Mod 变值币）、包裹/装配线/左侧为空时机控制与全库精度护栏。
/// </summary>
public sealed class AdvisorStashDigestTests
{
    private static RunState CreateRun(ERunState state = ERunState.Choice, uint day = 3, uint hour = 3)
    {
        var fx = SharedGameDataFixture.Shared;
        var pool = fx.CreateIsolatedCardPool();
        return new RunState
        {
            RunId = "advisor_stash_digest_unit_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Pygmalien,
            Day = day,
            Hour = hour,
            State = state,
        };
    }

    private static RunState.CardEntry AddItem(
        RunState run,
        GameDataRepository repo,
        CardTemplate tpl,
        ETier tier,
        EInventorySection section,
        int slot,
        string instanceId,
        EEnchantmentType? enchantment = null)
    {
        var coreTier = ShopEngine.ToCoreTier(tier);
        var core = new CardInstance(tpl, coreTier, enchantment?.ToString(), instanceId)
        {
            StartSlot = slot,
        };

        var entry = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.TryParse(tpl.Id, out var g) ? g : Guid.NewGuid(),
            CustomCardId = Guid.TryParse(tpl.Id, out _) ? null : tpl.Id,
            Type = ECardType.Item,
            Size = tpl.CardSize switch
            {
                CardSize.Large => ECardSize.Large,
                CardSize.Medium => ECardSize.Medium,
                _ => ECardSize.Small,
            },
            Tier = tier,
            Enchantment = enchantment,
            Section = section,
            Socket = (EContainerSocketId)Math.Clamp(slot, 0, 9),
            Owner = ECombatantId.Player,
            State = ECardState.Alive,
            CoreCard = core,
        };
        run.Cards[instanceId] = entry;
        return entry;
    }

    private static void AddPveMonsterChoice(RunState run, GameDataRepository repo, string instanceId = "sel_pve_monster")
    {
        var monsterEnc = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(c.CombatantType?.MonsterTemplateId));
        run.Cards[instanceId] = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(monsterEnc.Id),
            Type = ECardType.CombatEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            State = ECardState.Alive,
        };
        run.SelectionSet.Add(instanceId);
    }

    private static void AddPvpChoice(RunState run, string instanceId = "sel_pvp_enc")
    {
        run.Cards[instanceId] = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(ShopEngine.Hour6PvpCardId),
            Type = ECardType.PvpEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            State = ECardState.Alive,
        };
        run.SelectionSet.Add(instanceId);
    }

    [Fact]
    public void PawnShop_And_GumballMachine_WithHighSellPrice_ProduceZeroNoise()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var pawnTpl = repo.AllItems.First(c => string.Equals(c.InternalName, "Pawn Shop", StringComparison.OrdinalIgnoreCase));
        var gumballTpl = repo.AllItems.First(c => string.Equals(c.InternalName, "Gumball Machine", StringComparison.OrdinalIgnoreCase));

        var run = CreateRun(ERunState.Choice, day: 8, hour: 2);
        var pawn = AddItem(run, repo, pawnTpl, ETier.Diamond, EInventorySection.Stash, 0, "st_pawn");
        pawn.CoreCard!.PermanentAdd["SellPrice"] = 459;
        pawn.Attributes[ECardAttributeType.SellPrice] = 462;

        var gumball = AddItem(run, repo, gumballTpl, ETier.Gold, EInventorySection.Stash, 3, "st_gumball");
        gumball.CoreCard!.PermanentAdd["SellPrice"] = 6;
        gumball.Attributes[ECardAttributeType.SellPrice] = 8;

        var digest = StashDigestBuilder.Build(run, repo);
        Assert.Equal(2, digest.StashCount);
        Assert.Empty(digest.Hints);
        Assert.Empty(digest.DeployReminders);
        Assert.Empty(digest.CurrencyTrackers);
        Assert.Empty(digest.Items);
    }

    [Fact]
    public void DeployReminders_OnlyFireInMatchingPlanningPhase_AndSkipWhenAlreadyOnBoard()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var chocoTpl = repo.GetCard(StashDigestBuilder.EpicureanChocolateTemplateId)!;
        var fairyTpl = repo.GetCard(StashDigestBuilder.FairyStatueTemplateId)!;
        var knifeTpl = repo.GetCard(StashDigestBuilder.HuntingKnifeTemplateId)!;
        var kneeBraceTpl = repo.AllItems.First(c => string.Equals(c.InternalName, "Knee Brace", StringComparison.OrdinalIgnoreCase));
        var wantedPosterTpl = repo.AllItems.First(c => string.Equals(c.InternalName, "Wanted Poster", StringComparison.OrdinalIgnoreCase));

        var run = CreateRun(ERunState.Encounter, day: 3, hour: 2);
        AddItem(run, repo, chocoTpl, ETier.Bronze, EInventorySection.Stash, 0, "st_choco");
        AddItem(run, repo, fairyTpl, ETier.Silver, EInventorySection.Stash, 1, "st_fairy");
        AddItem(run, repo, knifeTpl, ETier.Bronze, EInventorySection.Stash, 2, "st_knife_1");
        AddItem(run, repo, knifeTpl, ETier.Bronze, EInventorySection.Stash, 3, "st_knife_2");
        AddItem(run, repo, kneeBraceTpl, ETier.Bronze, EInventorySection.Stash, 4, "st_knee");
        AddItem(run, repo, wantedPosterTpl, ETier.Bronze, EInventorySection.Stash, 5, "st_wanted");

        // 1. 商店/非备战态：零上场提醒
        var shopDigest = StashDigestBuilder.Build(run, repo);
        Assert.False(shopDigest.IsPvePlanning);
        Assert.False(shopDigest.IsPvpPlanning);
        Assert.Empty(shopDigest.DeployReminders);
        Assert.Empty(shopDigest.Hints);

        // 2. PvE 打野备战态：触发美食家巧克力、仙女雕像、猎刀（两把去重为 1 条），绝不触发 PvP 专属护膝/通缉令
        run.State = ERunState.Choice;
        AddPveMonsterChoice(run, repo);
        var pveDigest = StashDigestBuilder.Build(run, repo);
        Assert.True(pveDigest.IsPvePlanning);
        Assert.False(pveDigest.IsPvpPlanning);
        Assert.True(pveDigest.IsCombatPlanning);
        Assert.Equal(3, pveDigest.DeployReminders.Count);
        Assert.Contains(pveDigest.DeployReminders, r => r.TemplateId == StashDigestBuilder.EpicureanChocolateTemplateId && r.Prompt.EndsWith("不上场?"));
        Assert.Contains(pveDigest.DeployReminders, r => r.TemplateId == StashDigestBuilder.FairyStatueTemplateId && r.Prompt.EndsWith("不上场?"));
        Assert.Single(pveDigest.DeployReminders, r => r.TemplateId == StashDigestBuilder.HuntingKnifeTemplateId);
        Assert.DoesNotContain(pveDigest.DeployReminders, r => r.TemplateId == kneeBraceTpl.Id || r.TemplateId == wantedPosterTpl.Id);
        Assert.All(pveDigest.Hints, h =>
        {
            Assert.Equal("DeployReminder", h.Kind);
            Assert.Equal("Gold", h.Tone);
            Assert.False(h.IsValueBar);
            Assert.True(h.Highlight);
        });

        // 3. 把一把猎刀放到场上后，背包里剩余的猎刀副本不再重复提醒
        AddItem(run, repo, knifeTpl, ETier.Bronze, EInventorySection.Hand, 0, "hand_knife");
        var afterDeploy = StashDigestBuilder.Build(run, repo);
        Assert.DoesNotContain(afterDeploy.DeployReminders, r => r.TemplateId == StashDigestBuilder.HuntingKnifeTemplateId);
        Assert.Equal(2, afterDeploy.DeployReminders.Count);

        // 4. 切到 PvP 备战态：仅提示护膝/通缉令，不催促 PvE 打野卡
        run.SelectionSet.Clear();
        AddPvpChoice(run);
        var pvpDigest = StashDigestBuilder.Build(run, repo);
        Assert.False(pvpDigest.IsPvePlanning);
        Assert.True(pvpDigest.IsPvpPlanning);
        Assert.Equal(2, pvpDigest.DeployReminders.Count);
        Assert.All(pvpDigest.DeployReminders, r => Assert.Equal("PVP", r.CombatScope));
        Assert.Contains(pvpDigest.DeployReminders, r => r.TemplateId == kneeBraceTpl.Id);
        Assert.Contains(pvpDigest.DeployReminders, r => r.TemplateId == wantedPosterTpl.Id);

        // 5. 战后战利品选择（Loot）与战斗中（Combat）：全部清空上场提醒
        run.State = ERunState.Loot;
        Assert.Empty(StashDigestBuilder.Build(run, repo).DeployReminders);
        run.State = ERunState.Combat;
        Assert.Empty(StashDigestBuilder.Build(run, repo).DeployReminders);
    }

    [Fact]
    public void SpiderFern_MaxStackOnBoard_WarnsEvenWhenStashEmpty()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var fernTpl = repo.GetCard(StashDigestBuilder.SpiderFernTemplateId)!;

        var run = CreateRun(ERunState.Choice, day: 5, hour: 3);
        AddPveMonsterChoice(run, repo);
        var fern = AddItem(run, repo, fernTpl, ETier.Silver, EInventorySection.Hand, 0, "hand_fern");

        // Silver Custom_0 = 2；未满层（1 < 2）不提醒
        fern.Attributes[ECardAttributeType.Custom_3] = 1;
        var lowDigest = StashDigestBuilder.Build(run, repo);
        Assert.Equal(0, lowDigest.StashCount);
        Assert.Empty(lowDigest.DeployReminders);
        Assert.Empty(lowDigest.Hints);

        // 满层（2 >= 2）且背包为空时仍给出满层反提醒
        fern.Attributes[ECardAttributeType.Custom_3] = 2;
        var fullDigest = StashDigestBuilder.Build(run, repo);
        var rem = Assert.Single(fullDigest.DeployReminders);
        Assert.Equal("MaxStackOnBoard", rem.Kind);
        Assert.StartsWith("满层", rem.Prompt);
        Assert.EndsWith("上场?", rem.Prompt);

        var hint = Assert.Single(fullDigest.Hints);
        Assert.Equal("BoardWarning", hint.Kind);
        Assert.Equal("Gold", hint.Tone);
        Assert.Equal(rem.Prompt, hint.Text);
    }

    [Fact]
    public void Crypto_And_Hammer_TrackValues_WithEnchantDoubleMax_AndCircledOrdinals()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var cryptoTpl = repo.GetCard(StashDigestBuilder.CryptoTemplateId)!;
        var hammerTpl = repo.GetCard(StashDigestBuilder.HammerTemplateId)!;

        var run = CreateRun(ERunState.Encounter, day: 4, hour: 1);

        // 加密货币 1：青铜（上限 5），当前 3 金 -> 未满额
        var c1 = AddItem(run, repo, cryptoTpl, ETier.Bronze, EInventorySection.Stash, 0, "st_c1");
        c1.CoreCard!.PermanentAdd["SellPrice"] = 3;
        c1.Attributes[ECardAttributeType.SellPrice] = 3;

        // 加密货币 2：青铜 + Golden 附魔（上限 5*2=10），当前 10 金 -> 满额 MAX
        var c2 = AddItem(run, repo, cryptoTpl, ETier.Bronze, EInventorySection.Stash, 2, "st_c2", EEnchantmentType.Golden);
        c2.CoreCard!.PermanentAdd["SellPrice"] = 10;
        c2.Attributes[ECardAttributeType.SellPrice] = 10;

        // 锤子：Quest_2 = 10 / 10 -> 满额 MAX
        var h1 = AddItem(run, repo, hammerTpl, ETier.Gold, EInventorySection.Stash, 4, "st_h1");
        h1.CoreCard!.QuestProgress["Quest_2"] = 10;
        h1.Attributes[ECardAttributeType.Quest_2] = 10;

        var digest = StashDigestBuilder.Build(run, repo);
        Assert.Equal(3, digest.CurrencyTrackers.Count);

        var t1 = digest.CurrencyTrackers[0];
        Assert.Equal("Crypto", t1.Kind);
        Assert.EndsWith("①", t1.Label);
        Assert.Equal(3, t1.CurrentValue);
        Assert.Equal(5, t1.MaxValue);
        Assert.False(t1.IsMax);
        Assert.Equal("3 / 5", t1.DisplayValue);

        var t2 = digest.CurrencyTrackers[1];
        Assert.Equal("Crypto", t2.Kind);
        Assert.EndsWith("②", t2.Label);
        Assert.Equal(10, t2.CurrentValue);
        Assert.Equal(10, t2.MaxValue);
        Assert.True(t2.IsMax);
        Assert.Equal("10 / 10", t2.DisplayValue);

        var th = digest.CurrencyTrackers[2];
        Assert.Equal("Hammer", th.Kind);
        Assert.DoesNotContain("①", th.Label); // 仅 1 把锤子不加编号
        Assert.Equal(10, th.CurrentValue);
        Assert.Equal(10, th.MaxValue);
        Assert.True(th.IsMax);

        // 同步验证 Hints 中的进度条行元数据
        Assert.Equal(3, digest.Hints.Count);
        Assert.All(digest.Hints, row =>
        {
            Assert.Equal("ValueTracker", row.Kind);
            Assert.True(row.IsValueBar);
        });
        Assert.Equal("Tier", digest.Hints[0].Tone);
        Assert.Equal("Gold", digest.Hints[1].Tone);
        Assert.Contains("MAX", digest.Hints[1].Text);
        Assert.Equal("Gold", digest.Hints[2].Tone);
        Assert.Contains("MAX", digest.Hints[2].Text);
    }

    [Fact]
    public void LeftEmpty_AssemblyLine_And_DeliverablePackage_RespectExactTimingAndNoDuplicates()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var rewardsTpl = repo.GetCard(StashDigestBuilder.RewardsCardTemplateId)!;
        var hydraulicTpl = repo.GetCard(StashDigestBuilder.HydraulicPressTemplateId)!;
        var assemblyTpl = repo.GetCard(StashDigestBuilder.AssemblyLineTemplateId)!;
        var fodderTpl = repo.AllItems.First(c =>
            c.CardSize == CardSize.Small &&
            c.Id != rewardsTpl.Id &&
            c.Id != hydraulicTpl.Id &&
            c.Id != assemblyTpl.Id &&
            (c.Quests == null || c.Quests.Count == 0) &&
            !StashDigestBuilder.ClassifyDeployReminder(c.Id, c, out _, out _) &&
            !StashDigestBuilder.IsHourlyFluctuatingCurrencyTemplate(c, null, out _));

        // 找一张真实包裹卡及目标商人 ID
        CardTemplate? parcelTpl = null;
        string? merchantId = null;
        foreach (var item in repo.AllItems)
        {
            if (item.HiddenTags?.Any(t => string.Equals(t, "Package", StringComparison.OrdinalIgnoreCase)) != true)
                continue;
            if (item.Abilities == null) continue;
            foreach (var ab in item.Abilities.Values)
            {
                if (ab?.Prerequisites == null) continue;
                foreach (var p in ab.Prerequisites)
                {
                    foreach (var c1 in p.GetConditionList(GameDatabaseLoader.JsonOptions))
                    {
                        if (!string.Equals(c1.Type, "TRunConditionalCurrentEncounter", StringComparison.OrdinalIgnoreCase))
                            continue;
                        foreach (var c2 in c1.GetConditionList(GameDatabaseLoader.JsonOptions))
                        {
                            if (string.Equals(c2.Type, "TCardConditionalId", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(c2.Id) &&
                                Guid.TryParse(c2.Id, out _))
                            {
                                parcelTpl = item;
                                merchantId = c2.Id;
                                break;
                            }
                        }
                        if (merchantId != null) break;
                    }
                    if (merchantId != null) break;
                }
                if (merchantId != null) break;
            }
            if (merchantId != null) break;
        }
        Assert.NotNull(parcelTpl);
        Assert.NotNull(merchantId);

        var run = CreateRun(ERunState.Choice, day: 5, hour: 2);
        // 场上放回馈卡（槽位 0）+ 另一张卡（槽位 1）-> 回馈卡左侧为空
        AddItem(run, repo, rewardsTpl, ETier.Bronze, EInventorySection.Hand, 0, "hand_rewards");
        AddItem(run, repo, fodderTpl, ETier.Bronze, EInventorySection.Hand, 1, "hand_other");

        // 背包：槽位 0 液压机（左侧为空，且绝不能重复出 AssemblyLine 行）、槽位 3 垫子、槽位 4 装配线、槽位 8 包裹
        AddItem(run, repo, hydraulicTpl, ETier.Silver, EInventorySection.Stash, 0, "st_press");
        AddItem(run, repo, fodderTpl, ETier.Bronze, EInventorySection.Stash, 3, "st_fodder");
        AddItem(run, repo, assemblyTpl, ETier.Silver, EInventorySection.Stash, 4, "st_asm");
        AddItem(run, repo, parcelTpl!, ETier.Bronze, EInventorySection.Stash, 8, "st_parcel");

        // 1. 商店选项（无战斗、目标商人未出场）：Hints 只有 2 条 LeftEmpty（回馈卡 + 液压机），无装配线、无包裹
        var shopDigest = StashDigestBuilder.Build(run, repo);
        Assert.Equal(2, shopDigest.Hints.Count);
        Assert.All(shopDigest.Hints, h =>
        {
            Assert.Equal("LeftEmpty", h.Kind);
            Assert.Equal("Warm", h.Tone);
            Assert.EndsWith("左侧为空", h.Text);
        });

        // 2. 目标商人出现 -> Hints 顶部出现 1 条 Delivery「包裹可交付」
        run.Cards["sel_merchant"] = new RunState.CardEntry
        {
            InstanceId = "sel_merchant",
            TemplateId = Guid.Parse(merchantId!),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            State = ECardState.Alive,
        };
        run.SelectionSet.Add("sel_merchant");
        var merchantDigest = StashDigestBuilder.Build(run, repo);
        Assert.Equal("Delivery", merchantDigest.Hints[0].Kind);
        Assert.Equal("包裹可交付", merchantDigest.Hints[0].Text);
        Assert.True(merchantDigest.Hints[0].Highlight);

        // 3. 切到打野备战态 -> 装配线出现且仅 1 条（液压机绝不重复产出装配线行）
        run.SelectionSet.Clear();
        AddPveMonsterChoice(run, repo);
        var pveDigest = StashDigestBuilder.Build(run, repo);
        var asmHint = Assert.Single(pveDigest.Hints, h => h.Kind == "AssemblyLine");
        Assert.Equal("st_asm", asmHint.InstanceId);
        Assert.StartsWith("装配线正在拆解: ", asmHint.Text);
        Assert.DoesNotContain(pveDigest.Hints, h => h.Kind == "AssemblyLine" && h.InstanceId == "st_press");
    }

    [Fact]
    public void DataDrivenRules_AutoDetectCustomMod_DeployAndHourlyFluctuatingCurrencyCards()
    {
        var repo = SharedGameDataFixture.Shared.Repo;

        // 构造社区 Mod 自定义打野产战利品卡（非 LKI 硬编码 GUID）
        var modPveJson = """
        {
          "Id": "mod_custom_pve_loot_charm",
          "Type": "Item",
          "Size": "Small",
          "InternalName": "Mod Lucky Talisman",
          "Localization": { "Title": { "Key": "mod_talisman_title", "Text": "星界护符" } },
          "Tiers": { "Bronze": { "Attributes": { "SellPrice": 2 }, "AbilityIds": ["0"] } },
          "Abilities": {
            "0": {
              "Id": "0",
              "ActiveIn": "HandOnly",
              "Trigger": { "$type": "TTriggerOnFightEnded", "CombatType": "PVE", "CombatOutcome": "Win" },
              "Action": { "$type": "TActionGameSpawnCards" }
            }
          }
        }
        """;

        // 构造社区 Mod 自定义每小时波动变值货币卡（TRangeValue 0..15）
        var modCoinJson = """
        {
          "Id": "mod_hourly_fluctuating_coin",
          "Type": "Item",
          "Size": "Small",
          "InternalName": "Mod Ether Coin",
          "Localization": { "Title": { "Key": "mod_coin_title", "Text": "以太币" } },
          "Tiers": { "Bronze": { "Attributes": { "SellPrice": 0 }, "AbilityIds": ["0"] } },
          "Abilities": {
            "0": {
              "Id": "0",
              "ActiveIn": "HandAndStash",
              "Trigger": { "$type": "TTriggerOnHourStarted" },
              "Action": {
                "$type": "TActionCardModifyAttribute",
                "AttributeType": "SellPrice",
                "Operation": "Add",
                "Value": { "$type": "TRangeValue", "MinValue": 0.0, "MaxValue": 15.0 }
              }
            }
          }
        }
        """;

        var modPveTpl = JsonSerializer.Deserialize<CardTemplate>(modPveJson, GameDatabaseLoader.JsonOptions)!;
        var modCoinTpl = JsonSerializer.Deserialize<CardTemplate>(modCoinJson, GameDatabaseLoader.JsonOptions)!;

        var run = CreateRun(ERunState.Choice, day: 4, hour: 3);
        AddPveMonsterChoice(run, repo);
        AddItem(run, repo, modPveTpl, ETier.Bronze, EInventorySection.Stash, 0, "st_mod_pve");
        var coin = AddItem(run, repo, modCoinTpl, ETier.Bronze, EInventorySection.Stash, 1, "st_mod_coin");
        coin.CoreCard!.PermanentAdd["SellPrice"] = 11;
        coin.Attributes[ECardAttributeType.SellPrice] = 11;

        var digest = StashDigestBuilder.Build(run, repo);
        var rem = Assert.Single(digest.DeployReminders, r => r.InstanceId == "st_mod_pve");
        Assert.Equal("PVE", rem.CombatScope);
        Assert.EndsWith("不上场?", rem.Prompt);

        var curr = Assert.Single(digest.CurrencyTrackers, c => c.InstanceId == "st_mod_coin");
        Assert.Equal("DynamicCurrency", curr.Kind);
        Assert.Equal(11, curr.CurrentValue);
        Assert.Equal(15, curr.MaxValue);
        Assert.False(curr.IsMax);
        Assert.Equal("11 / 15", curr.DisplayValue);
    }

    [Fact]
    public void FullCatalogPrecisionGuard_AllVanillaItemsMatchExpectedExactSets()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var pveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pvpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hourlyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in repo.AllItems)
        {
            if (string.IsNullOrWhiteSpace(item.InternalName) ||
                item.InternalName.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (StashDigestBuilder.ClassifyDeployReminder(item.Id, item, out var scope, out _))
            {
                if (scope == StashDigestBuilder.DeployReminderScope.PvePlanning)
                    pveNames.Add(item.InternalName);
                else if (scope == StashDigestBuilder.DeployReminderScope.PvpOnly)
                    pvpNames.Add(item.InternalName);
            }

            if (StashDigestBuilder.IsHourlyFluctuatingCurrencyTemplate(item, null, out _))
            {
                hourlyNames.Add(item.InternalName);
            }
        }

        // LKI 12 卡 + 仙女雕像 + 曲奇 + 彩绘玻璃窗 + 狼筅 全部精确命中
        string[] expectedPve =
        {
            "Hunting Knife", "Boomerang", "Concealed Dagger", "Silver Stake",
            "Candy Mail", "Super Syrup", "Epicurean Chocolate", "Memory Card",
            "Crystal Bonsai", "Briefcase", "Dragon Tooth", "Hatchet",
            "Fairy Statue", "Cookies", "Stained Glass Window", "Langxian"
        };
        foreach (string name in expectedPve)
            Assert.Contains(name, pveNames);

        // 绝不误报临时变形/战败自毁/普通经济卡
        Assert.DoesNotContain("Hologram Projector", pveNames);
        Assert.DoesNotContain("Elixir of Immortality", pveNames);
        Assert.DoesNotContain("Pawn Shop", pveNames);
        Assert.DoesNotContain("Gumball Machine", pveNames);
        Assert.InRange(pveNames.Count, expectedPve.Length, expectedPve.Length + 4);

        // PvP 专属精确命中
        Assert.Contains("Wanted Poster", pvpNames);
        Assert.Contains("Knee Brace", pvpNames);

        // 每小时波动变值货币仅命中 Crypto，绝不误报当铺/口香糖机
        Assert.Contains("Crypto", hourlyNames);
        Assert.DoesNotContain("Pawn Shop", hourlyNames);
        Assert.DoesNotContain("Gumball Machine", hourlyNames);
        Assert.Single(hourlyNames);
    }

    [Fact]
    public void JsonWireContract_SerializesCamelCaseFields_MatchingFrontendFrozenSpec()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        var chocoTpl = repo.GetCard(StashDigestBuilder.EpicureanChocolateTemplateId)!;
        var cryptoTpl = repo.GetCard(StashDigestBuilder.CryptoTemplateId)!;

        var run = CreateRun(ERunState.Choice, day: 3, hour: 3);
        AddPveMonsterChoice(run, repo);
        AddItem(run, repo, chocoTpl, ETier.Bronze, EInventorySection.Stash, 0, "st_choco");
        var crypto = AddItem(run, repo, cryptoTpl, ETier.Silver, EInventorySection.Stash, 1, "st_crypto");
        crypto.CoreCard!.PermanentAdd["SellPrice"] = 10;
        crypto.Attributes[ECardAttributeType.SellPrice] = 10;

        var digest = StashDigestBuilder.Build(run, repo);
        string json = JsonSerializer.Serialize(digest, AdvisorEndpoints.AdvisorJsonOpts);
        var obj = JsonNode.Parse(json)!.AsObject();

        Assert.Equal(2, obj["stashCount"]!.GetValue<int>());
        Assert.True(obj["isPvePlanning"]!.GetValue<bool>());
        Assert.False(obj["isPvpPlanning"]!.GetValue<bool>());
        Assert.True(obj["isCombatPlanning"]!.GetValue<bool>());

        var hints = obj["hints"]!.AsArray();
        Assert.Equal(2, hints.Count);
        Assert.Equal("DeployReminder", hints[0]!["kind"]!.GetValue<string>());
        Assert.Equal("Gold", hints[0]!["tone"]!.GetValue<string>());
        Assert.False(hints[0]!["isValueBar"]!.GetValue<bool>());
        Assert.EndsWith("不上场?", hints[0]!["text"]!.GetValue<string>());

        Assert.Equal("ValueTracker", hints[1]!["kind"]!.GetValue<string>());
        Assert.Equal("Gold", hints[1]!["tone"]!.GetValue<string>());
        Assert.True(hints[1]!["isValueBar"]!.GetValue<bool>());
        Assert.Equal(10, hints[1]!["currentValue"]!.GetValue<int>());
        Assert.Equal(10, hints[1]!["maxValue"]!.GetValue<int>());
        Assert.True(hints[1]!["isMax"]!.GetValue<bool>());
        Assert.Equal("10 / 10", hints[1]!["valueText"]!.GetValue<string>());

        var reminders = obj["deployReminders"]!.AsArray();
        Assert.Single(reminders);
        Assert.Equal("BenchPve", reminders[0]!["kind"]!.GetValue<string>());
        Assert.Equal("PVE", reminders[0]!["combatScope"]!.GetValue<string>());
        Assert.True(reminders[0]!["activeNow"]!.GetValue<bool>());

        var trackers = obj["currencyTrackers"]!.AsArray();
        Assert.Single(trackers);
        Assert.Equal("Crypto", trackers[0]!["kind"]!.GetValue<string>());
        Assert.Equal("10 / 10", trackers[0]!["displayValue"]!.GetValue<string>());
        Assert.True(trackers[0]!["isMax"]!.GetValue<bool>());
    }
}
