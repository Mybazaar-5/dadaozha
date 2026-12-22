using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.TempoNet.Enums;
using BazaarServer.Accounts;
using BazaarServer.Advisor;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Planner;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 4 Phase 1 + Phase 2 服务端三大核心能力回归测试（p12-server）：
/// 1. 本地段位（Local Ranked Progression）：升降星 / Legend MMR / Bronze V 0 星封底 / 幂等防重 / 隐藏开关保进度 /
///    SQLite 列迁移与重启恢复 / .bazaarsave.zip 跨端备份还原 / RunEngine 仅标准无作弊对局结算；
/// 2. 全 1,241 张闪卡一键解锁与自动装备：默认关 / 动态并入零破坏真实开箱记录 / 单卡手工优先 / 关闭即平滑无损回退 /
///    GET &amp; POST /api/account/foil-skins + /api/account/local-rank 端到端 HTTP 契约与鉴权；
/// 3. 打野任务完成预览：全库 13 张战斗推进型任务卡识别 / 马克永恒火炬 75+ 灼烧 &amp; 生命导管 75+ 再生峰值预览 /
///    白板累积进度 / 背包保险箱 &amp; 古墓联动 / 无损追加采样合并 / 中文卡名本地化 / 无任务卡零开销 null 快路径。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave4Phase12ServerTests : IClassFixture<SharedGameDataFixture>, IDisposable
{
    private readonly SharedGameDataFixture _fx;
    private readonly string _tempRoot;

    // GameData.db 全库 13 张战斗推进型任务卡模板 ID
    private const string SafeTemplateId = "15a2cf7d-4e08-4358-8bd1-730919719023";
    private const string RadarDomeTemplateId = "48080618-333b-4628-af57-de57fbd2f7d4";
    private const string BlankSlateTemplateId = "4a5b6c7d-8e9f-0a1b-2c3d-4e5f6a7b8c9d";
    private const string TombOfAncientsTemplateId = "59965b1c-7250-4d19-90c7-490e75d7a396";
    private const string CauterizingBladeTemplateId = "61981752-7071-48fe-b7be-96a3e1c4653b";
    private const string CookingMalletTemplateId = "7d83c2f2-1971-4ec8-b730-9d12aec93d76";
    private const string LifeConduitTemplateId = "7f8e9d2c-1a3b-4c5d-6e7f-8a9b0c1d2e3f";
    private const string IdolOfDecayTemplateId = "8a9b0c1d-2e3f-4a5b-6c7d-8e9f0a1b2c3d";
    private const string EternalTorchTemplateId = "9b0c1d2e-3f4a-5b6c-7d8e-9f0a1b2c3d4e";
    private const string DarkstoneEngineTemplateId = "a8972bcd-6002-416e-8af2-944383898c30";
    private const string GiantLollipopTemplateId = "b0f345cb-a769-487d-9fd4-fa5fe130f8b9";
    private const string OrbitalPolisherTemplateId = "d619c665-1d58-46e8-828f-6e7e36a86a7d";
    private const string InFlightMealTemplateId = "e93df1d5-112d-41ef-9336-e784053d09be";

    // 非战斗型任务卡（用于负向验证）
    private const string AtlasTemplateId = "03842226-6605-466f-9ea3-a8a2dbea67e1";
    private const string BasketTemplateId = "30da8c8f-4252-4ab7-848a-eaede3922266";
    private const string HammerTemplateId = "f8dd1239-f4a3-4bca-b975-2125906e7fcb";

    public Wave4Phase12ServerTests(SharedGameDataFixture fx)
    {
        _fx = fx;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_wave4_p12_srv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private string CreateDbPath(string name)
    {
        string dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "bazaar.db");
    }

    // =========================================================================
    // 1. 本地段位（Local Ranked Progression）：升降星、MMR、持久化、隐藏与存档备份
    // =========================================================================

    [Fact]
    public void LocalRank_ProgressionMath_StarsDivisionsLegendAndBronzeFloor()
    {
        // 对齐原版 ERank 枚举值：0=Bronze, 1=Silver, 2=Gold, 3=Diamond, 4=Legendary
        Assert.Equal(0, (int)ERank.Bronze);
        Assert.Equal(1, (int)ERank.Silver);
        Assert.Equal(2, (int)ERank.Gold);
        Assert.Equal(3, (int)ERank.Diamond);
        Assert.Equal(4, (int)ERank.Legendary);

        // Bronze V 0 星封底：0-3 胜扣星不跌穿 0
        var floor = AccountStore.StepLocalRank(0, 5, 0, 1500, victories: 2);
        Assert.Equal((0, 5, 0, 1500), floor);

        // 4-5 胜保星 (+0)
        var hold = AccountStore.StepLocalRank(0, 5, 2, 1500, victories: 5);
        Assert.Equal((0, 5, 2, 1500), hold);

        // 6-7 胜 +1 星，8-9 胜 +2 星，10+ 胜 +3 星，满 5 星进级
        var plus1 = AccountStore.StepLocalRank(0, 5, 2, 1500, victories: 7);
        Assert.Equal((0, 5, 3, 1500), plus1);

        var divUp = AccountStore.StepLocalRank(0, 5, 3, 1500, victories: 9); // +2 -> 5 -> Bronze IV 0★
        Assert.Equal((0, 4, 0, 1500), divUp);

        var overflow = AccountStore.StepLocalRank(0, 5, 4, 1500, victories: 10); // +3 -> Bronze IV 2★
        Assert.Equal((0, 4, 2, 1500), overflow);

        // 跨大段晋级：Bronze I 4★ + 1 -> Silver V 0★
        var toSilver = AccountStore.StepLocalRank(0, 1, 4, 1500, victories: 6);
        Assert.Equal((1, 5, 0, 1500), toSilver);

        // 跨大段晋级至 Legend：Diamond I 4★ + 1 -> Legend(4), Division=1, Points=0, Rating=1500
        var toLegend = AccountStore.StepLocalRank(3, 1, 4, 1500, victories: 6);
        Assert.Equal((4, 1, 0, 1500), toLegend);

        // 掉星回退：Bronze IV 0★ -1 -> Bronze V 4★；Silver V 0★ -1 -> Bronze I 4★
        Assert.Equal((0, 5, 4, 1500), AccountStore.StepLocalRank(0, 4, 0, 1500, victories: 3));
        Assert.Equal((0, 1, 4, 1500), AccountStore.StepLocalRank(1, 5, 0, 1500, victories: 0));

        // Legend MMR 增减：-25 / +0 / +15 / +30 / +45
        Assert.Equal((4, 1, 0, 1475), AccountStore.StepLocalRank(4, 1, 0, 1500, victories: 1));
        Assert.Equal((4, 1, 0, 1500), AccountStore.StepLocalRank(4, 1, 0, 1500, victories: 4));
        Assert.Equal((4, 1, 0, 1515), AccountStore.StepLocalRank(4, 1, 0, 1500, victories: 7));
        Assert.Equal((4, 1, 0, 1530), AccountStore.StepLocalRank(4, 1, 0, 1500, victories: 9));
        Assert.Equal((4, 1, 0, 1545), AccountStore.StepLocalRank(4, 1, 0, 1500, victories: 10));
    }

    [Fact]
    public void LocalRank_PersistenceIdempotencyHideToggle_AndSaveBackupRoundTrip()
    {
        string dbPath = CreateDbPath("local_rank_persist");
        string stateDir = Path.GetDirectoryName(dbPath)!;

        // 阶段 1：写入段位、验证 RunId 幂等与隐藏开关不丢失进度
        using (var db = new Persistence(dbPath))
        using (var accounts = new AccountStore(db))
        {
            var acc = accounts.GetOrCreateByName("RankTester");
            var init = accounts.GetLocalRankSnapshot(acc);
            Assert.Equal(0, init.Tier);
            Assert.Equal(5, init.Division);
            Assert.Equal(0, init.RankPoints);
            Assert.Equal(1500, init.Rating);
            Assert.True(init.DisplayEnabled);

            // 10 胜 (+3★) + 10 胜 (+3★) -> Bronze IV 1★
            var r1 = accounts.ApplyLocalRankForCompletedRun(acc, "run_rank_1", victories: 10);
            Assert.True(r1.Applied);
            Assert.Equal(3, r1.After.RankPoints);

            // 同 RunId 重复结算必须幂等拒绝
            var dup = accounts.ApplyLocalRankForCompletedRun(acc, "run_rank_1", victories: 10);
            Assert.False(dup.Applied);
            Assert.Equal(3, dup.After.RankPoints);

            var r2 = accounts.ApplyLocalRankForCompletedRun(acc, "run_rank_2", victories: 10);
            Assert.True(r2.Applied);
            Assert.Equal(0, r2.After.Tier);
            Assert.Equal(4, r2.After.Division);
            Assert.Equal(1, r2.After.RankPoints);

            // 开启展示 -> PlayerRankDto 暴露真实段位
            var shownDto = TempoNetEndpoints.BuildPlayerRankDto(acc, accounts, seasonId: 2);
            Assert.Equal(0, shownDto.Rank);
            Assert.Equal(4, shownDto.Division);
            Assert.Equal(1, shownDto.RankPoints);

            // 关闭展示 -> PlayerRankDto 安全隐藏，但后台仍继续累计进度
            accounts.UpdateLocalRankSettings(acc, displayEnabled: false);
            var hiddenDto = TempoNetEndpoints.BuildPlayerRankDto(acc, accounts, seasonId: 2);
            Assert.Equal(0, hiddenDto.Rank);
            Assert.Equal(1, hiddenDto.Division);
            Assert.Equal(0, hiddenDto.RankPoints);
            Assert.Equal(0, hiddenDto.Rating);

            // 隐藏态下再打一局 8 胜 (+2★) -> 后台累进至 Bronze IV 3★
            var r3 = accounts.ApplyLocalRankForCompletedRun(acc, "run_rank_3", victories: 8);
            Assert.True(r3.Applied);
            Assert.Equal(4, r3.After.Division);
            Assert.Equal(3, r3.After.RankPoints);
            Assert.False(r3.After.DisplayEnabled);
        }

        // 阶段 2：重开 SQLite + AccountStore 验证持久化存活，并做 .bazaarsave.zip 导出导入往返校验
        using (var db2 = new Persistence(dbPath))
        using (var accounts2 = new AccountStore(db2))
        {
            var reloaded = accounts2.FindByUsername("RankTester");
            Assert.NotNull(reloaded);
            var snap = accounts2.GetLocalRankSnapshot(reloaded!);
            Assert.Equal(0, snap.Tier);
            Assert.Equal(4, snap.Division);
            Assert.Equal(3, snap.RankPoints);
            Assert.Equal(1500, snap.Rating);
            Assert.False(snap.DisplayEnabled);

            // 重新开启展示立即恢复显示 Bronze IV 3★
            accounts2.UpdateLocalRankSettings(reloaded!, displayEnabled: true);
            var shownAgain = TempoNetEndpoints.BuildPlayerRankDto(reloaded!, accounts2, seasonId: 2);
            Assert.Equal(4, shownAgain.Division);
            Assert.Equal(3, shownAgain.RankPoints);

            // 同时开启全闪卡开关一并测备份往返
            accounts2.UpdateFoilSkinPreferences(reloaded!, unlockAllFoilCardSkins: true, autoEquipAllFoilSkins: true);

            var rules = new PlayerRuleStore(db2, modHost: null);
            var backupSvc = new AccountSaveBackupService(db2, accounts2, rules);
            var exported = backupSvc.ExportAccountBackupZip(reloaded!, sourcePlatform: "test");

            var target = accounts2.GetOrCreateByName("RankImportTarget");
            var imp = backupSvc.ImportAccountBackupZip(target, exported.ZipBytes, stateDir: stateDir);
            Assert.True(imp.Ok, imp.Message);

            var importedRank = accounts2.GetLocalRankSnapshot(target);
            Assert.Equal(0, importedRank.Tier);
            Assert.Equal(4, importedRank.Division);
            Assert.Equal(3, importedRank.RankPoints);
            Assert.Equal(1500, importedRank.Rating);
            Assert.True(importedRank.DisplayEnabled);

            var importedFoil = accounts2.GetFoilSkinPreferences(target);
            Assert.True(importedFoil.UnlockAllFoilCardSkins);
            Assert.True(importedFoil.AutoEquipAllFoilSkins);
        }
    }

    [Fact]
    public void LocalRank_RunEngineEndOfRun_OnlyAppliesToStandardNonCheatRuns()
    {
        string dbPath = CreateDbPath("run_engine_rank");
        using var db = new Persistence(dbPath);
        using var accounts = new AccountStore(db);
        var acc = accounts.GetOrCreateByName("RunRankHero");

        var buildResultMethod = typeof(RunEngine).GetMethod(
            "BuildCompleteRunResult",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(buildResultMethod);

        RunEngine CreateEngine(string runId, uint victories, CustomRunRuleSet? customRules = null)
        {
            var run = new RunState
            {
                RunId = runId,
                AccountId = acc.AccountId.ToString("D"),
                Username = acc.Username,
                GameModeId = _fx.Pool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Ranked,
                Day = 10,
                Hour = 6,
                Victories = victories,
                Defeats = 0,
                State = ERunState.EndRunVictory,
                CustomRules = customRules ?? new CustomRunRuleSet(),
            };
            return new RunEngine(
                run,
                _fx.Pool,
                _fx.Monsters,
                _fx.LevelUps,
                _fx.Mode,
                _fx.Repo,
                _fx.Ghosts,
                accounts: accounts,
                db: db);
        }

        // 1. 沙盒局（SandboxLab）10 胜 -> 不计本地段位
        var sandboxEngine = CreateEngine("run_sandbox_10w", 10, new CustomRunRuleSet { SpecialModeId = ESpecialModeId.SandboxLab });
        buildResultMethod!.Invoke(sandboxEngine, [true, false, 10]);
        Assert.Equal(0, accounts.GetLocalRankSnapshot(acc).RankPoints);

        // 2. 作弊/改数值规则（开局 999 金币）10 胜 -> 不计本地段位
        var cheatEngine = CreateEngine("run_cheat_10w", 10, new CustomRunRuleSet { StartingGold = 999 });
        buildResultMethod.Invoke(cheatEngine, [true, false, 10]);
        Assert.Equal(0, accounts.GetLocalRankSnapshot(acc).RankPoints);

        // 3. 标准局主动放弃（isConceded = true）-> 不计本地段位
        var concedeEngine = CreateEngine("run_concede_10w", 10, new CustomRunRuleSet());
        buildResultMethod.Invoke(concedeEngine, [false, true, 10]);
        Assert.Equal(0, accounts.GetLocalRankSnapshot(acc).RankPoints);

        // 4. 标准无作弊局自然 10 胜完赛 -> 正常 +3★（Bronze V 3★）
        var stdEngine = CreateEngine("run_standard_10w", 10, new CustomRunRuleSet());
        buildResultMethod.Invoke(stdEngine, [true, false, 10]);
        var afterStd = accounts.GetLocalRankSnapshot(acc);
        Assert.Equal(0, afterStd.Tier);
        Assert.Equal(5, afterStd.Division);
        Assert.Equal(3, afterStd.RankPoints);
    }

    // =========================================================================
    // 2. 全 1,241 张闪卡一键解锁与自动装备（默认关、无损回退、手工优先）
    // =========================================================================

    [Fact]
    public void FoilSkins_UnlockAndAutoEquip_NonDestructiveRollbackAndManualPriority()
    {
        string dbPath = CreateDbPath("foil_skins_core");
        using var db = new Persistence(dbPath);
        using var accounts = new AccountStore(db);
        var acc = accounts.GetOrCreateByName("FoilCollector");

        // 取 2 张真实存在且在 valid_collectible_ids.json 白名单内的 card_skin GUID
        const string skin1 = "29af3aaf-b014-be64-59c7-eb5cafba6cfd"; // Jabalian Recurve Bow
        const string skin2 = "3766432c-8012-0b64-b90f-90bf01b17d84"; // YLW-M4NT1S
        string norm1 = AccountStore.NormalizeCollectibleId(skin1);
        string norm2 = AccountStore.NormalizeCollectibleId(skin2);

        // 模拟玩家真实开箱获得了 2 张闪卡，并手动给 Vanessa 装备了 skin2
        accounts.GrantOwnedCollectibles(acc, [skin1, skin2]);
        accounts.EquipCollectible(acc, "Vanessa", skin2, "card_skin");

        // 1. 默认关闭态：保留原版开箱收集体验
        var defaultPrefs = accounts.GetFoilSkinPreferences(acc);
        Assert.False(defaultPrefs.UnlockAllFoilCardSkins);
        Assert.False(defaultPrefs.AutoEquipAllFoilSkins);

        var (total0, owned0, opened0) = TempoNetEndpoints.GetFoilCardSkinCounts(acc, accounts, _fx.Repo);
        Assert.Equal(1303, total0);
        Assert.Equal(2, owned0);
        Assert.Equal(2, opened0);

        var baseGuids = TempoNetEndpoints.GetEffectiveOwnedCollectionGuids(acc, accounts, _fx.Repo);
        Assert.Contains(Guid.Parse(skin1), baseGuids);
        Assert.Contains(Guid.Parse(skin2), baseGuids);
        Assert.True(baseGuids.Length < 1000, $"默认关闭全闪卡时不应提前解锁全部 1,241 张闪卡，实际={baseGuids.Length}");

        var baseLoadout = TempoNetEndpoints.BuildEffectiveHeroLoadoutsResponse(acc, accounts, _fx.Repo);
        var vanessaBase = baseLoadout.loadouts.Single(l => l.heroId == "Vanessa");
        Assert.Single(vanessaBase.cardSkinIds);
        Assert.Equal(norm2, vanessaBase.cardSkinIds[0]);

        // 2. 开启一键解锁全闪卡（未开自动装备）：动态并入全部 1,241 张，不污染真实开箱集合
        accounts.UpdateFoilSkinPreferences(acc, unlockAllFoilCardSkins: true, autoEquipAllFoilSkins: false);
        var (total1, owned1, opened1) = TempoNetEndpoints.GetFoilCardSkinCounts(acc, accounts, _fx.Repo);
        Assert.Equal(1303, total1);
        Assert.Equal(1303, owned1);
        Assert.Equal(2, opened1);
        Assert.Equal(2, accounts.GetOpenedCardSkinIds(acc).Count);

        var unlockedGuids = TempoNetEndpoints.GetEffectiveOwnedCollectionGuids(acc, accounts, _fx.Repo);
        Assert.True(unlockedGuids.Length >= baseGuids.Length + 1239,
            $"开启全闪卡后应动态并入剩余 1,239 张闪卡，before={baseGuids.Length}, after={unlockedGuids.Length}");

        // 未开自动装备时英雄配装仍仅含手工项
        var unlockedNoAutoLoadout = TempoNetEndpoints.BuildEffectiveHeroLoadoutsResponse(acc, accounts, _fx.Repo);
        Assert.Single(unlockedNoAutoLoadout.loadouts.Single(l => l.heroId == "Vanessa").cardSkinIds);
        Assert.Equal(1303, unlockedNoAutoLoadout.collection.cardSkinIds.Length);

        // 3. 开启自动装备全闪卡：全 1,241 张闪卡自动生效，且玩家手工单卡替换项保持第 0 位最高优先
        accounts.UpdateFoilSkinPreferences(acc, autoEquipAllFoilSkins: true);
        var autoLoadout = TempoNetEndpoints.BuildEffectiveHeroLoadoutsResponse(acc, accounts, _fx.Repo);
        var vanessaAuto = autoLoadout.loadouts.Single(l => l.heroId == "Vanessa");
        Assert.Equal(1303, vanessaAuto.cardSkinIds.Length);
        Assert.Equal(norm2, vanessaAuto.cardSkinIds[0]);

        // 4. 单独关闭全闪卡解锁（保留自动装备）：收藏平滑回退至原本真实开出的 2 张闪卡，自动装备继续保持开启并自动装备这 2 张真实拥有的闪卡
        accounts.UpdateFoilSkinPreferences(acc, unlockAllFoilCardSkins: false);
        var autoOnlyPrefs = accounts.GetFoilSkinPreferences(acc);
        Assert.False(autoOnlyPrefs.UnlockAllFoilCardSkins);
        Assert.True(autoOnlyPrefs.AutoEquipAllFoilSkins);

        var (total2, owned2, opened2) = TempoNetEndpoints.GetFoilCardSkinCounts(acc, accounts, _fx.Repo);
        Assert.Equal(1303, total2);
        Assert.Equal(2, owned2);
        Assert.Equal(2, opened2);

        var revertedGuids = TempoNetEndpoints.GetEffectiveOwnedCollectionGuids(acc, accounts, _fx.Repo);
        Assert.Equal(baseGuids.Length, revertedGuids.Length);
        Assert.Contains(Guid.Parse(skin1), revertedGuids);
        Assert.Contains(Guid.Parse(skin2), revertedGuids);

        var autoOnlyLoadout = TempoNetEndpoints.BuildEffectiveHeroLoadoutsResponse(acc, accounts, _fx.Repo);
        var vanessaAutoOnly = autoOnlyLoadout.loadouts.Single(l => l.heroId == "Vanessa");
        Assert.Equal(2, vanessaAutoOnly.cardSkinIds.Length);
        Assert.Equal(norm2, vanessaAutoOnly.cardSkinIds[0]);
        Assert.Contains(norm1, vanessaAutoOnly.cardSkinIds);

        // 5. 再关闭自动装备闪卡：配装平滑无损回退至原本的手工单卡配置
        accounts.UpdateFoilSkinPreferences(acc, autoEquipAllFoilSkins: false);
        var revertedPrefs = accounts.GetFoilSkinPreferences(acc);
        Assert.False(revertedPrefs.UnlockAllFoilCardSkins);
        Assert.False(revertedPrefs.AutoEquipAllFoilSkins);

        var revertedLoadout = TempoNetEndpoints.BuildEffectiveHeroLoadoutsResponse(acc, accounts, _fx.Repo);
        var vanessaReverted = revertedLoadout.loadouts.Single(l => l.heroId == "Vanessa");
        Assert.Single(vanessaReverted.cardSkinIds);
        Assert.Equal(norm2, vanessaReverted.cardSkinIds[0]);
    }

    [Fact]
    public async Task AccountPreferencesEndpoints_HttpEndToEnd_LocalRankAndFoilSkinsAndPlayerRanksMe()
    {
        string dbPath = CreateDbPath("http_prefs");
        using var db = new Persistence(dbPath);
        using var accounts = new AccountStore(db);
        var sessions = new SessionStore();
        var plannerSessions = new PlannerSessionStore();

        var player = accounts.GetOrCreateByName("PrefsHttpUser");
        accounts.ApplyLocalRankForCompletedRun(player, "http_run_1", victories: 10); // Bronze V 3★
        accounts.GrantOwnedCollectibles(player, ["29af3aaf-b014-be64-59c7-eb5cafba6cfd"]);

        var lockedAcc = accounts.GetOrCreateByName("LockedPrefsUser");
        lockedAcc.AuthSecretHash = "v1:60000:00112233445566778899aabbccddeeff:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        accounts.SaveAccount(lockedAcc);

        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(accounts);
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton(plannerSessions);
        builder.Services.AddSingleton(_fx.Repo);

        await using var app = builder.Build();
        TempoNetEndpoints.Map(app);
        AccountPreferencesEndpoints.Map(app);
        await app.StartAsync();

        string baseUrl = app.Urls.First().TrimEnd('/');
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

        // 1. 错误 Bearer 必须 401（绝不降级到回环免密）
        using (var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/account/local-rank"))
        {
            badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "bad_token_123");
            var badResp = await http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        // 2. 带口令保护的账号禁止仅凭 X-Username 绕过
        using (var lockedReq = new HttpRequestMessage(HttpMethod.Get, "/api/account/foil-skins"))
        {
            lockedReq.Headers.TryAddWithoutValidation("X-Username", "LockedPrefsUser");
            var lockedResp = await http.SendAsync(lockedReq);
            Assert.Equal(HttpStatusCode.Unauthorized, lockedResp.StatusCode);
        }

        // 3. GET /api/account/local-rank + GET /api/PlayerRanks/me 一致校验
        using (var rankReq = new HttpRequestMessage(HttpMethod.Get, "/api/account/local-rank"))
        {
            rankReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(rankReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("tier").GetInt32());
            Assert.Equal(5, doc.RootElement.GetProperty("division").GetInt32());
            Assert.Equal(3, doc.RootElement.GetProperty("rankPoints").GetInt32());
            Assert.Equal(1500, doc.RootElement.GetProperty("rating").GetInt32());
            Assert.True(doc.RootElement.GetProperty("displayEnabled").GetBoolean());
            Assert.Contains("3/5", doc.RootElement.GetProperty("label").GetString());
        }

        using (var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/PlayerRanks/me"))
        {
            meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(meReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(5, doc.RootElement.GetProperty("Division").GetInt32());
            Assert.Equal(3, doc.RootElement.GetProperty("RankPoints").GetInt32());
        }

        // 4. POST /api/account/local-rank 关闭展示 -> /api/PlayerRanks/me 隐藏段位；再 reset -> 归零
        using (var hideReq = new HttpRequestMessage(HttpMethod.Post, "/api/account/local-rank")
        {
            Content = new StringContent("{\"displayEnabled\":false}", Encoding.UTF8, "application/json"),
        })
        {
            hideReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(hideReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("displayEnabled").GetBoolean());
            Assert.Equal(3, doc.RootElement.GetProperty("rankPoints").GetInt32());
        }

        using (var hiddenMeReq = new HttpRequestMessage(HttpMethod.Get, "/api/PlayerRanks/me"))
        {
            hiddenMeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(hiddenMeReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("RankPoints").GetInt32());
        }

        using (var resetReq = new HttpRequestMessage(HttpMethod.Post, "/api/account/local-rank")
        {
            Content = new StringContent("{\"reset\":true,\"displayEnabled\":true}", Encoding.UTF8, "application/json"),
        })
        {
            resetReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(resetReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("rankPoints").GetInt32());
            Assert.Equal(5, doc.RootElement.GetProperty("division").GetInt32());
            Assert.True(doc.RootElement.GetProperty("displayEnabled").GetBoolean());
        }

        // 5. GET/POST /api/account/foil-skins (equipAll / unequipAll / unlock=false)
        using (var fGet = new HttpRequestMessage(HttpMethod.Get, "/api/account/foil-skins"))
        {
            fGet.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(fGet);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("unlockAllFoilCardSkins").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("autoEquipAllFoilSkins").GetBoolean());
            Assert.Equal(1303, doc.RootElement.GetProperty("totalFoilCardSkins").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("ownedFoilCardSkins").GetInt32());
        }

        using (var fEquip = new HttpRequestMessage(HttpMethod.Post, "/api/account/foil-skins")
        {
            Content = new StringContent("{\"equipAll\":true}", Encoding.UTF8, "application/json"),
        })
        {
            fEquip.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(fEquip);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("unlockAllFoilCardSkins").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("autoEquipAllFoilSkins").GetBoolean());
            Assert.Equal(1303, doc.RootElement.GetProperty("ownedFoilCardSkins").GetInt32());
        }

        // 校验 /api/Loadouts/me 下发 1,241 张闪卡
        using (var loadoutsReq = new HttpRequestMessage(HttpMethod.Get, "/api/Loadouts/me"))
        {
            loadoutsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(loadoutsReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var vanessa = doc.RootElement.GetProperty("loadouts").EnumerateArray()
                .First(x => x.GetProperty("heroId").GetString() == "Vanessa");
            Assert.Equal(1303, vanessa.GetProperty("cardSkinIds").GetArrayLength());
        }

        // unequipAll=true 仅关闭自动装备，保留解锁
        using (var fUnequip = new HttpRequestMessage(HttpMethod.Post, "/api/account/foil-skins")
        {
            Content = new StringContent("{\"unequipAll\":true}", Encoding.UTF8, "application/json"),
        })
        {
            fUnequip.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(fUnequip);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("unlockAllFoilCardSkins").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("autoEquipAllFoilSkins").GetBoolean());
        }

        // unlockAllFoilCardSkins=false 彻底无损回退至原本的 1 张闪卡
        using (var fOff = new HttpRequestMessage(HttpMethod.Post, "/api/account/foil-skins")
        {
            Content = new StringContent("{\"unlockAllFoilCardSkins\":false}", Encoding.UTF8, "application/json"),
        })
        {
            fOff.Headers.Authorization = new AuthenticationHeaderValue("Bearer", player.AccessToken);
            var resp = await http.SendAsync(fOff);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("unlockAllFoilCardSkins").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("ownedFoilCardSkins").GetInt32());
        }
    }

    // =========================================================================
    // 3. 打野任务完成预览（全 13 张战斗任务卡、火炬/导管峰值、白板累积、无任务零开销）
    // =========================================================================

    [Fact]
    public void MonsterQuestPreview_RecognizesAll13CombatQuestCards_AndZeroOverheadWhenNoQuests()
    {
        var repo = _fx.Repo;

        string[] all13CombatQuestTemplateIds =
        [
            SafeTemplateId,
            RadarDomeTemplateId,
            BlankSlateTemplateId,
            TombOfAncientsTemplateId,
            CauterizingBladeTemplateId,
            CookingMalletTemplateId,
            LifeConduitTemplateId,
            IdolOfDecayTemplateId,
            EternalTorchTemplateId,
            DarkstoneEngineTemplateId,
            GiantLollipopTemplateId,
            OrbitalPolisherTemplateId,
            InFlightMealTemplateId,
        ];

        foreach (string tid in all13CombatQuestTemplateIds)
        {
            var tpl = repo.GetCard(tid);
            Assert.NotNull(tpl);

            var board = new PlayerState("p1", "Tester", "Mak", 1000, 20, 0, 10, 0);
            board.Hand.TryAddAuto(new CardInstance(tpl!, CardTier.Bronze, instanceId: "q_" + tid[..8]));
            var specs = CombatAnalyticsEngine.CollectUnfinishedCombatQuests(board, repo);
            Assert.NotNull(specs);
            Assert.NotEmpty(specs!);

            if (tid is EternalTorchTemplateId or LifeConduitTemplateId or IdolOfDecayTemplateId)
            {
                var threshold = Assert.Single(specs!, s => s.IsAttributeThreshold);
                Assert.Equal(75.0, threshold.TargetValue);
            }
            else if (tid == SafeTemplateId)
            {
                var safeSpec = Assert.Single(specs!);
                Assert.True(safeSpec.IsPveWinFightEnded);
                Assert.Equal(3.0, safeSpec.TargetValue);
            }
        }

        // 负向校验：仅含局外任务卡（Atlas / Basket / Hammer）或普通无任务物品 -> 返回 null 零开销
        var nonCombatBoard = new PlayerState("p1", "Tester", "Pygmalien", 1000, 20, 0, 10, 0);
        foreach (string tid in new[] { AtlasTemplateId, BasketTemplateId, HammerTemplateId })
        {
            var tpl = repo.GetCard(tid);
            Assert.NotNull(tpl);
            nonCombatBoard.Hand.TryAddAuto(new CardInstance(tpl!, CardTier.Bronze, instanceId: "nc_" + tid[..8]));
        }
        Assert.Null(CombatAnalyticsEngine.CollectUnfinishedCombatQuests(nonCombatBoard, repo));

        var dummyMonster = new PlayerState("m1", "Training Slime", HeroNames.Common, 200, 20, 0, 10, 0) { IsMonster = true };
        dummyMonster.PrepareForCombat();
        var noQuestRes = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            nonCombatBoard,
            [MonsterChoiceInput.FromPlayerState("m1", "Training Slime", dummyMonster)],
            new MonsterAnalysisOptions { SampleCount = 10, BaseSeed = 777 });
        Assert.Single(noQuestRes.Choices);
        Assert.Null(noQuestRes.Choices[0].QuestPreviews);
        Assert.Null(AdvisorService.ToQuestPreviewDtos(noQuestRes.Choices[0].QuestPreviews, repo));
    }

    [Fact]
    public void MonsterQuestPreview_EternalTorchAndLifeConduitPeak_BlankSlateAndSafeAndTomb_AndLocalization()
    {
        var repo = _fx.Repo;
        var torchTpl = repo.GetCard(EternalTorchTemplateId)!;
        var conduitTpl = repo.GetCard(LifeConduitTemplateId)!;
        var blankSlateTpl = repo.GetCard(BlankSlateTemplateId)!;
        var safeTpl = repo.GetCard(SafeTemplateId)!;
        var tombTpl = repo.GetCard(TombOfAncientsTemplateId)!;

        // 辅助合成增益技能：开战时（TTriggerOnFightStarted）给己方手牌所有物品施加指定属性临时加成，精确验证峰值捕捉与阈值判定
        static CardTemplate CreateCombatStartAttrBuffSkill(string id, string attrType, double amount)
        {
            string json = $$"""
            {
              "Id": "{{id}}",
              "Type": "Skill",
              "Size": "Medium",
              "StartingTier": "Bronze",
              "InternalName": "TestQuestBuff_{{attrType}}",
              "Localization": { "Title": { "Text": "Test Buff {{attrType}}" } },
              "Tiers": { "Bronze": { "Attributes": {}, "AbilityIds": ["0"], "AuraIds": [], "TooltipIds": [] } },
              "Abilities": {
                "0": {
                  "Id": "0",
                  "Trigger": { "$type": "TTriggerOnFightStarted" },
                  "Action": {
                    "$type": "TActionCardModifyAttribute",
                    "Target": { "$type": "TTargetCardSection", "TargetSection": "SelfHand", "ExcludeSelf": false },
                    "AttributeType": "{{attrType}}",
                    "Operation": "Add",
                    "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
                    "Value": { "$type": "TFixedValue", "Value": {{amount}} }
                  }
                }
              }
            }
            """;
            return JsonSerializer.Deserialize<CardTemplate>(json, GameDatabaseLoader.JsonOptions)!;
        }

        // ── 场景 A：永恒火炬（当前 60 火）+ 战中 +24 火 → 峰值 84/75（100% 完成）+ 白板（19/20 灼烧）+ 背包古墓（0/1）+ 背包保险箱（2/3）──
        var boardPass = new PlayerState("p1", "MakTester", "Mak", 2500, 20, 0, 10, 0) { Day = 5, Hour = 2 };
        var torchPass = new CardInstance(torchTpl, CardTier.Bronze, instanceId: "torch_pass");
        torchPass.PermanentAdd["BurnApplyAmount"] = 58; // Bronze 基础 2 + 58 = 60 (< 75)
        boardPass.Hand.TryAddAuto(torchPass);

        var blankSlate = new CardInstance(blankSlateTpl, CardTier.Bronze, instanceId: "blank_slate_1");
        blankSlate.QuestProgress["Quest_3"] = 19; // Burn 19/20（差 1 次灼烧即完成）
        boardPass.Hand.TryAddAuto(blankSlate);

        var safeInStash = new CardInstance(safeTpl, CardTier.Bronze, instanceId: "safe_stash_1");
        safeInStash.QuestProgress["Quest_1"] = 2; // 击败野怪 2/3（赢本场即完成）
        boardPass.Stash.TryAddAuto(safeInStash);

        var tombInStash = new CardInstance(tombTpl, CardTier.Bronze, instanceId: "tomb_stash_1");
        boardPass.Stash.TryAddAuto(tombInStash);

        boardPass.Skills.Add(new CardInstance(
            CreateCombatStartAttrBuffSkill("test_burn_buff_24", "BurnApplyAmount", 24),
            CardTier.Bronze,
            instanceId: "skill_burn_24"));

        // 血量适中的野怪（可让火炬开出第一炮灼烧并被灼烧击杀，确保 Safe 赢下 PvE）
        var monsterPass = new PlayerState("m_mid", "Mid Monster", HeroNames.Common, 300, 20, 0, 10, 0) { IsMonster = true };
        monsterPass.PrepareForCombat();

        var resPass = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            boardPass,
            [MonsterChoiceInput.FromPlayerState("m_mid", "Mid Monster", monsterPass)],
            new MonsterAnalysisOptions { SampleCount = 10, BaseSeed = 2026 });

        var choicePass = Assert.Single(resPass.Choices);
        Assert.NotNull(choicePass.QuestPreviews);

        var torchPreview = Assert.Single(choicePass.QuestPreviews!, q => q.CardInstanceId == "torch_pass");
        Assert.True(torchPreview.IsAttributeThreshold);
        Assert.Equal(60.0, torchPreview.CurrentValue);
        Assert.Equal(75.0, torchPreview.TargetValue);
        Assert.True(torchPreview.ProjectedValue >= 84.0, $"永恒火炬峰值应达到 >=84，实际={torchPreview.ProjectedValue}");
        Assert.Equal(100.0, torchPreview.CompletionRatePct);
        Assert.True(torchPreview.LikelyCompletes);

        var blankBurnPreview = Assert.Single(choicePass.QuestPreviews!, q => q.CardInstanceId == "blank_slate_1" && q.QuestKey == "Quest_3");
        Assert.Equal(19.0, blankBurnPreview.CurrentValue);
        Assert.Equal(20.0, blankBurnPreview.TargetValue);
        Assert.True(blankBurnPreview.ProjectedValue >= 20.0);
        Assert.Equal(100.0, blankBurnPreview.CompletionRatePct);
        Assert.True(blankBurnPreview.LikelyCompletes);

        var safePreview = Assert.Single(choicePass.QuestPreviews!, q => q.CardInstanceId == "safe_stash_1");
        Assert.Equal(2.0, safePreview.CurrentValue);
        Assert.Equal(3.0, safePreview.ProjectedValue);
        Assert.Equal(3.0, safePreview.TargetValue);
        Assert.Equal(100.0, safePreview.CompletionRatePct);
        Assert.True(safePreview.LikelyCompletes);

        var tombPreview = Assert.Single(choicePass.QuestPreviews!, q => q.CardInstanceId == "tomb_stash_1" && q.QuestKey == "Quest_1");
        Assert.Equal(100.0, tombPreview.CompletionRatePct);
        Assert.True(tombPreview.LikelyCompletes);

        // 追加采样无损合并校验（10 + 10 = 20 场）
        var resMore = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            boardPass,
            [MonsterChoiceInput.FromPlayerState("m_mid", "Mid Monster", monsterPass)],
            new MonsterAnalysisOptions { SampleCount = 10, SeedOffset = 10, BaseSeed = 2026 });
        var merged = CombatAnalyticsEngine.MergeMonsterSamples(choicePass, resMore.Choices[0]);
        Assert.Equal(20, merged.SampleCount);
        Assert.NotNull(merged.QuestPreviews);
        var mergedTorch = Assert.Single(merged.QuestPreviews!, q => q.CardInstanceId == "torch_pass");
        Assert.Equal(100.0, mergedTorch.CompletionRatePct);
        Assert.True(mergedTorch.ProjectedValue >= 84.0);

        // 中文卡名本地化与 camelCase JSON 契约校验
        var dtoList = AdvisorService.ToQuestPreviewDtos(merged.QuestPreviews, repo);
        Assert.NotNull(dtoList);
        var torchDto = Assert.Single(dtoList!, d => d.CardInstanceId == "torch_pass");
        Assert.Equal(EternalTorchTemplateId, torchDto.CardTemplateId);
        Assert.False(string.IsNullOrWhiteSpace(torchDto.CardName));
        Assert.NotEqual("Eternal Torch", torchDto.CardName); // zh-CN.bytes 已翻译为中文名
        Assert.Contains("75", torchDto.QuestLabel);

        string dtoJson = JsonSerializer.Serialize(new AdvisorMonsterDto
        {
            EncounterInstanceId = "enc_1",
            TemplateId = "m_mid",
            Name = "测试野怪",
            Samples = 20,
            WinRate = 1.0,
            QuestPreviews = dtoList,
        }, AdvisorEndpoints.AdvisorJsonOpts);
        Assert.Contains("\"questPreviews\"", dtoJson);
        Assert.Contains("\"cardInstanceId\"", dtoJson);
        Assert.Contains("\"cardTemplateId\"", dtoJson);
        Assert.Contains("\"cardName\"", dtoJson);
        Assert.Contains("\"questKey\"", dtoJson);
        Assert.Contains("\"questLabel\"", dtoJson);
        Assert.Contains("\"completionRatePct\"", dtoJson);
        Assert.Contains("\"currentValue\"", dtoJson);
        Assert.Contains("\"projectedValue\"", dtoJson);
        Assert.Contains("\"targetValue\"", dtoJson);
        Assert.Contains("\"likelyCompletes\"", dtoJson);

        // ── 场景 B：永恒火炬（50 火）+ 仅 +11 火 → 峰值 61/75（未完成，差 14）& 生命导管（60 再生 + 20 再生 → 80/75 完成）──
        var boardMixed = new PlayerState("p1", "MakTester", "Mak", 2500, 20, 0, 10, 0) { Day = 5, Hour = 2 };
        var torchShort = new CardInstance(torchTpl, CardTier.Bronze, instanceId: "torch_short");
        torchShort.PermanentAdd["BurnApplyAmount"] = 48; // 2 + 48 = 50
        boardMixed.Hand.TryAddAuto(torchShort);

        var conduitPass = new CardInstance(conduitTpl, CardTier.Bronze, instanceId: "conduit_pass");
        conduitPass.PermanentAdd["RegenApplyAmount"] = 58; // 2 + 58 = 60
        boardMixed.Hand.TryAddAuto(conduitPass);

        boardMixed.Skills.Add(new CardInstance(
            CreateCombatStartAttrBuffSkill("test_burn_buff_11", "BurnApplyAmount", 11),
            CardTier.Bronze,
            instanceId: "skill_burn_11"));
        boardMixed.Skills.Add(new CardInstance(
            CreateCombatStartAttrBuffSkill("test_regen_buff_20", "RegenApplyAmount", 20),
            CardTier.Bronze,
            instanceId: "skill_regen_20"));

        var resMixed = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            boardMixed,
            [MonsterChoiceInput.FromPlayerState("m_mid", "Mid Monster", monsterPass)],
            new MonsterAnalysisOptions { SampleCount = 10, BaseSeed = 2027 });

        var mixedChoice = Assert.Single(resMixed.Choices);
        Assert.NotNull(mixedChoice.QuestPreviews);

        var shortTorchPreview = Assert.Single(mixedChoice.QuestPreviews!, q => q.CardInstanceId == "torch_short");
        Assert.Equal(50.0, shortTorchPreview.CurrentValue);
        Assert.Equal(61.0, shortTorchPreview.ProjectedValue);
        Assert.Equal(75.0, shortTorchPreview.TargetValue);
        Assert.Equal(0.0, shortTorchPreview.CompletionRatePct);
        Assert.False(shortTorchPreview.LikelyCompletes);

        var conduitPreview = Assert.Single(mixedChoice.QuestPreviews!, q => q.CardInstanceId == "conduit_pass");
        Assert.Equal(60.0, conduitPreview.CurrentValue);
        Assert.True(conduitPreview.ProjectedValue >= 80.0, $"生命导管峰值应达到 >=80，实际={conduitPreview.ProjectedValue}");
        Assert.Equal(75.0, conduitPreview.TargetValue);
        Assert.Equal(100.0, conduitPreview.CompletionRatePct);
        Assert.True(conduitPreview.LikelyCompletes);
    }
}
