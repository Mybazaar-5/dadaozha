using System.Buffers.Binary;
using System.Reflection;
using System.Text.RegularExpressions;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 海克斯全库重做专项回归测试：
/// 覆盖 93 枚目录口径与 0 ms/ICD/单卡红线、全部 93 枚 256x256 PNG 图标存在性与 1:1 映射、
/// 全局阵营级 int[2] 冷却（无单卡 ICD 字典）、全部 9 处漏接 Hook 修复、
/// #69 炼金永续 / #77 迷你幻镜复刻 / #58 挥金如土重做、以及全部 18 枚新海克斯（含棱镜折射防死循环）。
/// </summary>
[Xunit.Collection("GlobalStaticState")]
public sealed class HextechOverhaulRegressionTests
{
    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static string ResolveHextechIconsDir()
    {
        string dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "dist", "data", "hextech_icons"));
        Assert.True(Directory.Exists(dir), $"hextech_icons directory not found at {dir}");
        return dir;
    }

    private static CardTemplate FindCardByPredicate(Func<CardTemplate, bool> predicate, string label)
    {
        var found = Fx.Repo.AllItems.FirstOrDefault(predicate);
        Assert.True(found != null, $"Could not find card template for {label}");
        return found!;
    }

    private static CardInstance MakeCard(CardTemplate tpl, string instanceId, CardTier tier = CardTier.Silver, string? enchant = null)
    {
        return new CardInstance(tpl, tier, enchant, instanceId);
    }

    private static CombatModifiers MakeMods(IEnumerable<string>? p1Hex = null, IEnumerable<string>? p2Hex = null)
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        return CombatModifiers.FromRulesAndDay(
            rules,
            day: 7,
            isBossRush: false,
            isPve: false,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            endlessGhostSourceDay: null,
            customMutators: null,
            activeHextechIds: p1Hex?.ToList(),
            p2HextechIds: p2Hex?.ToList());
    }

    [Fact]
    public void CatalogHygiene_ZeroMsIcdSingleCard_ExplicitPriority_AndAll93Icons256Png()
    {
        var all = HextechAugmentCatalog.All;
        Assert.Equal(93, all.Count);
        Assert.Equal(32, all.Count(a => a.Tier == HextechTier.Silver));
        Assert.Equal(31, all.Count(a => a.Tier == HextechTier.Gold));
        Assert.Equal(30, all.Count(a => a.Tier == HextechTier.Prismatic));
        Assert.Equal(61, all.Count(a => a.IsOpponentCombatEligible));

        // 废弃海克斯已移除
        Assert.Null(HextechAugmentCatalog.TryGet("hex_g_bounty_contract"));
        Assert.Null(HextechAugmentCatalog.TryGet("hex_g_compound_interest"));

        // 全部 18 枚新海克斯 + 3 枚重做海克斯存在
        string[] expectedIds =
        {
            "hex_s_lone_blade", "hex_s_tidal_tempo", "hex_s_horizon_watch", "hex_s_kindling_flint", "hex_s_field_bandage",
            "hex_g_crows_watch", "hex_g_vinyl_cadence", "hex_g_astral_compass", "hex_g_gilded_terrace", "hex_g_blackpowder_fuse",
            "hex_p_permafrost_echo", "hex_p_district_resonance", "hex_p_obsidian_forging", "hex_p_phantom_flagship",
            "hex_p_reapers_edge", "hex_p_prism_refraction", "hex_p_reverse_hourglass", "hex_p_sky_forge",
            "hex_p_infinite_wealth", "hex_p_eternal_flask", "hex_p_mirror_cloner",
        };
        foreach (string id in expectedIds)
            Assert.NotNull(HextechAugmentCatalog.TryGet(id));

        // 口径红线：全库 0 处 ms、0 处 ICD、0 处 单卡，且无 Immediate 优先级
        var msRegex = new Regex(@"(?<![A-Za-z])ms(?![A-Za-z])", RegexOptions.IgnoreCase);
        var icdRegex = new Regex(@"(?<![A-Za-z])ICD(?![A-Za-z])", RegexOptions.IgnoreCase);
        foreach (var aug in all)
        {
            Assert.False(msRegex.IsMatch(aug.DescZh), $"DescZh contains 'ms': {aug.Id} -> {aug.DescZh}");
            Assert.False(icdRegex.IsMatch(aug.DescZh), $"DescZh contains 'ICD': {aug.Id} -> {aug.DescZh}");
            Assert.DoesNotContain("单卡", aug.DescZh);
            Assert.False(msRegex.IsMatch(aug.NameZh), $"NameZh contains 'ms': {aug.Id} -> {aug.NameZh}");
            Assert.NotEqual("Immediate", aug.TriggerPriority.ToString());
            Assert.Equal(HextechAugmentCatalog.ComputeVirtualGuidString(aug.Id), aug.BaseVisualTemplateId);
        }

        // 全部 93 枚海克斯图标文件存在、1:1 映射、合法 256x256 PNG
        string iconsDir = ResolveHextechIconsDir();
        var pngFiles = Directory.GetFiles(iconsDir, "*.png")
            .Select(p => Path.GetFileNameWithoutExtension(p)!)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var catalogIds = all.Select(a => a.Id)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.Equal(catalogIds, pngFiles);

        byte[] pngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        foreach (var aug in all)
        {
            string path = Path.Combine(iconsDir, $"{aug.Id}.png");
            Assert.True(File.Exists(path), $"Missing icon file: {path}");
            byte[] header = new byte[24];
            using (var fs = File.OpenRead(path))
            {
                int read = fs.Read(header, 0, header.Length);
                Assert.Equal(24, read);
            }
            for (int i = 0; i < pngSig.Length; i++)
                Assert.Equal(pngSig[i], header[i]);
            int width = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4));
            int height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4));
            Assert.Equal(256, width);
            Assert.Equal(256, height);
        }
    }

    [Fact]
    public void GlobalIcdOnly_NoPerCardIcdDictionariesRemain_AndVenomCoatSharesFactionCooldown()
    {
        // 反射审计：HextechCombatRuntime 不允许残留任何单卡 ICD Dictionary<string, int>
        var fields = typeof(HextechCombatRuntime).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        foreach (var f in fields)
        {
            if (f.Name.Contains("NextMs", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(typeof(int[]), f.FieldType);
            }
        }
        Assert.DoesNotContain(fields, f =>
            f.FieldType == typeof(Dictionary<string, int>) &&
            (f.Name.Contains("venom", StringComparison.OrdinalIgnoreCase)
             || f.Name.Contains("precision", StringComparison.OrdinalIgnoreCase)
             || f.Name.Contains("overflow", StringComparison.OrdinalIgnoreCase)));

        // 行为验证：毒液涂层在 0.25s 阵营级全局冷却内，两把不同武器共享同一冷却窗口
        var wTpl = FindCardByPredicate(c => c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small", "Small Weapon");
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
        var w1 = MakeCard(wTpl, "w1");
        var w2 = MakeCard(wTpl, "w2");
        w1.ModifyAttribute("DamageAmount", "Set", 40, DurationTarget.Permanent);
        w2.ModifyAttribute("DamageAmount", "Set", 40, DurationTarget.Permanent);
        p1.Hand.TryPlaceOrShift(w1, 0);
        p1.Hand.TryPlaceOrShift(w2, 1);

        var mods = MakeMods(p1Hex: new[] { "hex_s_venom_coat" });
        var rt = HextechCombatRuntime.Create(p1, p2, mods)!;
        var rng = new Random(1);

        rt.OnCardCritted(p1, w1, timeMs: 1000);
        int poisonAfterFirst = p2.Poison;
        Assert.True(poisonAfterFirst > 0, "First weapon crit should apply Venom Coat poison");

        // 200ms 后由第二把武器暴击：应受阵营级 0.5s 全局冷却拦截
        rt.OnCardCritted(p1, w2, timeMs: 1200);
        Assert.Equal(poisonAfterFirst, p2.Poison);

        // 0.5s 后再次暴击：应正常再次上毒
        rt.OnCardCritted(p1, w2, timeMs: 1500);
        Assert.True(p2.Poison > poisonAfterFirst, "After 0.5s global ICD, second weapon crit should apply poison");
    }

    [Fact]
    public void MissingHooksFix_EmberKeeper_ThornPlate_SlowDrain_ChainResonance_FinalBullet_FirstStrike_Sandstorm()
    {
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var wTpl = FindCardByPredicate(c => c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small", "Small Weapon");
        var c1 = MakeCard(wTpl, "c1");
        var c2 = MakeCard(wTpl, "c2");
        c1.ModifyAttribute("CooldownMax", "Set", 4000, DurationTarget.Permanent);
        c2.ModifyAttribute("CooldownMax", "Set", 4000, DurationTarget.Permanent);
        c2.CooldownProgressMs = 0;
        p1.Hand.TryPlaceOrShift(c1, 0);
        p1.Hand.TryPlaceOrShift(c2, 1);

        // #15 余烬不熄 AdjustBurnDecay（对手灼烧衰减减少 30%）
        {
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_s_ember_keeper" }))!;
            Assert.Equal(7, rt.AdjustBurnDecay(p2, 10));
            Assert.Equal(10, rt.AdjustBurnDecay(p1, 10));
        }

        // #17 荆棘甲胄 OnShieldBroken（返还本帧累计护盾吸收量的 25%）
        {
            p2.CurrentHealth = 2000;
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_s_thorn_plate" }))!;
            rt.OnShieldBroken(p1, absorbedDamage: 100, timeMs: 1000);
            Assert.Equal(1975, p2.CurrentHealth);
        }

        // #42 泥沼汲取 OnCardTriggered（敌方被减速物品触发时己方随机未满充能物品 +0.5s）
        {
            c1.CooldownProgressMs = 0;
            c2.CooldownProgressMs = 0;
            var enemyCard = MakeCard(wTpl, "ec1");
            enemyCard.SlowMs = 1000;
            p2.Hand.Cards.Clear();
            p2.Hand.TryPlaceOrShift(enemyCard, 0);
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_g_slow_drain" }))!;
            rt.OnCardTriggered(p2, enemyCard, timeMs: 1000, new Random(1));
            Assert.True(c1.CooldownProgressMs + c2.CooldownProgressMs >= 500, "Slow Drain should charge own item by 500ms");
        }

        // #65 链式共振 OnCardTriggered（己方物品每累计触发 5 次，为剩余冷却最长物品充能 1.5s，0.5s 全局冷却）
        {
            c1.CooldownProgressMs = 2000;
            c2.CooldownProgressMs = 0;
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_p_chain_resonance" }))!;
            var rng = new Random(1);
            for (int i = 0; i < 5; i++)
                rt.OnCardTriggered(p1, c1, timeMs: 1000 + i * 600, rng);
            Assert.True(c2.CooldownProgressMs >= 1500, $"Expected longest-CD card charged >= 1500ms after 5 triggers, got {c2.CooldownProgressMs}");
        }

        // #45 末发必暴 IsFinalBulletActive + 下次装弹 +1
        {
            var ammoCard = MakeCard(wTpl, "ammo1");
            ammoCard.ModifyAttribute("AmmoMax", "Set", 2, DurationTarget.Permanent);
            ammoCard.ModifyAttribute("Ammo", "Set", 1, DurationTarget.Permanent);
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_g_final_bullet" }))!;
            Assert.True(rt.IsFinalBulletActive(p1, ammoCard));
            rt.MarkFinalBulletReloadBonus(ammoCard);
            Assert.Equal(1, rt.ConsumeFinalBulletReloadBonus(ammoCard));
            Assert.Equal(0, rt.ConsumeFinalBulletReloadBonus(ammoCard));
        }

        // #53 先手回响 TryConsumeFirstStrikeEcho（每场仅首次触发返回 true）
        {
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_g_first_strike_echo" }))!;
            Assert.True(rt.TryConsumeFirstStrikeEcho(p1));
            Assert.False(rt.TryConsumeFirstStrikeEcho(p1));
            Assert.False(rt.TryConsumeFirstStrikeEcho(p2));
        }

        // #73 沙暴主宰 HasSandstormBoost & AdjustSandstormDamage（沙暴伤害减半）
        {
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_p_sandstorm_lord" }))!;
            Assert.False(rt.HasSandstormBoost(p1, sandstormActive: false));
            Assert.True(rt.HasSandstormBoost(p1, sandstormActive: true));
            Assert.Equal(50, rt.AdjustSandstormDamage(p1, 100));
            Assert.Equal(100, rt.AdjustSandstormDamage(p2, 100));
        }
    }

    [Fact]
    public void Reworked_EternalFlask_MirrorClonerTiny_AndLavishSpender_WorkAsSpecified()
    {
        // 1. #69 彩·炼金永续：弹药/药水/消耗品触发 -> 自身本场伤害/灼烧/剧毒 +50%，加算上限 10 次，0.5s 全局冷却
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var ammoTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Small" && c.Tags.Contains("Weapon"), "Ammo Weapon");
        var flaskCard = MakeCard(ammoTpl, "flask1");
        flaskCard.ModifyAttribute("AmmoMax", "Set", 5, DurationTarget.Permanent);
        flaskCard.ModifyAttribute("Ammo", "Set", 5, DurationTarget.Permanent);
        flaskCard.ModifyAttribute("DamageAmount", "Set", 100, DurationTarget.Permanent);
        flaskCard.ModifyAttribute("BurnApplyAmount", "Set", 20, DurationTarget.Permanent);
        flaskCard.ModifyAttribute("PoisonApplyAmount", "Set", 10, DurationTarget.Permanent);
        p1.Hand.TryPlaceOrShift(flaskCard, 0);

        var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_p_eternal_flask" }))!;
        var rng = new Random(7);
        rt.OnCardTriggered(p1, flaskCard, timeMs: 1000, rng);
        Assert.Equal(150, (int)Math.Round(flaskCard.GetAttribute("DamageAmount")));
        Assert.Equal(30, (int)Math.Round(flaskCard.GetAttribute("BurnApplyAmount")));
        Assert.Equal(15, (int)Math.Round(flaskCard.GetAttribute("PoisonApplyAmount")));

        // 200ms 内再次触发应被 0.5s 全局冷却拦截
        rt.OnCardTriggered(p1, flaskCard, timeMs: 1200, rng);
        Assert.Equal(150, (int)Math.Round(flaskCard.GetAttribute("DamageAmount")));

        // 连续触发超过 10 次后应封顶于 10 次 (+500%，即 100 -> 600)
        for (int i = 1; i <= 15; i++)
            rt.OnCardTriggered(p1, flaskCard, timeMs: 1000 + i * 600, rng);
        Assert.Equal(600, (int)Math.Round(flaskCard.GetAttribute("DamageAmount")));
        Assert.Equal(120, (int)Math.Round(flaskCard.GetAttribute("BurnApplyAmount")));
        Assert.Equal(60, (int)Math.Round(flaskCard.GetAttribute("PoisonApplyAmount")));

        // 2. #77 彩·幻镜复刻：按附加迷你后尺寸从左向右找第 1 件放得下的物品，完整复制永久成长/减CD/附魔，仅加 Tiny 属性不加标签
        var largeTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Large", "Large Item");
        var medTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Medium", "Medium Item");
        var smallTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Small", "Small Item");

        // 场景：空位仅有 1 格（手牌 9/10），最左 Large 迷你后仍需 2 格放不下，跳过 Large 复刻次左 Medium（迷你后 1 格）
        var mirrorPlayer = new PlayerState("mp", "MP", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var largeCard = MakeCard(largeTpl, "lg");
        var medCard = MakeCard(medTpl, "md", enchant: "Fiery");
        medCard.ModifyAttribute("DamageAmount", "Set", 321, DurationTarget.Permanent);
        medCard.ModifyAttribute("CooldownMax", "Set", 2200, DurationTarget.Permanent);
        medCard.PermanentExtraEnchantments.Add("Obsidian");
        var fill1 = MakeCard(largeTpl, "f1");
        var fill2 = MakeCard(smallTpl, "f2");
        mirrorPlayer.Hand.TryPlaceOrShift(largeCard, 0); // 0,1,2
        mirrorPlayer.Hand.TryPlaceOrShift(medCard, 3);   // 3,4
        mirrorPlayer.Hand.TryPlaceOrShift(fill1, 5);     // 5,6,7
        mirrorPlayer.Hand.TryPlaceOrShift(fill2, 8);     // 8 -> 共 9/10，仅剩槽位 9 (1格)

        var phantom = HextechCombatEngine.TrySpawnMirrorClonerPhantom(mirrorPlayer, new HashSet<string> { "hex_p_mirror_cloner" });
        Assert.NotNull(phantom);
        Assert.Equal(medTpl.Id, phantom!.Template.Id);
        Assert.Equal(1, (int)Math.Round(phantom.GetAttribute("Tiny")));
        Assert.Equal(1, phantom.SlotWidth);
        Assert.Equal(321, (int)Math.Round(phantom.GetAttribute("DamageAmount")));
        Assert.Equal(2200, (int)Math.Round(phantom.GetAttribute("CooldownMax")));
        Assert.Equal("Fiery", phantom.Enchantment);
        Assert.Contains("Obsidian", phantom.PermanentExtraEnchantments);
        Assert.DoesNotContain("Tiny", phantom.ExtraTags);
        Assert.Contains(phantom, mirrorPlayer.Hand.Cards);

        // 场景 2b：当最左侧被复刻的是原模板 Small 物品时，绝不写入 Tiny 属性，避免客户端误开 _ISTINY_ON 拉伸卡面
        var smallMirrorPlayer = new PlayerState("mp_s", "MPS", HeroNames.Vanessa, initialHealthMax: 2000, unlockedHandSlots: 10);
        var smCard = MakeCard(smallTpl, "sm_orig");
        smallMirrorPlayer.Hand.TryPlaceOrShift(smCard, 0);
        var smPhantom = HextechCombatEngine.TrySpawnMirrorClonerPhantom(smallMirrorPlayer, new HashSet<string> { "hex_p_mirror_cloner" });
        Assert.NotNull(smPhantom);
        Assert.Equal(smallTpl.Id, smPhantom!.Template.Id);
        Assert.False(smPhantom.IsTiny);
        Assert.Equal(0, (int)Math.Round(smPhantom.GetAttribute("Tiny")));
        Assert.Equal(1, smPhantom.SlotWidth);

        // 3. #58 彩·挥金如土：商店消费满 10 金币永久强化手牌随机物品 (+5)
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var run = new RunState
        {
            RunId = "lavish_test",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules.CloneNormalized(),
            RngSeed = 4242,
        };
        var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, new PvpGhostPool());
        engine.StartRun();
        run.ActiveHextechIds.Add("hex_p_infinite_wealth");

        var handItem = run.Cards.Values.FirstOrDefault(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand && c.Type == ECardType.Item);
        if (handItem == null)
        {
            var realCore = new CardInstance(ammoTpl, CardTier.Bronze, null, "test_lavish_item");
            handItem = new RunState.CardEntry
            {
                InstanceId = "test_lavish_item",
                TemplateId = Guid.Parse(ammoTpl.Id),
                Owner = ECombatantId.Player,
                Type = ECardType.Item,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_0,
                Size = ECardSize.Small,
                Tier = ETier.Bronze,
                CoreCard = realCore,
            };
            run.SyncEntryFromCoreCardAndDiff(handItem, Fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
            run.Cards[handItem.InstanceId] = handItem;
        }
        int beforeSum = handItem.Attributes.GetValueOrDefault(ECardAttributeType.DamageAmount)
            + handItem.Attributes.GetValueOrDefault(ECardAttributeType.ShieldApplyAmount)
            + handItem.Attributes.GetValueOrDefault(ECardAttributeType.BurnApplyAmount)
            + handItem.Attributes.GetValueOrDefault(ECardAttributeType.PoisonApplyAmount);

        var onSpend = typeof(RunEngine).GetMethod("ApplyLavishSpenderOnShopSpend", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onSpend);
        var events = new List<IGameSimEvent>();
        var dirty = new HashSet<string>();
        onSpend!.Invoke(engine, new object[] { 10, events, dirty });

        int afterSum = handItem.Attributes.GetValueOrDefault(ECardAttributeType.DamageAmount)
            + handItem.Attributes.GetValueOrDefault(ECardAttributeType.ShieldApplyAmount)
            + handItem.Attributes.GetValueOrDefault(ECardAttributeType.BurnApplyAmount)
            + handItem.Attributes.GetValueOrDefault(ECardAttributeType.PoisonApplyAmount);
        Assert.True(afterSum >= beforeSum + 5, $"Expected Lavish Spender to permanently grant +5 base combat attr (before={beforeSum}, after={afterSum})");
    }

    [Fact]
    public void WarForged_HighDifficultyMonsterPredicate_CoversHour3RightmostAndGoldPlusAndBoss()
    {
        var rules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.HextechAugments };
        var run = new RunState
        {
            RunId = "war_forged_test",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules.CloneNormalized(),
            RngSeed = 5150,
        };
        var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, new PvpGhostPool());
        engine.StartRun();

        var pred = typeof(RunEngine).GetMethod("IsWarForgedHighDifficultyMonster", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(pred);

        // 1. Hour 3 最右高难槽标记为 true 时应命中
        run.LastSelectedMonsterWasHighDifficulty = true;
        Assert.True((bool)pred!.Invoke(engine, new object?[] { null, false })!);

        // 2. BossRush 模式应命中
        run.LastSelectedMonsterWasHighDifficulty = false;
        Assert.True((bool)pred.Invoke(engine, new object?[] { null, true })!);

        // 3. 普通非高难非 Boss 传 null 应返回 false
        Assert.False((bool)pred.Invoke(engine, new object?[] { null, false })!);
    }

    [Fact]
    public void All18NewAugments_CombatSmoke_AndPrismRefractionMirrorNoInfiniteLoop()
    {
        var weaponTpl = FindCardByPredicate(c => c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small", "Small Weapon");
        var shieldTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Small" && c.Tiers.Values.Any(t => t.Attributes != null && t.Attributes.ContainsKey("ShieldApplyAmount")), "Small Shield");
        var burnTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Small" && c.Tiers.Values.Any(t => t.Attributes != null && t.Attributes.ContainsKey("BurnApplyAmount")), "Small Burn");
        var poisonTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Small" && c.Tiers.Values.Any(t => t.Attributes != null && t.Attributes.ContainsKey("PoisonApplyAmount")), "Small Poison");

        // 1. 棱镜折射镜像对局（双方同时持有 hex_p_prism_refraction + 灼烧/剧毒/武器），必须在有限步内干净结束且无栈溢出
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1200, unlockedHandSlots: 10);
            var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1200, unlockedHandSlots: 10);
            p1.Hand.TryPlaceOrShift(MakeCard(burnTpl, "p1_b"), 0);
            p1.Hand.TryPlaceOrShift(MakeCard(poisonTpl, "p1_p"), 1);
            p1.Hand.TryPlaceOrShift(MakeCard(weaponTpl, "p1_w"), 2);
            p2.Hand.TryPlaceOrShift(MakeCard(burnTpl, "p2_b"), 0);
            p2.Hand.TryPlaceOrShift(MakeCard(poisonTpl, "p2_p"), 1);
            p2.Hand.TryPlaceOrShift(MakeCard(weaponTpl, "p2_w"), 2);

            var mods = MakeMods(
                p1Hex: new[] { "hex_p_prism_refraction" },
                p2Hex: new[] { "hex_p_prism_refraction" });

            var res = CombatSimulator.Simulate(Fx.Repo, p1, p2, seed: 2026, combatType: "PVP", recordTimeline: false, recordEvents: false, syncPermanentChanges: false, modifiers: mods);
            Assert.True(res.DurationMs > 0 && res.DurationMs <= 180_000, $"Prism refraction mirror finished cleanly in {res.DurationMs}ms");
        }

        // 2. 棱镜折射防二次折射单元测试：对 P1 施加灼烧时折射给 P2，且不反向再折射给 P1
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var mods = MakeMods(
                p1Hex: new[] { "hex_p_prism_refraction" },
                p2Hex: new[] { "hex_p_prism_refraction" });
            var rt = HextechCombatRuntime.Create(p1, p2, mods)!;
            rt.OnAfterDotApplied(p1, isBurn: true, appliedAmount: 40, timeMs: 1000);
            Assert.Equal(20, p2.Burn);
            Assert.Equal(0, p1.Burn);
        }

        // 3. 天穹锻炉：己方每累计触发 5 次物品，临时升阶 1 件未达钻石阶物品
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var c = MakeCard(weaponTpl, "sf_w", tier: CardTier.Silver);
            p1.Hand.TryPlaceOrShift(c, 0);
            var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_p_sky_forge" }))!;
            var rng = new Random(1);
            for (int i = 0; i < 5; i++)
                rt.OnCardTriggered(p1, c, timeMs: 1000 + i * 600, rng);
            Assert.Equal(CardTier.Gold, c.Tier);
        }

        // 4. 其余全部新增战斗海克斯逐一完整跑通 CombatSimulator（零异常、零死循环）
        string[] allNewCombatHex =
        {
            "hex_s_lone_blade",
            "hex_s_tidal_tempo",
            "hex_s_horizon_watch",
            "hex_s_kindling_flint",
            "hex_s_field_bandage",
            "hex_g_crows_watch",
            "hex_g_vinyl_cadence",
            "hex_g_astral_compass",
            "hex_g_blackpowder_fuse",
            "hex_p_permafrost_echo",
            "hex_p_district_resonance",
            "hex_p_obsidian_forging",
            "hex_p_phantom_flagship",
            "hex_p_reapers_edge",
            "hex_p_reverse_hourglass",
            "hex_p_sky_forge",
        };
        foreach (string hexId in allNewCombatHex)
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
            var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1000, unlockedHandSlots: 10);
            p1.Hand.TryPlaceOrShift(MakeCard(weaponTpl, "w1"), 0);
            p1.Hand.TryPlaceOrShift(MakeCard(shieldTpl, "s1"), 1);
            p1.Hand.TryPlaceOrShift(MakeCard(burnTpl, "b1"), 2);
            p2.Hand.TryPlaceOrShift(MakeCard(weaponTpl, "ew1"), 0);
            p2.Hand.TryPlaceOrShift(MakeCard(burnTpl, "eb1"), 1);

            var mods = MakeMods(p1Hex: new[] { hexId });
            var res = CombatSimulator.Simulate(Fx.Repo, p1, p2, seed: 100, combatType: "PVP", recordTimeline: false, recordEvents: false, syncPermanentChanges: false, modifiers: mods);
            Assert.True(res.DurationMs > 0, $"Combat smoke failed for {hexId}");
        }
    }

    [Fact]
    public void PrismRefraction_DualIndependentCooldowns_DotAndControlDoNotBlockEachOther()
    {
        var weaponTpl = FindCardByPredicate(c => c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small", "Small Weapon");
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
        var enemyCard = MakeCard(weaponTpl, "e1");
        enemyCard.ModifyAttribute("CooldownMax", "Set", 4000, DurationTarget.Permanent);
        p2.Hand.TryPlaceOrShift(enemyCard, 0);

        var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_p_prism_refraction" }))!;
        var rng = new Random(42);

        // t=1000ms：触发灼烧折射（10 -> 向下取整 5 层）
        rt.OnAfterDotApplied(p1, isBurn: true, appliedAmount: 10, timeMs: 1000);
        Assert.Equal(5, p2.Burn);

        // t=1200ms（1 秒内）：触发冰冻折射应正常生效（互不抢 CD）
        rt.OnAfterFreeze(p1, durationMs: 1500, timeMs: 1200, rng);
        Assert.Equal(1500, enemyCard.FreezeMs);

        // t=1500ms（1 秒内）：同类二次灼烧折射与二次冰冻折射均应被各自 1 秒 CD 拦截
        rt.OnAfterDotApplied(p1, isBurn: true, appliedAmount: 10, timeMs: 1500);
        rt.OnAfterFreeze(p1, durationMs: 1500, timeMs: 1500, rng);
        Assert.Equal(5, p2.Burn);
        Assert.Equal(1500, enemyCard.FreezeMs);

        // t=2000ms（灼烧满 1 秒，冰冻仍差 200ms）：灼烧放行（1 -> 最低 1 层），冰冻仍被拦截
        rt.OnAfterDotApplied(p1, isBurn: true, appliedAmount: 1, timeMs: 2000);
        rt.OnAfterFreeze(p1, durationMs: 1000, timeMs: 2000, rng);
        Assert.Equal(6, p2.Burn);
        Assert.Equal(1500, enemyCard.FreezeMs);

        // t=2200ms（冰冻满 1 秒）：冰冻折射放行
        rt.OnAfterFreeze(p1, durationMs: 1000, timeMs: 2200, rng);
        Assert.Equal(2500, enemyCard.FreezeMs);
    }

    [Fact]
    public void TidalTempo_LeftAndRightIndependentHalfSecondCooldowns()
    {
        var weaponTpl = FindCardByPredicate(c => c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small", "Small Weapon");
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);

        var c0 = MakeCard(weaponTpl, "c0");
        var c1 = MakeCard(weaponTpl, "c1");
        var c2 = MakeCard(weaponTpl, "c2");
        var c3 = MakeCard(weaponTpl, "c3");
        foreach (var c in new[] { c0, c1, c2, c3 })
            c.ModifyAttribute("CooldownMax", "Set", 4000, DurationTarget.Permanent);
        p1.Hand.TryPlaceOrShift(c0, 0);
        p1.Hand.TryPlaceOrShift(c1, 1);
        p1.Hand.TryPlaceOrShift(c2, 2);
        p1.Hand.TryPlaceOrShift(c3, 3);

        var rt = HextechCombatRuntime.Create(p1, p2, MakeMods(p1Hex: new[] { "hex_s_tidal_tempo" }))!;
        var rng = new Random(7);

        // t=1000ms：最左触发 -> 加速 c1 1.5s
        rt.OnCardTriggered(p1, c0, timeMs: 1000, rng);
        Assert.Equal(1500, c1.HasteMs);

        // t=1100ms（0.5s 内）：最右触发 -> 独立冷却不互斥，立刻加速 c2 1.5s
        rt.OnCardTriggered(p1, c3, timeMs: 1100, rng);
        Assert.Equal(1500, c2.HasteMs);

        // t=1200ms（各自 0.5s 内）：最左与最右再次触发均被各自独立 0.5s CD 拦截
        rt.OnCardTriggered(p1, c0, timeMs: 1200, rng);
        rt.OnCardTriggered(p1, c3, timeMs: 1200, rng);
        Assert.Equal(1500, c1.HasteMs);
        Assert.Equal(1500, c2.HasteMs);

        // t=1500ms（最左满 0.5s，最右差 100ms）：最左放行，最右仍拦截
        rt.OnCardTriggered(p1, c0, timeMs: 1500, rng);
        rt.OnCardTriggered(p1, c3, timeMs: 1500, rng);
        Assert.Equal(3000, c1.HasteMs);
        Assert.Equal(1500, c2.HasteMs);

        // t=1600ms（最右满 0.5s）：最右放行
        rt.OnCardTriggered(p1, c3, timeMs: 1600, rng);
        Assert.Equal(3000, c2.HasteMs);
    }

    [Fact]
    public void SandstormLord_ZeroRawDamageAndFullReduction_StaysZero()
    {
        var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 500, unlockedHandSlots: 10);
        var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 500, unlockedHandSlots: 10);
        var mod = MakeMods(p1Hex: new[] { "hex_p_sandstorm_lord" });

        // 1. 单元测试：rawDamage <= 0 时不抬升至 1；正值正常减半且保底 1
        var rt = HextechCombatRuntime.Create(p1, p2, mod)!;
        Assert.Equal(0, rt.AdjustSandstormDamage(p1, 0));
        Assert.Equal(0, rt.AdjustSandstormDamage(p1, -5));
        Assert.Equal(1, rt.AdjustSandstormDamage(p1, 1));
        Assert.Equal(50, rt.AdjustSandstormDamage(p1, 100));

        // 2. 端到端 CombatSimulator：100% 通用减伤（无敌）+ hex_p_sandstorm_lord 时沙暴伤害恒为 0
        p1.ModifyAttribute("PercentDamageReduction", "Set", 100, DurationTarget.Permanent);
        var result = CombatSimulator.Simulate(Fx.Repo, p1, p2, seed: 165, combatType: "PVP", recordTimeline: false, recordEvents: false, syncPermanentChanges: false, modifiers: mod);
        Assert.Equal(p1.HealthMax, result.Player1RemainingHp);
        Assert.Equal(0, result.Player2RemainingHp);
        Assert.Equal(p1.PlayerId, result.WinnerPlayerId);
    }

    [Fact]
    public void AllTagsUnified_AndPotionBelt_ScaleRegenApplyAmount()
    {
        // 1. hex_p_all_tags_unified（万物同源）：全效能含 RegenApplyAmount，按可见词条数 +4%/种缩放
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var weaponTpl = FindCardByPredicate(c => c.Type == "Item" && c.Tags.Contains("Weapon") && c.Size == "Small", "Small Weapon");
            var card = MakeCard(weaponTpl, "uni_regen");
            card.ModifyAttribute("DamageAmount", "Set", 100, DurationTarget.Permanent);
            card.ModifyAttribute("RegenApplyAmount", "Set", 100, DurationTarget.Permanent);
            card.AddTag("Aquatic", DurationTarget.Permanent);
            p1.Hand.TryPlaceOrShift(card, 0);

            HextechCombatEngine.ApplyPreCombatAuras(p1, p2, MakeMods(p1Hex: new[] { "hex_p_all_tags_unified" }), Fx.Repo, new Random(165));

            int scaledDmg = (int)Math.Round(card.GetAttribute("DamageAmount"));
            int scaledRegen = (int)Math.Round(card.GetAttribute("RegenApplyAmount"));
            Assert.True(scaledDmg > 100, $"万物同源应缩放 DamageAmount，实际={scaledDmg}");
            Assert.Equal(scaledDmg, scaledRegen);
        }

        // 2. hex_s_potion_belt（炼金腰带）：消耗品/药水效果 +35% 应同步缩放 RegenApplyAmount，非药水不缩放
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var p2 = new PlayerState("p2", "P2", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var potionTpl = FindCardByPredicate(c => c.Type == "Item" && c.Tags.Contains("Potion"), "Potion Item");
            var nonPotionTpl = FindCardByPredicate(
                c => c.Type == "Item" && c.Size == "Small"
                     && !c.Tags.Contains("Potion") && !c.Tags.Contains("Consumable")
                     && !c.Tags.Contains("Food") && !c.Tags.Contains("Loot"),
                "Non-Potion Small Item");

            var potionCard = MakeCard(potionTpl, "pb_potion");
            potionCard.ModifyAttribute("RegenApplyAmount", "Set", 100, DurationTarget.Permanent);
            var normalCard = MakeCard(nonPotionTpl, "pb_normal");
            normalCard.ModifyAttribute("RegenApplyAmount", "Set", 100, DurationTarget.Permanent);
            p1.Hand.TryPlaceOrShift(potionCard, 0);
            p1.Hand.TryPlaceOrShift(normalCard, 5);

            HextechCombatEngine.ApplyPreCombatAuras(p1, p2, MakeMods(p1Hex: new[] { "hex_s_potion_belt" }), Fx.Repo, new Random(165));

            Assert.Equal(135, (int)Math.Round(potionCard.GetAttribute("RegenApplyAmount")));
            Assert.Equal(100, (int)Math.Round(normalCard.GetAttribute("RegenApplyAmount")));
        }
    }

    [Fact]
    public void B289_MirrorCloner_RespectsSizeOverride()
    {
        var largeTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Large", "Large Item");
        var smallTpl = FindCardByPredicate(c => c.Type == "Item" && c.Size == "Small", "Small Item");
        var hexSet = new HashSet<string>(StringComparer.Ordinal) { "hex_p_mirror_cloner" };

        // 1. Large 模板被 SizeOverride 为 Small：幻镜宽度应为 1 且绝不写入 Tiny
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var card = MakeCard(largeTpl, "b289_large_to_small");
            card.SizeOverride = CardSize.Small;
            p1.Hand.TryPlaceOrShift(card, 0);

            Assert.Equal(1, HextechCombatEngine.GetTinySizeWidth(card));
            var phantom = HextechCombatEngine.TrySpawnMirrorClonerPhantom(p1, hexSet);
            Assert.NotNull(phantom);
            Assert.Equal(0, phantom!.GetAttribute("Tiny"));
        }

        // 2. Small 模板被 SizeOverride 为 Large：幻镜宽度应为 2 且应写入 Tiny=1
        {
            var p1 = new PlayerState("p1", "P1", HeroNames.Vanessa, initialHealthMax: 1500, unlockedHandSlots: 10);
            var card = MakeCard(smallTpl, "b289_small_to_large");
            card.SizeOverride = CardSize.Large;
            p1.Hand.TryPlaceOrShift(card, 0);

            Assert.Equal(2, HextechCombatEngine.GetTinySizeWidth(card));
            var phantom = HextechCombatEngine.TrySpawnMirrorClonerPhantom(p1, hexSet);
            Assert.NotNull(phantom);
            Assert.Equal(1, phantom!.GetAttribute("Tiny"));
        }
    }
}
