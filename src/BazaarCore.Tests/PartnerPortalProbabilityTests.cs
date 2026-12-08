using System.Globalization;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// Bug 10（搭档传送门事件搭档卡牌生成过量）统计学回归测试：
/// 覆盖单搭档官方权重对齐（大商 33.3%、细分商 14.3%–33.3% + Limit=1、Luxe ~2%、无搭档特殊商与事件 0%）、
/// 多搭档杂交防膨胀归一化（2~5 搭档保底本英雄 ≥ 55%）以及跨职业模式交互。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class PartnerPortalProbabilityTests
{
    private readonly ITestOutputHelper _output;

    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => SharedGameDataFixture.Shared.Pool);

    // 官方常规商人 / 特殊商人 / 非搭档事件 GUID（均已从 dist/data/GameData.db 精确核验）
    private const string JayJayId = "85db60ee-3619-4e39-bfb2-2f4ac56f172b";       // 常规大商（主组 2 : 搭档 1 -> 33.3%）
    private const string AilaId = "dc12f4bd-6c33-41f0-b7ad-d62a0be09a47";         // 武器大商（主组 12 : 搭档 6 -> 33.3%）
    private const string ColtId = "816e6ba0-8f5f-412e-9756-8e1901dd9d49";         // 细分弹药商（主组 12 : Pyg 3 Limit=1 -> ~14-20%）
    private const string HefId = "43dbd6ed-6989-4ae4-acdc-f8bfcb8a008f";          // 双主组灼烧商（主组 12+12 : 搭档 6+6 -> 33.3%）
    private const string LuxeId = "892de564-d894-4e07-ab21-959e16e8cdf8";         // 钻石高阶商（主组 100+50 : 搭档 2+1 -> ~2.0%）
    private const string CurioId = "c6cffe25-8e94-4a7b-a821-3e3c7093333b";        // 无搭档特殊商（官方 0% 搭档）
    private const string NufuId = "210003fa-a20d-4ad1-9ada-d5fad5bf9f89";         // 技能商（官方 0% 物品/搭档混入）
    private const string PrivatePitchforkId = "15b88e74-024e-40a3-a811-aa5810e68ca2"; // Common 无搭档特殊商（官方 0% 搭档）
    private const string ArmsLockerSilverId = "0174f95a-8aae-4074-84d2-124ea0dcfb96"; // 纯本英雄武器升级事件（无 IgnoreHero、无搭档组 -> 必须 0% 搭档）
    private const string ArmsLockerBronzeId = "16065716-b9f7-49db-931c-55f6097ff562"; // 纯本英雄青铜武器升级事件（必须 0% 搭档）

    // 搭档技能 GUID
    private const string VanessaPartnerSkill = "afe451fd-7726-4ed6-9ad9-48d917a12012";
    private const string PygPartnerSkill = "645e8d63-24be-4ce8-a633-7df736826d95";
    private const string DooleyPartnerSkill = "2f43270c-1f5b-456c-aa86-5c186e6d3fea";
    private const string MakPartnerSkill = "3bc339db-f463-4390-bf2e-31f2a5008b3f";
    private const string JulesPartnerSkill = "2e70face-81e0-4d1e-8c03-3bcc3efc2625";
    private const string StellePartnerSkill = "aff2654a-a1d4-4c04-8438-4e3f18e136cd";

    public PartnerPortalProbabilityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed record SampleStats(
        int TotalShelves,
        int TotalItems,
        int OwnHeroItems,
        int PartnerItems,
        int OtherItems,
        int MaxPartnerPerShelf,
        int ShelvesWithTwoPlusPartner,
        Dictionary<string, int> ByPartnerHero)
    {
        public double OwnRatio => TotalItems > 0 ? (double)OwnHeroItems / TotalItems : 0.0;
        public double PartnerRatio => TotalItems > 0 ? (double)PartnerItems / TotalItems : 0.0;
    }

    private static string ResolveEncounterIdByName(string internalName)
    {
        var found = Repo.Value.CardsById.Values
            .FirstOrDefault(c => string.Equals(c.InternalName, internalName, StringComparison.OrdinalIgnoreCase)
                              && string.Equals(c.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(found);
        return found!.Id;
    }

    private SampleStats RunMerchantSampling(
        EHero hero,
        string encounterId,
        string[] partnerSkillIds,
        int day,
        int trials,
        CustomRunRuleSet? rules = null,
        int seed = 20261209)
    {
        var effRules = (rules ?? new CustomRunRuleSet { AllowMultiplePartnerPortals = partnerSkillIds.Length > 1 }).CloneNormalized();
        var run = new RunState
        {
            RunId = "stat_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = (uint)day,
            Hour = 2,
            CustomRules = effRules,
            RngSeed = seed,
            MasterSeed = seed,
        };

        var playerState = new PlayerState("p1", "Player", hero.ToString(), 1000);
        var partnerHeroSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string sid in partnerSkillIds)
        {
            var tpl = Repo.Value.GetCard(sid);
            Assert.NotNull(tpl);
            var ci = new CardInstance(tpl!, CardTier.Legendary, null, "skl_p_" + sid[..6]);
            playerState.Skills.Add(ci);
            run.Cards[ci.InstanceId] = new RunState.CardEntry
            {
                InstanceId = ci.InstanceId,
                TemplateId = Guid.Parse(sid),
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = ETier.Legendary,
                Owner = ECombatantId.Player,
                CoreCard = ci
            };
            if (OfficialStartingEventCatalog.TryGetPartnerHeroFromSkillId(sid, out var pHero))
                partnerHeroSet.Add(pHero);
        }

        var shop = new ShopEngine(run, Pool.Value, Repo.Value, effRules);
        string heroName = hero.ToString();

        int totalItems = 0;
        int ownItems = 0;
        int partnerItems = 0;
        int otherItems = 0;
        int maxPartnerPerShelf = 0;
        int shelvesTwoPlus = 0;
        var byPartner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < trials; i++)
        {
            // 每次视为独立进店访问（不同种子序列，避免同店重掷去重干扰纯概率分布）
            run.MasterSeed = unchecked(seed + i * 7919);
            run.RngSeed = run.MasterSeed;
            run.DailyRerollSequence = 0;
            run.CurrentEncounterSeenTemplateIds.Clear();
            shop.DealEncounterShelf(encounterId, isReroll: false, playerState: playerState);

            int shelfPartner = 0;
            foreach (string instId in run.SelectionSet)
            {
                if (!run.Cards.TryGetValue(instId, out var ce) || ce.Type != ECardType.Item)
                    continue;
                var tpl = Repo.Value.GetCard(RunState.ResolveCoreTemplateId(ce));
                if (tpl == null) continue;
                totalItems++;
                bool isOwn = tpl.Heroes.Contains(heroName, StringComparer.OrdinalIgnoreCase);
                string? matchedPartner = tpl.Heroes.FirstOrDefault(h => partnerHeroSet.Contains(h));
                if (isOwn)
                {
                    ownItems++;
                }
                else if (matchedPartner != null)
                {
                    partnerItems++;
                    shelfPartner++;
                    byPartner[matchedPartner] = byPartner.GetValueOrDefault(matchedPartner) + 1;
                }
                else
                {
                    otherItems++;
                }
            }
            if (shelfPartner > maxPartnerPerShelf)
                maxPartnerPerShelf = shelfPartner;
            if (shelfPartner >= 2)
                shelvesTwoPlus++;
        }

        return new SampleStats(trials, totalItems, ownItems, partnerItems, otherItems, maxPartnerPerShelf, shelvesTwoPlus, byPartner);
    }

    [Fact]
    public void SinglePartner_MatchesOfficialGameDataProbabilities_AcrossMerchantsAndHeroes()
    {
        string andeId = ResolveEncounterIdByName("Ande");
        string quixelId = ResolveEncounterIdByName("Quixel");
        string barkunId = ResolveEncounterIdByName("Barkun");
        string nauticaId = ResolveEncounterIdByName("Nautica");

        // 1. 常规大商（官方权重 12:6 / 2:1 -> 理论单搭档 33.3%，本英雄 66.7%）
        var casesMajor = new (string Label, EHero Hero, string EncId, string PartnerSkill, int Day)[]
        {
            ("JayJay Vanessa+Pyg D3", EHero.Vanessa, JayJayId, PygPartnerSkill, 3),
            ("JayJay Dooley+Mak D5", EHero.Dooley, JayJayId, MakPartnerSkill, 5),
            ("Aila Vanessa+Jules D4", EHero.Vanessa, AilaId, JulesPartnerSkill, 4),
            ("Ande Pyg+Dooley D2", EHero.Pygmalien, andeId, DooleyPartnerSkill, 2),
            ("Quixel Mak+Vanessa D6", EHero.Mak, quixelId, VanessaPartnerSkill, 6),
            ("Barkun Jules+Stelle D5", EHero.Jules, barkunId, StellePartnerSkill, 5),
            ("Hef Vanessa+Dooley D7", EHero.Vanessa, HefId, DooleyPartnerSkill, 7),
        };

        foreach (var c in casesMajor)
        {
            var st = RunMerchantSampling(c.Hero, c.EncId, [c.PartnerSkill], c.Day, trials: 600);
            _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "[Major] {0,-26} | items={1,4} | own={2,5:P1} | partner={3,5:P1} | >=2partner={4,5:P1}",
                c.Label, st.TotalItems, st.OwnRatio, st.PartnerRatio, (double)st.ShelvesWithTwoPlusPartner / st.TotalShelves));

            // 官方单搭档 33.3%（允许抽样与非重复/槽位宽度引起的 ±8% 合理波动，严禁旧 Bug 的 ~56% 反超本英雄！）
            Assert.InRange(st.PartnerRatio, 0.25, 0.42);
            Assert.True(st.OwnRatio > st.PartnerRatio, $"{c.Label}: 本英雄物品占比({st.OwnRatio:P1})必须显著高于搭档({st.PartnerRatio:P1})");
        }

        // 2. 细分商 Colt（Vanessa+Pyg，官方 Pyg 搭档组 rw=3 vs 主组 12 且 Limit=1 -> 理论 ≤20% 且单店最多 1 张 Pyg 弹药）
        var coltSt = RunMerchantSampling(EHero.Vanessa, ColtId, [PygPartnerSkill], day: 5, trials: 600);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Sub]   Colt Vanessa+Pyg D5        | items={0,4} | own={1,5:P1} | partner={2,5:P1} | maxPerShelf={3}",
            coltSt.TotalItems, coltSt.OwnRatio, coltSt.PartnerRatio, coltSt.MaxPartnerPerShelf));
        Assert.InRange(coltSt.PartnerRatio, 0.05, 0.25);
        Assert.True(coltSt.MaxPartnerPerShelf <= 1, $"Colt 官方对 Pyg 搭档组设了 Limit=1，但实测单店出了 {coltSt.MaxPartnerPerShelf} 张");

        // 3. 细分商 Nautica（水系商店：官方分英雄精细权重，主组 12 : Pyg 6 = 33.3%，主组 12 : Jules 2 + Limit=1 ≈ 10-14%）
        var nauticaPygSt = RunMerchantSampling(EHero.Vanessa, nauticaId, [PygPartnerSkill], day: 5, trials: 600);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Sub]   Nautica Vanessa+Pyg D5     | items={0,4} | own={1,5:P1} | partner={2,5:P1} | maxPerShelf={3}",
            nauticaPygSt.TotalItems, nauticaPygSt.OwnRatio, nauticaPygSt.PartnerRatio, nauticaPygSt.MaxPartnerPerShelf));
        Assert.InRange(nauticaPygSt.PartnerRatio, 0.25, 0.42);

        var nauticaJulesSt = RunMerchantSampling(EHero.Vanessa, nauticaId, [JulesPartnerSkill], day: 5, trials: 600);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Sub]   Nautica Vanessa+Jules D5   | items={0,4} | own={1,5:P1} | partner={2,5:P1} | maxPerShelf={3}",
            nauticaJulesSt.TotalItems, nauticaJulesSt.OwnRatio, nauticaJulesSt.PartnerRatio, nauticaJulesSt.MaxPartnerPerShelf));
        Assert.InRange(nauticaJulesSt.PartnerRatio, 0.05, 0.20);
        Assert.True(nauticaJulesSt.MaxPartnerPerShelf <= 1, $"Nautica 官方对 Jules 设了 Limit=1，但实测单店出了 {nauticaJulesSt.MaxPartnerPerShelf} 张");
        Assert.True(nauticaPygSt.PartnerRatio > nauticaJulesSt.PartnerRatio + 0.10,
            $"Nautica 官方对 Pyg(rw=6) 权重应显著高于 Jules(rw=2, Limit=1)，实测 Pyg={nauticaPygSt.PartnerRatio:P1} vs Jules={nauticaJulesSt.PartnerRatio:P1}");

        // 4. 钻石高阶商 Luxe（官方主组 100+50 vs 搭档 2+1 -> 理论 ~2.0%，绝不能被污染到 35%+！）
        var luxeSt = RunMerchantSampling(EHero.Vanessa, LuxeId, [PygPartnerSkill], day: 9, trials: 800);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Luxe]  Luxe Vanessa+Pyg D9        | items={0,4} | own={1,5:P1} | partner={2,5:P1}",
            luxeSt.TotalItems, luxeSt.OwnRatio, luxeSt.PartnerRatio));
        Assert.InRange(luxeSt.PartnerRatio, 0.005, 0.06);
    }

    [Fact]
    public void NonPartnerMerchantsAndPureEvents_MustNotBePollutedByPartnerHeroItems()
    {
        // 1. Curio（官方无搭档组特殊商，仅卖 Common/本英雄小玩意）
        var curioSt = RunMerchantSampling(EHero.Vanessa, CurioId, [PygPartnerSkill, DooleyPartnerSkill], day: 4, trials: 400);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[NoPartner] Curio Vanessa+Pyg+Dool | items={0,4} | own={1,5:P1} | partner={2,5:P1} | other(Common)={3,5:P1}",
            curioSt.TotalItems, curioSt.OwnRatio, curioSt.PartnerRatio, (double)curioSt.OtherItems / Math.Max(1, curioSt.TotalItems)));
        Assert.Equal(0, curioSt.PartnerItems);

        // 2. 纯本英雄发物遭遇（Arms Locker Silver / Bronze，无 IgnoreHero、无原生搭档组，修复前会被错误混入 35%-55% 搭档武器！）
        var armsSilverSt = RunMerchantSampling(EHero.Vanessa, ArmsLockerSilverId, [PygPartnerSkill, DooleyPartnerSkill], day: 4, trials: 300);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[NoPartner] ArmsLocker(S) Van+2P   | items={0,4} | own={1,5:P1} | partner={2,5:P1}",
            armsSilverSt.TotalItems, armsSilverSt.OwnRatio, armsSilverSt.PartnerRatio));
        Assert.True(armsSilverSt.OwnHeroItems >= 250, "Arms Locker (Silver) 应正常产出本英雄武器");
        Assert.Equal(0, armsSilverSt.PartnerItems);

        var armsBronzeSt = RunMerchantSampling(EHero.Vanessa, ArmsLockerBronzeId, [PygPartnerSkill, DooleyPartnerSkill], day: 2, trials: 300);
        Assert.True(armsBronzeSt.OwnHeroItems >= 250, "Arms Locker (Bronze) 应正常产出本英雄武器");
        Assert.Equal(0, armsBronzeSt.PartnerItems);

        // 3. Common 无搭档特殊商 Private Pitchfork（0% 搭档混入）
        var pitchforkSt = RunMerchantSampling(EHero.Vanessa, PrivatePitchforkId, [PygPartnerSkill, DooleyPartnerSkill], day: 4, trials: 200);
        Assert.Equal(0, pitchforkSt.PartnerItems);

        // 4. 技能商 Nufu（零搭档物品混入）
        var nufuSt = RunMerchantSampling(EHero.Vanessa, NufuId, [PygPartnerSkill], day: 4, trials: 200);
        Assert.Equal(0, nufuSt.PartnerItems);
    }

    [Fact]
    public void MultiPartnerHybrid_NormalizesTotalPartnerWeight_PreservesOwnHeroMajority()
    {
        // 多搭档杂交（2 / 3 / 5 搭档）：防止官方搭档组权重无限累加把本英雄淹没（如旧版 3 搭档 82% / 未归一化 60%~71%）
        var twoPartners = new[] { PygPartnerSkill, DooleyPartnerSkill };
        var threePartners = new[] { PygPartnerSkill, DooleyPartnerSkill, MakPartnerSkill };
        var fivePartners = new[] { PygPartnerSkill, DooleyPartnerSkill, MakPartnerSkill, JulesPartnerSkill, StellePartnerSkill };

        var st2 = RunMerchantSampling(EHero.Vanessa, JayJayId, twoPartners, day: 5, trials: 800);
        var st3 = RunMerchantSampling(EHero.Vanessa, JayJayId, threePartners, day: 5, trials: 800);
        var st5 = RunMerchantSampling(EHero.Vanessa, JayJayId, fivePartners, day: 5, trials: 800);
        var st5Aila = RunMerchantSampling(EHero.Vanessa, AilaId, fivePartners, day: 5, trials: 800);
        var st5Luxe = RunMerchantSampling(EHero.Vanessa, LuxeId, fivePartners, day: 9, trials: 800);

        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Multi] JayJay 2-Partner | own={0,5:P1} | partner={1,5:P1} | dist={2}",
            st2.OwnRatio, st2.PartnerRatio, string.Join(",", st2.ByPartnerHero.Select(kv => $"{kv.Key}:{kv.Value}"))));
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Multi] JayJay 3-Partner | own={0,5:P1} | partner={1,5:P1} | dist={2}",
            st3.OwnRatio, st3.PartnerRatio, string.Join(",", st3.ByPartnerHero.Select(kv => $"{kv.Key}:{kv.Value}"))));
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Multi] JayJay 5-Partner | own={0,5:P1} | partner={1,5:P1} | dist={2}",
            st5.OwnRatio, st5.PartnerRatio, string.Join(",", st5.ByPartnerHero.Select(kv => $"{kv.Key}:{kv.Value}"))));
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Multi] Aila   5-Partner | own={0,5:P1} | partner={1,5:P1}",
            st5Aila.OwnRatio, st5Aila.PartnerRatio));
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Multi] Luxe   5-Partner | own={0,5:P1} | partner={1,5:P1}",
            st5Luxe.OwnRatio, st5Luxe.PartnerRatio));

        // 2 搭档理论 37.5%，3 搭档理论 41.2%，5 搭档理论封顶 42.9% -> 无论几个搭档，本英雄永远保持绝对主力 (>50%)
        Assert.InRange(st2.PartnerRatio, 0.30, 0.45);
        Assert.InRange(st3.PartnerRatio, 0.33, 0.48);
        Assert.InRange(st5.PartnerRatio, 0.35, 0.49);
        Assert.InRange(st5Aila.PartnerRatio, 0.35, 0.49);
        Assert.True(st5.OwnRatio > 0.50, $"5 搭档杂交本英雄仍应保持 >50% 主力地位，实际 {st5.OwnRatio:P1}");
        Assert.Equal(5, st5.ByPartnerHero.Count); // 5 位搭档均有出场
        Assert.InRange(st5Luxe.PartnerRatio, 0.005, 0.08); // Luxe 即使 5 搭档也维持官方低权重风格
    }

    [Fact]
    public void ComputeMultiPartnerGroupWeightScale_MatchesOfficialAndCappedFormula()
    {
        Assert.Equal(1.0, SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(0), precision: 9);
        Assert.Equal(1.0, SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(1), precision: 9);
        Assert.Equal(0.60, SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(2), precision: 9);
        Assert.Equal(1.40 / 3.0, SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(3), precision: 9);
        Assert.Equal(1.50 / 4.0, SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(4), precision: 9);
        Assert.Equal(1.50 / 5.0, SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(5), precision: 9);
        Assert.Equal(1.50 / 7.0, SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(7), precision: 9);

        // 对任意 K >= 2，总搭档相对权重 K * scale 始终不超过 1.5x（保证大商 12 : 6*1.5 = 42.9% 封顶）
        for (int k = 2; k <= 10; k++)
        {
            double totalMult = k * SpawnQueryEngine.ComputeMultiPartnerGroupWeightScale(k);
            Assert.InRange(totalMult, 1.199, 1.501);
        }
    }

    [Fact]
    public void CrossHeroMayhem_And_CrossHeroChaos_InteractCleanlyWithPartnerPortal()
    {
        // 1. CrossHeroMayhem（主组 40% 本英雄 / 60% 全职业）+ 单搭档 Pyg：
        //    本英雄保持 ~27%（66.7%*40%），搭档 Pyg 因专属组获得定向加成（高于其他 6 位英雄），其余英雄仍正常出场
        var mayhemRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.CrossHeroMayhem,
            CrossHeroOwnHeroBias = 0.40
        };
        var mayhemSt = RunMerchantSampling(EHero.Vanessa, JayJayId, [PygPartnerSkill], day: 5, trials: 600, rules: mayhemRules);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Mayhem] JayJay Van+Pyg D5         | items={0,4} | own={1,5:P1} | partner={2,5:P1} | otherHeroes={3,5:P1}",
            mayhemSt.TotalItems, mayhemSt.OwnRatio, mayhemSt.PartnerRatio, (double)mayhemSt.OtherItems / Math.Max(1, mayhemSt.TotalItems)));
        Assert.InRange(mayhemSt.OwnRatio, 0.18, 0.36);
        Assert.InRange(mayhemSt.PartnerRatio, 0.28, 0.50);
        Assert.True(mayhemSt.OtherItems > 0, "CrossHeroMayhem 叠加搭档传送门时，其他跨职业英雄物品仍应正常出场");

        // 2. MutatorChallenge(CrossHeroChaos) + 单搭档 Pyg：无异常、本英雄与搭档分布稳定
        var chaosRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.MutatorChallenge,
            MutatorIds = new List<string> { MutatorCatalog.CrossHeroChaos }
        };
        var chaosSt = RunMerchantSampling(EHero.Vanessa, JayJayId, [PygPartnerSkill], day: 5, trials: 400, rules: chaosRules);
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[Chaos]  JayJay Van+Pyg D5         | items={0,4} | own={1,5:P1} | partner={2,5:P1} | otherHeroes={3,5:P1}",
            chaosSt.TotalItems, chaosSt.OwnRatio, chaosSt.PartnerRatio, (double)chaosSt.OtherItems / Math.Max(1, chaosSt.TotalItems)));
        Assert.True(chaosSt.TotalItems >= 800);
        Assert.True(chaosSt.PartnerItems > 0);
    }

    [Fact]
    public void EndToEnd_RunEngine_PartnerPortalStart_EquipsPartnerSkillAndPreservesOfficialShopRatio()
    {
        var rules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.Standard,
            StartingOfficialEventIds = new List<string> { OfficialStartingEventCatalog.PartnerPortalId },
            AllowMultiplePartnerPortals = false
        }.CloneNormalized();

        var run = new RunState
        {
            RunId = "e2e_partner_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            CustomRules = rules,
            RngSeed = 20261209,
            MasterSeed = 20261209
        };
        var engine = new RunEngine(
            run,
            Pool.Value,
            SharedGameDataFixture.Shared.CreateMonstersCopy(),
            SharedGameDataFixture.Shared.LevelUps,
            SharedGameDataFixture.Shared.Mode,
            Repo.Value,
            new PvpGhostPool());

        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        Assert.Equal(OfficialStartingEventCatalog.PartnerPortalId, run.ActiveOpeningEventId);
        Assert.NotEmpty(run.SelectionSet);

        var pickedSkillCard = run.SelectionSet
            .Select(id => run.Cards[id])
            .First(c => c.Type == ECardType.Skill);
        string pickedSkillTplId = RunState.ResolveCoreTemplateId(pickedSkillCard);
        Assert.True(OfficialStartingEventCatalog.TryGetPartnerHeroFromSkillId(pickedSkillTplId, out string partnerHero));
        Assert.False(string.Equals(partnerHero, HeroNames.Vanessa, StringComparison.OrdinalIgnoreCase));

        var pickOut = engine.Handle(new BazaarGameShared.Infra.Commands.SelectSkillCommand
        {
            InstanceId = new BazaarGameShared.Domain.Core.InstanceId(pickedSkillCard.InstanceId)
        });
        Assert.Null(pickOut.Error);
        Assert.Contains(OfficialStartingEventCatalog.PartnerPortalCardId, run.ExclusionSet);

        // 按 RunEngine 同一套逻辑构建 PlayerState（带已装备的真实搭档技能）抽 400 次 Jay Jay 验证真实端到端概率对齐官方 33.3%
        var playerState = new PlayerState("p1", "Player", HeroNames.Vanessa, 1000);
        foreach (var ce in run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill && c.CoreCard != null))
            playerState.Skills.Add(ce.CoreCard!);
        Assert.Contains(playerState.Skills, s => string.Equals(s.Template.Id, pickedSkillTplId, StringComparison.OrdinalIgnoreCase));

        var shop = new ShopEngine(run, Pool.Value, Repo.Value, rules);
        run.Day = 3;
        int totalItems = 0, ownItems = 0, partnerItems = 0;
        for (int i = 0; i < 400; i++)
        {
            run.MasterSeed = unchecked(777001 + i * 7919);
            run.RngSeed = run.MasterSeed;
            run.DailyRerollSequence = 0;
            run.CurrentEncounterSeenTemplateIds.Clear();
            shop.DealEncounterShelf(JayJayId, isReroll: false, playerState: playerState);
            foreach (string instId in run.SelectionSet)
            {
                if (!run.Cards.TryGetValue(instId, out var ce) || ce.Type != ECardType.Item) continue;
                var tpl = Repo.Value.GetCard(RunState.ResolveCoreTemplateId(ce));
                if (tpl == null) continue;
                totalItems++;
                if (tpl.Heroes.Contains(HeroNames.Vanessa, StringComparer.OrdinalIgnoreCase)) ownItems++;
                else if (tpl.Heroes.Contains(partnerHero, StringComparer.OrdinalIgnoreCase)) partnerItems++;
            }
        }

        double partnerRatio = totalItems > 0 ? (double)partnerItems / totalItems : 0.0;
        double ownRatio = totalItems > 0 ? (double)ownItems / totalItems : 0.0;
        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[E2E]   RunEngine Vanessa+{0,-9} | items={1,4} | own={2,5:P1} | partner={3,5:P1}",
            partnerHero, totalItems, ownRatio, partnerRatio));

        Assert.InRange(partnerRatio, 0.25, 0.42);
        Assert.True(ownRatio > partnerRatio, $"端到端单搭档本英雄({ownRatio:P1})应显著高于搭档({partnerRatio:P1})");
    }
}
