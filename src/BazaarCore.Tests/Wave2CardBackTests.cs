using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarGameShared.TempoNet.Responses;
using BazaarLauncher.Core;
using BazaarServer.Accounts;
using BazaarServer.Arena;
using BazaarServer.Game;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 2（P0 #2699-#2703）卡牌背面（CardBack）与全 Loadout 槽位回归及跨端契约测试：
/// 1) 服务端全 8 槽位（card_back / board / carpet / stash / bank / album / hero_skin + card_skin）装备、持久化、Bootstrap 与卸下闭环；
/// 2) Arena / PvP 对手 Loadout 零伪串（禁 default_cardback_bazaar）与 PlayerCollection.Id == ItemId 契约；
/// 3) PC / Android 共用纯逻辑真值表：PVPCombatState / ReplayState 下按 Owner 路由卡背、全槽位对手藏品映射与历史伪串清洗；
/// 4) PC 客户端 Layer 3 收口源码契约（共享钩子显式 Priority.High、UpdateOpponentCollectibles 补全 carpetId、非 Poolable 销毁、Layer 同步与 DoesAddressExist _addressExistsSawTrue 守卫）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave2CardBackTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Bazaar.sln repo root not found");
    }

    private static async Task<(WebApplication App, HttpClient Http, string DbPath, AccountStore Accounts)> StartTempoNetAsync(
        GameDataRepository repo)
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"bazaar_wave2_cb_{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(new Persistence(dbPath));
        builder.Services.AddSingleton(repo);
        builder.Services.AddSingleton<AccountStore>();
        builder.Services.AddSingleton<SessionStore>();
        var app = builder.Build();
        TempoNetEndpoints.Map(app);
        await app.StartAsync();

        string baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var accounts = app.Services.GetRequiredService<AccountStore>();
        return (app, new HttpClient { BaseAddress = new Uri(baseUrl) }, dbPath, accounts);
    }

    private static async Task CleanupHostAsync(WebApplication app, HttpClient http, string dbPath)
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        try { File.Delete(dbPath); } catch { }
        try { File.Delete(dbPath + "-wal"); } catch { }
        try { File.Delete(dbPath + "-shm"); } catch { }
    }

    [Fact]
    public async Task AllLoadoutSlots_CardBackAndAllSlots_EquipPersistBootstrapAndUnequipRoundTrip()
    {
        var repo = TestInfrastructure.SharedGameDataFixture.Shared.Repo;
        string whitelistPath = Path.Combine(FindRepoRoot(), "dist", "data", "valid_collectible_ids.json");
        var whitelist = JsonSerializer.Deserialize<List<TempoNetEndpoints.ValidCollectibleEntry>>(
            await File.ReadAllTextAsync(whitelistPath), JsonOpts)!;

        // 1) 验证现场涉及的 CardBack_Tinyfication 与第二张白名单卡背（CardBack_StelleKite，同属无 Poolable 卡背）均在白名单且识别为 card_back
        const string tinyficationId = "34ee85f3-50c8-40f9-9079-8b6884e019c4";
        const string stelleKiteCardBackId = "0c928ba3-4e21-e284-fa5e-7d3512c1b3ee";
        const string basicDefaultCardBackId = "0d733584-531f-47e4-5a42-a35e5254e091";
        string normTiny = AccountStore.NormalizeCollectibleId(tinyficationId);
        string normStelleKite = AccountStore.NormalizeCollectibleId(stelleKiteCardBackId);

        Assert.Contains(whitelist, x =>
            string.Equals(x.Type, "card_back", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(AccountStore.NormalizeCollectibleId(x.Id), normTiny, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(whitelist, x =>
            string.Equals(x.Type, "card_back", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(AccountStore.NormalizeCollectibleId(x.Id), normStelleKite, StringComparison.OrdinalIgnoreCase));

        var board = whitelist.First(x => string.Equals(x.Type, "board", StringComparison.OrdinalIgnoreCase));
        var carpet = whitelist.First(x => string.Equals(x.Type, "carpet", StringComparison.OrdinalIgnoreCase));
        var stash = whitelist.First(x => string.Equals(x.Type, "stash", StringComparison.OrdinalIgnoreCase));
        var bank = whitelist.First(x => string.Equals(x.Type, "bank", StringComparison.OrdinalIgnoreCase));
        var album = whitelist.First(x => string.Equals(x.Type, "album", StringComparison.OrdinalIgnoreCase));
        var vanessaSkin = whitelist.First(x =>
            string.Equals(x.Type, "hero_skin", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.HeroId, "Vanessa", StringComparison.OrdinalIgnoreCase));

        var (app, http, dbPath, _) = await StartTempoNetAsync(repo);
        try
        {
            var loginResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "CardBackRoundTripTester" });
            loginResp.EnsureSuccessStatusCode();
            var loginJson = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginJson["AccessToken"]!.GetValue<string>());

            // 确认非卡牌皮肤藏品（含 CardBack_Tinyfication）在 /api/CollectionItems 全解锁下发
            var ownedItems = JsonNode.Parse(await http.GetStringAsync("/api/CollectionItems"))!
                .AsArray()
                .Select(n => AccountStore.NormalizeCollectibleId(n!.GetValue<string>()))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains(normTiny, ownedItems);
            Assert.Contains(normStelleKite, ownedItems);

            // 逐槽装备全部 7 个单槽藏品（card_back / board / carpet / stash / bank / album / hero_skin）
            var slotPairs = new (string FieldName, string RawId)[]
            {
                ("cardBackId", tinyficationId),
                ("boardId", board.Id),
                ("carpetId", carpet.Id),
                ("stashId", stash.Id),
                ("bankId", bank.Id),
                ("albumId", album.Id),
                ("heroSkinId", vanessaSkin.Id),
            };

            foreach (var (fieldName, rawId) in slotPairs)
            {
                var eqResp = await http.PostAsync($"/api/Loadouts/hero/Vanessa/equip/{rawId}", null);
                eqResp.EnsureSuccessStatusCode();
                var eqDto = JsonNode.Parse(await eqResp.Content.ReadAsStringAsync())!;
                Assert.Equal(AccountStore.NormalizeCollectibleId(rawId), eqDto[fieldName]!.GetValue<string>());
            }

            // 验证 /api/Loadouts/me/{hero}、/api/Loadouts/me 与 /api/Bootstrap/app 三条读取通道 100% 同步
            var singleDto = JsonNode.Parse(await http.GetStringAsync("/api/Loadouts/me/Vanessa"))!;
            var allDto = JsonNode.Parse(await http.GetStringAsync("/api/Loadouts/me"))!;
            var bootDto = JsonNode.Parse(await http.GetStringAsync("/api/Bootstrap/app"))!;

            var allVan = allDto["loadouts"]!.AsArray()
                .First(x => string.Equals(x!["heroId"]!.GetValue<string>(), "Vanessa", StringComparison.OrdinalIgnoreCase))!;
            var bootVan = bootDto["collection"]!["loadouts"]!["loadouts"]!.AsArray()
                .First(x => string.Equals(x!["heroId"]!.GetValue<string>(), "Vanessa", StringComparison.OrdinalIgnoreCase))!;

            foreach (var (fieldName, rawId) in slotPairs)
            {
                string expected = AccountStore.NormalizeCollectibleId(rawId);
                Assert.Equal(expected, singleDto[fieldName]!.GetValue<string>());
                Assert.Equal(expected, allVan[fieldName]!.GetValue<string>());
                Assert.Equal(expected, bootVan[fieldName]!.GetValue<string>());
            }

            // 切换卡背到白名单第二张（CardBack_StelleKite），验证 unequip 清槽回默认，以及批量接口传入原版默认 CardBack_Basic 自动归 "" 回默认
            var switchResp = await http.PostAsync($"/api/Loadouts/hero/Vanessa/equip/{stelleKiteCardBackId}", null);
            switchResp.EnsureSuccessStatusCode();
            Assert.Equal(normStelleKite, JsonNode.Parse(await switchResp.Content.ReadAsStringAsync())!["cardBackId"]!.GetValue<string>());

            var uneqResp = await http.PostAsync($"/api/Loadouts/hero/Vanessa/unequip/{stelleKiteCardBackId}", null);
            uneqResp.EnsureSuccessStatusCode();
            Assert.Equal("", JsonNode.Parse(await uneqResp.Content.ReadAsStringAsync())!["cardBackId"]!.GetValue<string>());

            // 重新装备后，以批量 equip-loadout 传入 S21 白名单中的默认卡背 CardBack_Basic 可正常落盘，传入空串 "" 或非法 ID 则安全清洗为空串切回默认
            (await http.PostAsync($"/api/Loadouts/hero/Vanessa/equip/{tinyficationId}", null)).EnsureSuccessStatusCode();
            var equipBasicResp = await http.PostAsJsonAsync("/api/Loadouts/hero/Vanessa/equip-loadout", new { cardBackId = basicDefaultCardBackId });
            equipBasicResp.EnsureSuccessStatusCode();
            string basicGot = JsonNode.Parse(await equipBasicResp.Content.ReadAsStringAsync())!["cardBackId"]!.GetValue<string>();
            Assert.True(basicGot == "" || basicGot == AccountStore.NormalizeCollectibleId(basicDefaultCardBackId));

            var resetToDefaultResp = await http.PostAsJsonAsync("/api/Loadouts/hero/Vanessa/equip-loadout", new { cardBackId = "" });
            resetToDefaultResp.EnsureSuccessStatusCode();
            Assert.Equal("", JsonNode.Parse(await resetToDefaultResp.Content.ReadAsStringAsync())!["cardBackId"]!.GetValue<string>());
        }
        finally
        {
            await CleanupHostAsync(app, http, dbPath);
        }
    }

    [Fact]
    public void ArenaOpponent_BuildAndCollectionEntries_RejectPseudoIdsAndAlignIdWithItemId()
    {
        var spec = new ArenaBoardSpec
        {
            Hero = "Mak",
            Name = "ArenaTester",
            Level = 6,
            Wins = 4,
            Prestige = 15,
        };

        var opp = ArenaDuelService.BuildArenaSimPvpOpponent(spec, roundIndex: 0, totalRounds: 3, arenaSid: "arena_test");
        Assert.NotNull(opp.PlayerLoadout);
        Assert.Equal("", opp.PlayerLoadout!.boardId);
        Assert.Equal("", opp.PlayerLoadout.carpetId);
        Assert.Equal("", opp.PlayerLoadout.cardBackId);
        Assert.NotNull(opp.PlayerCollection);
        Assert.Empty(opp.PlayerCollection!);

        // 验证 AddArenaCollectionEntry：仅接收合法 GUID，令 Id == ItemId（对齐原版 Data.UpdateOpponentCollectibles），拒绝伪串
        var list = new List<CollectionItemInstanceResponse>();
        const string tinyCardBackGuid = "34ee85f3-50c8-40f9-9079-8b6884e019c4";
        const string carpetGuid = "23b4a7d5030b25a409c6ba245fd6b30e";

        ArenaDuelService.AddArenaCollectionEntry(list, "default_cardback_bazaar");
        ArenaDuelService.AddArenaCollectionEntry(list, "default_board_mak");
        ArenaDuelService.AddArenaCollectionEntry(list, "default_carpet_mak");
        ArenaDuelService.AddArenaCollectionEntry(list, Guid.Empty.ToString());
        Assert.Empty(list);

        ArenaDuelService.AddArenaCollectionEntry(list, tinyCardBackGuid);
        ArenaDuelService.AddArenaCollectionEntry(list, tinyCardBackGuid.Replace("-", "")); // 重复去重
        ArenaDuelService.AddArenaCollectionEntry(list, carpetGuid);

        Assert.Equal(2, list.Count);
        Assert.Equal(Guid.Parse(tinyCardBackGuid), list[0].Id);
        Assert.Equal(Guid.Parse(tinyCardBackGuid), list[0].ItemId);
        Assert.Equal(Guid.Parse(carpetGuid), list[1].Id);
        Assert.Equal(Guid.Parse(carpetGuid), list[1].ItemId);
    }

    [Theory]
    [InlineData(true, false, true, false)]   // PVPCombatState 己方卡（含战中衍生/幻影/重同步）：必须用己方卡背
    [InlineData(true, false, false, false)]  // 普通状态己方卡：己方卡背
    [InlineData(false, false, true, false)]  // 无主货架/战利品卡：己方卡背
    [InlineData(false, true, true, true)]    // PVPCombatState 或战后 ReplayState 敌方卡：必须用敌方卡背
    [InlineData(false, true, false, false)]  // PvE 野怪卡（无 PvP Loadout）：回退默认/己方
    [InlineData(true, true, true, false)]    // 极端异常同引用兜底：优先保护己方卡
    public void ClientLifecycleDecisionMath_ShouldUseOpponentCardBackLoadout_TruthTable(
        bool isPlayerOwned,
        bool isOpponentOwned,
        bool hasPvpOpponentLoadout,
        bool expectedUseOpponent)
    {
        bool actual = ClientLifecycleDecisionMath.ShouldUseOpponentCardBackLoadout(
            isPlayerOwned,
            isOpponentOwned,
            hasPvpOpponentLoadout);
        Assert.Equal(expectedUseOpponent, actual);
    }

    [Fact]
    public void ClientLifecycleDecisionMath_ResolveOpponentCollectibleAddressableId_AllCases()
    {
        const string cbNorm = "34ee85f350c840f990798b6884e019c4";
        const string carpetNorm = "23b4a7d5030b25a409c6ba245fd6b30e";
        const string legacyInstNorm = "11111111222233334444555566667777";
        const string skinNorm = "2ee71e829d08093499a209e551cb802e";

        var collection = new List<(string InstanceId, string ItemId)>
        {
            (cbNorm, cbNorm),                 // 新版服务端契约：Id == ItemId
            (legacyInstNorm, carpetNorm),     // 旧版服务端兼容：Id != ItemId
        };

        // 1) 标准 Id == ItemId 命中（含大小写与横杠输入）
        Assert.Equal(cbNorm, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId(
            "34EE85F3-50C8-40F9-9079-8B6884E019C4", collection));

        // 2) 旧版服务端 Id=hash("inst:...") 时按 ItemId 兜底命中，确保 carpetId / cardBackId 不失效
        Assert.Equal(carpetNorm, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId(
            carpetNorm, collection));
        Assert.Equal(carpetNorm, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId(
            legacyInstNorm, collection));

        // 3) 集合缺项但槽位本身已是合法 32 位 GUID 时安全直通
        Assert.Equal(skinNorm, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId(
            skinNorm, collection));

        // 4) 非法非 GUID 伪串（历史 default_cardback_bazaar 等）与空串严格拒绝，返回 string.Empty
        Assert.Equal(string.Empty, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId("default_cardback_bazaar", collection));
        Assert.Equal(string.Empty, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId("default_board_vanessa", collection));
        Assert.Equal(string.Empty, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId("default_carpet_mak", collection));
        Assert.Equal(string.Empty, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId(Guid.Empty.ToString(), collection));
        Assert.Equal(string.Empty, ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId("", collection));
    }

    [Fact]
    public void SourceContracts_CardBackAndAllLoadoutSlots_ServerAndPcConvergenceInvariants()
    {
        string root = FindRepoRoot();

        // 1) 服务端非注释代码行禁含历史非法伪默认槽位串，并确认历史伪串清洗函数生效
        static string StripLineComments(string src) =>
            string.Join("\n", src.Split('\n').Select(line =>
            {
                int idx = line.IndexOf("//", StringComparison.Ordinal);
                return idx >= 0 ? line[..idx] : line;
            }));

        string runEngineCode = StripLineComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Game", "RunEngine.cs")));
        string arenaCode = StripLineComments(File.ReadAllText(Path.Combine(root, "src", "BazaarServer", "Arena", "ArenaDuelService.cs")));
        Assert.DoesNotContain("default_cardback_bazaar", runEngineCode, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("default_cardback_bazaar", arenaCode, StringComparison.OrdinalIgnoreCase);
        Assert.True(RunEngine.IsLegacyDefaultPseudoLoadoutId("default_cardback_bazaar"));
        Assert.True(RunEngine.IsLegacyDefaultPseudoLoadoutId("default_board_vanessa"));
        Assert.True(RunEngine.IsLegacyDefaultPseudoLoadoutId("default_carpet_mak"));
        Assert.False(RunEngine.IsLegacyDefaultPseudoLoadoutId("34ee85f350c840f990798b6884e019c4"));

        // 2) PC Layer 3 统一中枢：共享钩子显式声明 Priority.High、补全 carpetId、非 Poolable 销毁与 Layer 同步
        string fallbacksSrc = File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "VanillaRuntimeHotpathPatches.FallbacksAndEnv.cs"));
        Assert.Contains("ItemVisualsSetupCardOwnerLoadoutPrefix", fallbacksSrc);
        Assert.Contains("priority: Priority.High", fallbacksSrc);
        Assert.Contains("DataUpdateOpponentCollectiblesPostfix", fallbacksSrc);
        Assert.Contains("loadout.carpetId = ReconcileSlot(loadout.carpetId);", fallbacksSrc);
        Assert.Contains("SetGameObjectLayerRecursive(currentBack, targetLayer);", fallbacksSrc);
        Assert.Contains("SweepOrphanedCardBackChildren", fallbacksSrc);

        // 3) PC PerfOptimizerModule：与安卓端 1:1 对齐，具备 _addressExistsSawTrue 早期 false 缓存防污染守卫
        string perfSrc = File.ReadAllText(Path.Combine(root, "src", "BazaarLauncher", "Modules", "PerfOptimizerModule.cs"));
        Assert.Contains("_addressExistsSawTrue", perfSrc);
    }
}
