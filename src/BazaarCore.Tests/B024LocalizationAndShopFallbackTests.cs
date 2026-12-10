using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Game;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// B024 专项回归测试：
/// 1. 仅加载补缺型 custom_zh_overlay.json（缺失官方 zh-CN.bytes）时，HasLocalizationLoaded / ZhTranslationLoaded 绝不假阳性，
///    事件/商店/技能池绝不被误杀，且外挂中文展示仍正常生效；
/// 2. 残缺/低条数或严重失配的磁盘 zh-CN.bytes 与失配 valid_card_ids.json 自动降级关闭严苛白名单过滤；
/// 3. Mittel / Ande / Pol / Barkun / Quixel / Midsworth 等带 ConstraintSize 或标签约束的商人触发兜底发牌时，
///    必须优先保留原商人的尺寸/标签约束，绝不允许中型商店兜底乱发小型物品。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class B024LocalizationAndShopFallbackTests
{
    private const string MittelId = "912c8b09-3b76-4aa1-8e21-245e0dfb5046";
    private const string AndeId = "705c0d8e-8513-49ce-82e8-81782cdac316";
    private const string PolId = "065f6793-8607-4f02-abfe-db6afb221ab2";
    private const string BarkunId = "8f0aea10-9894-4ded-a726-72b23142589c";
    private const string QuixelId = "323e2c05-f077-4774-84a5-9e89d8d1c9b9";
    private const string MidsworthId = "b8f55bb0-536e-4d5f-a328-d38f88c6d479";
    private const string ObstacleCourseBronzeId = "3bb35f2f-3474-4edb-98a7-d7588fb20f74";
    private const string JungleRuinsId = "1e511488-af8e-4852-a46a-0f27a2b07aac";

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    [Fact(DisplayName = "B024_OverlayOnlyWithoutOfficialZhBytes_DoesNotEnableWhitelistFilter_AndKeepsEventsAndShopsPopulated")]
    public void B024_OverlayOnlyWithoutOfficialZhBytes_DoesNotEnableWhitelistFilter_AndKeepsEventsAndShopsPopulated()
    {
        string overlayPath = Path.Combine(Fx.DataDir, "translations", "custom_zh_overlay.json");
        Assert.True(File.Exists(overlayPath), $"缺少测试所需外挂词典: {overlayPath}");

        // 模拟全新安装/开源发布包环境：无官方 zh-CN.bytes（OfficialBase 为空），仅存在 custom_zh_overlay.json
        var overlayOnlyStore = new OverlayLocalizationStore(LocalizationLoader.Empty, overlayPath);
        Assert.True(overlayOnlyStore.EntryCount > 0, "外挂词典应正常加载条目以供显示");
        Assert.Equal(0, overlayOnlyStore.OfficialBaseEntryCount);
        Assert.True(overlayOnlyStore.OverlayEntryCount > 0);
        Assert.False(overlayOnlyStore.HasOfficialBaseLoaded);
        Assert.Null(overlayOnlyStore.OfficialBaseSourcePath);

        var overlayOnlyRepo = Fx.Repo.CreateWithOverlay(localizationOverride: overlayOnlyStore);
        Assert.False(overlayOnlyRepo.HasLocalizationLoaded,
            "缺少官方 zh-CN.bytes 时，仅加载补缺型 custom_zh_overlay.json 绝不能触发 HasLocalizationLoaded 假阳性");
        Assert.Equal(0, overlayOnlyRepo.OfficialBaseLocalizationEntryCount);
        Assert.True(overlayOnlyRepo.OverlayLocalizationEntryCount > 0);

        var overlayOnlyPool = CardPool.FromRepository(
            overlayOnlyRepo,
            Fx.DataDir,
            validWhitelistOverride: Fx.CreateValidCardIdsCopy());
        Assert.False(overlayOnlyPool.ZhTranslationLoaded,
            "CardPool.FromRepository 必须遵循 repo.HasLocalizationLoaded，不得在仅加载外挂词典时误启 ZhTranslationLoaded 过滤");

        // 1. 验证原版物品池与事件池全部存活（历史 bug 会将 Vanessa 物品池杀到 0、事件池杀到 1）
        var vanessaItems = overlayOnlyPool.ShopItems("Vanessa");
        Assert.True(vanessaItems.Count >= 50, $"Vanessa 物品池不应被补缺词典误杀，实际仅剩 {vanessaItems.Count}");
        Assert.True(vanessaItems.Any(i => string.Equals(i.Size, "Medium", StringComparison.OrdinalIgnoreCase) &&
                                          string.Equals(i.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase)),
            "Vanessa 青铜中型物品池必须保持完整");

        var hourlyEvents = overlayOnlyPool.HourlyEncounters("Vanessa", "EventEncounter");
        Assert.True(hourlyEvents.Count >= 30, $"常规事件池不应被误杀，实际仅剩 {hourlyEvents.Count}");
        Assert.Contains(hourlyEvents, e => e.Id.Equals(MittelId, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(hourlyEvents, e => e.Id.Equals(JungleRuinsId, StringComparison.OrdinalIgnoreCase));

        // 2. 验证进入右槽事件（Obstacle Course）、中槽事件（Jungle Ruins）与中型商店（Mittel）全部正常发牌
        static RunState CreateDay1VanessaRun(CardPool pool, string id) => new()
        {
            RunId = id,
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 1,
            Hour = 2,
            RngSeed = 20260401,
        };

        var obstacleRun = CreateDay1VanessaRun(overlayOnlyPool, "b024_obstacle");
        var obstacleShop = new ShopEngine(obstacleRun, overlayOnlyPool, overlayOnlyRepo);
        obstacleShop.DealEncounterShelf(ObstacleCourseBronzeId);
        Assert.NotEmpty(obstacleRun.SelectionSet);

        var jungleRun = CreateDay1VanessaRun(overlayOnlyPool, "b024_jungle");
        var jungleShop = new ShopEngine(jungleRun, overlayOnlyPool, overlayOnlyRepo);
        jungleShop.DealEncounterShelf(JungleRuinsId);
        Assert.NotEmpty(jungleRun.SelectionSet);

        var mittelRun = CreateDay1VanessaRun(overlayOnlyPool, "b024_mittel");
        var mittelShop = new ShopEngine(mittelRun, overlayOnlyPool, overlayOnlyRepo);
        mittelShop.DealEncounterShelf(MittelId);
        Assert.NotEmpty(mittelRun.SelectionSet);
        foreach (string selId in mittelRun.SelectionSet)
        {
            var entry = mittelRun.Cards[selId];
            Assert.Equal(ECardType.Item, entry.Type);
            Assert.Equal(ECardSize.Medium, entry.Size);
        }
    }

    [Fact(DisplayName = "B024_TruncatedOrMismatchedZhBytesOnDisk_AutoDisablesWhitelistFilter")]
    public void B024_TruncatedOrMismatchedZhBytesOnDisk_AutoDisablesWhitelistFilter()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_b024_zh_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. 磁盘 zh-CN.bytes 仅含 50 条（低于健康基线 2000）→ 自动禁用白名单过滤
            string smallZhPath = Path.Combine(tempDir, "small-zh-CN.bytes");
            CreateSyntheticZhBytesDb(smallZhPath, entryCount: 50);

            var smallLoader = LocalizationLoader.Load(smallZhPath);
            Assert.True(smallLoader.IsFileBackedOfficialBase);
            Assert.Equal(50, smallLoader.OfficialBaseEntryCount);
            Assert.False(smallLoader.HasOfficialBaseLoaded);

            var smallRepo = Fx.Repo.CreateWithOverlay(localizationOverride: smallLoader);
            Assert.False(smallRepo.HasLocalizationLoaded);

            var smallPool = CardPool.FromRepository(smallRepo, Fx.DataDir, validWhitelistOverride: Fx.CreateValidCardIdsCopy());
            Assert.False(smallPool.ZhTranslationLoaded);
            Assert.True(smallPool.ShopItems("Vanessa").Count >= 50);

            // 2. 磁盘 zh-CN.bytes 条数 >= 2000，但全部是错配哈希（Always 物品命中率 < 50%）→ 自动禁用白名单过滤
            string mismatchedZhPath = Path.Combine(tempDir, "mismatched-zh-CN.bytes");
            CreateSyntheticZhBytesDb(mismatchedZhPath, entryCount: LocalizationLoader.HealthyOfficialEntryBaseline + 500);

            var mismatchedLoader = LocalizationLoader.Load(mismatchedZhPath);
            Assert.True(mismatchedLoader.HasOfficialBaseLoaded);

            var mismatchedRepo = Fx.Repo.CreateWithOverlay(localizationOverride: mismatchedLoader);
            Assert.False(mismatchedRepo.HasLocalizationLoaded,
                "磁盘 zh-CN.bytes 与当前 GameData.db 翻译严重失配（命中率 < 50%）时必须自动关闭中文白名单过滤");
            Assert.True(mismatchedRepo.OfficialZhAlwaysItemCoverage is < GameDataRepository.MinimumHealthyOfficialZhItemCoverage);

            var mismatchedPool = CardPool.FromRepository(mismatchedRepo, Fx.DataDir, validWhitelistOverride: Fx.CreateValidCardIdsCopy());
            Assert.False(mismatchedPool.ZhTranslationLoaded);
            Assert.True(mismatchedPool.ShopItems("Vanessa").Count >= 50);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact(DisplayName = "B024_SeverelyMismatchedAssetWhitelist_AutoDisablesWhitelistToPreventEmptyPools")]
    public void B024_SeverelyMismatchedAssetWhitelist_AutoDisablesWhitelistToPreventEmptyPools()
    {
        // 构造超过 500 条但完全不匹配当前 GameData.db 的失配白名单，模拟非 PTR/过期库与 PTR valid_card_ids.json 错配
        var bogusWhitelist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 600; i++)
            bogusWhitelist.Add(Guid.NewGuid().ToString());

        var pool = CardPool.FromRepository(Fx.Repo, Fx.DataDir, validWhitelistOverride: bogusWhitelist);
        Assert.False(pool.WhitelistEnabled, "资产白名单与 GameData.db 严重失配（命中率 < 50%）时应自动降级关闭");
        Assert.True(pool.ShopItems("Vanessa").Count >= 50);
        Assert.True(pool.HourlyEncounters("Vanessa", "EventEncounter").Count >= 30);
    }

    [Fact(DisplayName = "B024_ApplyRepositoryOverlay_SyncsZhTranslationLoadedAcrossHealthyAndMissingOfficialZh")]
    public void B024_ApplyRepositoryOverlay_SyncsZhTranslationLoadedAcrossHealthyAndMissingOfficialZh()
    {
        var pool = CardPool.FromRepository(Fx.Repo, Fx.DataDir, validWhitelistOverride: Fx.CreateValidCardIdsCopy());
        Assert.True(pool.ZhTranslationLoaded);

        string overlayPath = Path.Combine(Fx.DataDir, "translations", "custom_zh_overlay.json");
        var overlayOnlyRepo = Fx.Repo.CreateWithOverlay(
            localizationOverride: new OverlayLocalizationStore(LocalizationLoader.Empty, overlayPath));

        pool.ApplyRepositoryOverlay(overlayOnlyRepo);
        Assert.False(pool.ZhTranslationLoaded, "切换到缺失官库的仓库时，ApplyRepositoryOverlay 必须同步关闭 ZhTranslationLoaded");

        pool.ApplyRepositoryOverlay(Fx.Repo);
        Assert.True(pool.ZhTranslationLoaded, "切回健康官库后，ApplyRepositoryOverlay 必须同步恢复 ZhTranslationLoaded");
    }

    [Theory(DisplayName = "B024_SizeConstrainedMerchants_WhenPrimaryQueryForcedEmpty_FallbackStrictlyPreservesSize")]
    [InlineData(MittelId, 1, new[] { ECardSize.Medium })]
    [InlineData(AndeId, 1, new[] { ECardSize.Small })]
    [InlineData(PolId, 6, new[] { ECardSize.Large })]
    [InlineData(BarkunId, 4, new[] { ECardSize.Medium, ECardSize.Large })]
    [InlineData(QuixelId, 2, new[] { ECardSize.Small, ECardSize.Medium })]
    [InlineData(MidsworthId, 4, new[] { ECardSize.Small, ECardSize.Large })]
    public void B024_SizeConstrainedMerchants_WhenPrimaryQueryForcedEmpty_FallbackStrictlyPreservesSize(
        string merchantId,
        int day,
        ECardSize[] expectedSizes)
    {
        // 通过将本英雄全部匹配尺寸物品标记为已拥有 Diamond 满阶，强制让主路径 SpawnQueryEngine.SpawnCards 返回 0 件，
        // 精确触发 ShopEngine 的商人兜底链路（RunHeroShopFallbackPass / 跨职业兜底）。
        var allHeroItems = Fx.Pool.ShopItems("Vanessa");
        var ownedAllDiamond = new Dictionary<string, CardTier>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in allHeroItems)
            ownedAllDiamond[item.Id] = CardTier.Diamond;

        var run = new RunState
        {
            RunId = $"b024_fallback_{merchantId[..8]}",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = (uint)day,
            Hour = 2,
            RngSeed = 20260402,
        };
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
        shop.DealEncounterShelf(merchantId, isReroll: false, playerState: null, ownedMaxTiers: ownedAllDiamond);

        Assert.NotEmpty(run.SelectionSet);
        var allowedSet = new HashSet<ECardSize>(expectedSizes);
        foreach (string selId in run.SelectionSet)
        {
            var entry = run.Cards[selId];
            Assert.Equal(ECardType.Item, entry.Type);
            Assert.True(allowedSet.Contains(entry.Size),
                $"商人 {merchantId} 触发兜底后发出了违规尺寸物品：{entry.TemplateId}（Size={entry.Size}，允许={string.Join("/", expectedSizes)}）");
        }
    }

    [Fact(DisplayName = "B024_TagConstrainedMerchant_WhenPrimaryQueryForcedEmpty_FallbackPreservesTagConstraint")]
    public void B024_TagConstrainedMerchant_WhenPrimaryQueryForcedEmpty_FallbackPreservesTagConstraint()
    {
        var aila = Fx.Pool.OfType("EventEncounter")
            .FirstOrDefault(e => string.Equals(e.InternalName, "Aila", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(aila);

        var ownedAllDiamond = Fx.Pool.ShopItems("Vanessa")
            .ToDictionary(i => i.Id, _ => CardTier.Diamond, StringComparer.OrdinalIgnoreCase);

        var run = new RunState
        {
            RunId = "b024_fallback_aila",
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 1,
            Hour = 2,
            RngSeed = 20260403,
        };
        var shop = new ShopEngine(run, Fx.Pool, Fx.Repo);
        shop.DealEncounterShelf(aila!.Id, isReroll: false, playerState: null, ownedMaxTiers: ownedAllDiamond);

        Assert.NotEmpty(run.SelectionSet);
        foreach (string selId in run.SelectionSet)
        {
            var entry = run.Cards[selId];
            var tpl = Fx.Pool.Get(entry.TemplateId.ToString());
            Assert.NotNull(tpl);
            Assert.Contains("Weapon", tpl!.Tags, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void CreateSyntheticZhBytesDb(string dbPath, int entryCount)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using (var createCmd = conn.CreateCommand())
        {
            createCmd.CommandText = "CREATE TABLE translation (hash TEXT PRIMARY KEY, text TEXT)";
            createCmd.ExecuteNonQuery();
        }
        using var tx = conn.BeginTransaction();
        using var insertCmd = conn.CreateCommand();
        insertCmd.CommandText = "INSERT INTO translation (hash, text) VALUES ($h, $t)";
        var pHash = insertCmd.CreateParameter();
        pHash.ParameterName = "$h";
        var pText = insertCmd.CreateParameter();
        pText.ParameterName = "$t";
        insertCmd.Parameters.Add(pHash);
        insertCmd.Parameters.Add(pText);
        for (int i = 0; i < entryCount; i++)
        {
            pHash.Value = $"synthetic_hash_{i:D6}";
            pText.Value = $"合成词条_{i}";
            insertCmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
