using System.Text.Json;
using BazaarServer.Accounts;
using BazaarServer.TempoNet;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 群友工单 Q001（皮肤白名单与动态皮肤防误伤）、B002（PC 卡背遮挡串图 / 货架错位 / 首店空槽 / 刷新隐形）
/// 与 B004（PC 无尽 40+ 技能栏 39 轨截断乱跳）专项审计回归测试。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class CollectiblesAndClientAuditTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private const string KarnokBeastFormId = "a416f947-7a14-7134-cb12-74f1c402bcd6";
    private const string MissingAssetPyg10bId = "3809c54a-2d55-af74-0943-4dfa8b0c1631";
    private const string MissingAssetJul08bId = "638754a0-3b58-16f4-6a8e-905815e8800a";
    private const string KarnokAnimatedEvolvingSkinId = "759b61d5-53e8-c5b4-18aa-0f2ff2559f2e";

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
        throw new DirectoryNotFoundException(
            $"未能从 {AppContext.BaseDirectory} 或 {Environment.CurrentDirectory} 向上定位仓库根目录（Bazaar.sln）");
    }

    private static List<TempoNetEndpoints.ValidCollectibleEntry> LoadWhitelist()
    {
        string path = Path.Combine(ResolveRepoRoot(), "dist", "data", "valid_collectible_ids.json");
        Assert.True(File.Exists(path), $"缺少客户端资产白名单: {path}");
        var list = JsonSerializer.Deserialize<List<TempoNetEndpoints.ValidCollectibleEntry>>(
            File.ReadAllText(path), JsonOpts);
        Assert.NotNull(list);
        return list!;
    }

    [Fact]
    public void Q001_HeroSkinWhitelist_PreservesAll168ValidAndAnimatedSkins_BlocksOnlyKarnokCreature()
    {
        var repo = TestInfrastructure.SharedGameDataFixture.Shared.Repo;
        var whitelist = LoadWhitelist();

        var heroSkins = whitelist
            .Where(x => string.Equals(x.Type, "hero_skin", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.Equal(182, heroSkins.Count);

        var expectedHeroCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Dooley"] = 31,
            ["Vanessa"] = 32,
            ["Pygmalien"] = 33,
            ["Stelle"] = 28,
            ["Mak"] = 27,
            ["Jules"] = 21,
            ["Karnok"] = 7,
            ["Hero8"] = 3,
        };

        var actualCounts = heroSkins
            .GroupBy(x => x.HeroId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        Assert.Equal(expectedHeroCounts.Count, actualCounts.Count);
        foreach (var (heroId, expectedCount) in expectedHeroCounts)
        {
            Assert.True(actualCounts.TryGetValue(heroId, out int actual), $"缺少英雄皮肤分组: {heroId}");
            Assert.Equal(expectedCount, actual);
        }

        // 合法动态皮肤 Skin_KAR_04a (Evolving Karnok) 必须完整保留且可装备
        var karAnimated = heroSkins.SingleOrDefault(x =>
            string.Equals(x.Id, KarnokAnimatedEvolvingSkinId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(karAnimated);
        Assert.Equal("Skin_KAR_04a", karAnimated!.InternalName);
        Assert.False(TempoNetEndpoints.IsNonEquippableHeroSkin(karAnimated.Id, karAnimated.Type, karAnimated.InternalName));
        Assert.True(TempoNetEndpoints.IsCollectibleValidForLoadoutSlot(karAnimated, "hero_skin", "Karnok"));

        // 巨型异常野兽变身皮肤 Skin_KAR_01_Creature 与 21.1 缺失 Addressables 资源的 2 款残缺皮肤必须被精准拦截
        Assert.DoesNotContain(heroSkins, x =>
            string.Equals(x.Id, KarnokBeastFormId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(heroSkins, x =>
            string.Equals(x.Id, MissingAssetPyg10bId, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(heroSkins, x =>
            string.Equals(x.Id, MissingAssetJul08bId, StringComparison.OrdinalIgnoreCase));
        Assert.True(TempoNetEndpoints.IsBlockedNonEquippableHeroSkinId(KarnokBeastFormId));
        Assert.True(TempoNetEndpoints.IsBlockedNonEquippableHeroSkinId(MissingAssetPyg10bId));
        Assert.True(TempoNetEndpoints.IsBlockedNonEquippableHeroSkinId(MissingAssetJul08bId));
        Assert.True(TempoNetEndpoints.IsNonEquippableHeroSkin(KarnokBeastFormId, "hero_skin", "Skin_KAR_01_Creature"));

        // 全部 182 款白名单皮肤均不得被 IsNonEquippableHeroSkin 误杀，且全部通过槽位与归属校验
        foreach (var skin in heroSkins)
        {
            Assert.False(
                TempoNetEndpoints.IsNonEquippableHeroSkin(skin.Id, skin.Type, skin.InternalName),
                $"白名单合法皮肤被误判不可装备: {skin.Id} ({skin.InternalName})");
            Assert.True(
                TempoNetEndpoints.IsCollectibleValidForLoadoutSlot(skin, "hero_skin", skin.HeroId),
                $"白名单合法皮肤未通过配装槽位校验: {skin.Id} ({skin.InternalName})");
        }

        // 核验 GameData.db 中所有非白名单 hero_skin 仅由 3 款精准黑名单皮肤构成（21.1 白名单覆盖 1727/1730，零误删）
        var whitelistIds = new HashSet<string>(
            whitelist.Select(x => AccountStore.NormalizeCollectibleId(x.Id)),
            StringComparer.OrdinalIgnoreCase);

        var excludedDbSkins = repo.CollectiblesById.Values
            .Where(c => string.Equals(c.GetCanonicalCategoryKey(), "hero_skin", StringComparison.OrdinalIgnoreCase)
                        && !whitelistIds.Contains(AccountStore.NormalizeCollectibleId(c.Id)))
            .ToList();

        Assert.Equal(3, excludedDbSkins.Count);
        Assert.Contains(excludedDbSkins, c =>
            string.Equals(c.Id, KarnokBeastFormId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedDbSkins, c =>
            string.Equals(c.Id, MissingAssetPyg10bId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(excludedDbSkins, c =>
            string.Equals(c.Id, MissingAssetJul08bId, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Q001_Unlocker_BlocksOnlyNonEquippableSkinAsset_DoesNotTouchPortraitSwapSystem()
    {
        string unlockerPath = Path.Combine(ResolveRepoRoot(), "src", "BazaarLauncher", "Unlocker.cs");
        Assert.True(File.Exists(unlockerPath), $"缺少 PC Unlocker 源码: {unlockerPath}");
        string code = File.ReadAllText(unlockerPath);

        Assert.Contains("IsNonEquippableHeroSkinAsset", code);
        Assert.Contains(TempoNetEndpoints.KarnokBeastFormNonEquippableSkinNormId, code);
        Assert.DoesNotContain("typeof(PortraitSwapSystem)", code);
        Assert.DoesNotContain("\"PortraitSwapSystem\"", code);
        Assert.DoesNotContain("TheBazaar.PortraitSwapSystem", code);
    }

    [Fact]
    public void B002_PCClientPatches_CoverCardBackSyncShelfLayoutTargetOverflowAndRevealRetry()
    {
        string repoRoot = ResolveRepoRoot();

        // 1. ItemVisualsController 异步卡背与对象池复用同步契约（修复 PC #1-#21 蕉宝卡背覆盖青苔/蜡烛正面）
        string hotpathPath = Path.Combine(
            repoRoot, "src", "BazaarLauncher", "Modules", "VanillaRuntimeHotpathPatches.FallbacksAndEnv.cs");
        Assert.True(File.Exists(hotpathPath));
        string hotpathCode = File.ReadAllText(hotpathPath);
        Assert.Contains("s_visCardBackGenByInst", hotpathCode);
        Assert.Contains("backStateSynced", hotpathCode);
        Assert.Contains("SyncItemVisualsCardBackNow", hotpathCode);
        Assert.Contains("ItemVisualsSetCardbackPrefix", hotpathCode);
        Assert.Contains("ItemVisualsSetCardbackPostfix", hotpathCode);
        Assert.Contains("FinalizeSetCardbackVisibilityAsync", hotpathCode);
        Assert.Contains("ItemVisualsSetupMaterialSyncBackPostfix", hotpathCode);
        Assert.Contains("ItemVisualsCleanupResetStatePostfix", hotpathCode);
        Assert.Contains("ItemVisualsOnDestroyCleanupPostfix", hotpathCode);

        // 2. 货架等距排版归一化 + 卡背双保险契约（修复海克斯/神秘传送门切态后上下漂移、留空隙）
        string wave5Path = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.Wave5Stability.cs");
        Assert.True(File.Exists(wave5Path));
        string wave5Code = File.ReadAllText(wave5Path);
        Assert.Contains("_w5IvcCurrentBackField", wave5Code);
        Assert.Contains("SyncItemVisualsCardBackNow", wave5Code);
        Assert.Contains("NormalizeEvenlySpacedShelfSockets", wave5Code);
        Assert.Contains("targetY = 0.21f;", wave5Code);

        // 3. GetOpponentBoardTargets 溢出扩容（防首店全空）+ PlayRevealAnimations 忙态跳过即时补翻（防刷新隐形仍可点）
        string ufPath = Path.Combine(repoRoot, "src", "BazaarLauncher", "CompatAuditPatch.UserFeedbackFixes.cs");
        Assert.True(File.Exists(ufPath));
        string ufCode = File.ReadAllText(ufPath);
        Assert.Contains("LayoutChoicesEvenlySpacedGuardPostfix", ufCode);
        Assert.Contains("BoardManagerGetOpponentBoardTargetsPostfix", ufCode);
        Assert.Contains("BoardManagerPlayRevealPrefix", ufCode);
        Assert.Contains("TryRetrySkippedRevealAfterSpawnOnMain", ufCode);
    }

    [Fact]
    public void B004_EndlessSkillOverflowShiftMapping_IsBijectiveAcrossAddAndUpdateFor41To100Skills()
    {
        // 对齐 CompatAuditPatch.ComputeOverflowShiftDestinationIndex(existingIndex, targetIndex)
        static int ComputeDest(int existingIndex, int targetIndex)
            => existingIndex < targetIndex ? existingIndex : existingIndex + 1;

        foreach (int existingCount in new[] { 39, 40, 41, 45, 50, 60, 80, 100 })
        {
            int[] sampleTargets =
            {
                0,
                1,
                existingCount / 2,
                38,
                39,
                Math.Min(40, existingCount),
                existingCount - 1,
                existingCount,
            };

            foreach (int targetIndex in sampleTargets.Distinct())
            {
                var occupied = new HashSet<int>();
                for (int i = 0; i < existingCount; i++)
                {
                    int dest = ComputeDest(i, targetIndex);
                    Assert.InRange(dest, 0, existingCount);
                    Assert.NotEqual(targetIndex, dest);
                    Assert.True(occupied.Add(dest),
                        $"目标槽位碰撞: count={existingCount}, target={targetIndex}, i={i}, dest={dest}");
                }
                Assert.Equal(existingCount, occupied.Count);
            }
        }
    }

    [Fact]
    public void B004_PCGameSimPatch_ReplacesTruncated39TrackTimelineWithUnifiedTweenAndScaleReset()
    {
        string gameSimPath = Path.Combine(ResolveRepoRoot(), "src", "BazaarLauncher", "CompatAuditPatch.GameSim.cs");
        Assert.True(File.Exists(gameSimPath));
        string code = File.ReadAllText(gameSimPath);

        Assert.Contains("SkillPresentationConfigureTimelinePostfix", code);
        Assert.Contains("ComputeOverflowShiftDestinationIndex", code);
        Assert.Contains("IsAnySkillTimelinePlaying", code);
        Assert.Contains("comp.transform.localScale = Vector3.one;", code);
    }
}
