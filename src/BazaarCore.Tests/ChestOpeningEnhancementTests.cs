using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using BazaarServer.Accounts;
using BazaarServer.Game;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BazaarCore.Tests;

[Xunit.Collection("GlobalStaticState")]
public sealed class ChestOpeningEnhancementTests
{
    private static async Task<(WebApplication App, HttpClient Http, string DbPath)> StartTempoNetHostAsync()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"bazaar_chest_enh_{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(new Persistence(dbPath));
        builder.Services.AddSingleton<AccountStore>();
        builder.Services.AddSingleton<SessionStore>();
        var app = builder.Build();
        TempoNetEndpoints.Map(app);
        await app.StartAsync();
        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new HttpClient { BaseAddress = new Uri(baseUrl) }, dbPath);
    }

    private static async Task LoginAsync(HttpClient http, string username)
    {
        var resp = await http.PostAsJsonAsync("/api/auth/login/user", new { username });
        resp.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", json["AccessToken"]!.GetValue<string>());
    }

    private static void CleanupDb(string dbPath)
    {
        try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        try { if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal"); } catch { }
        try { if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm"); } catch { }
    }

    [Fact]
    public void MaxChestOpenBatchCount_Is200()
    {
        Assert.Equal(200, TempoNetEndpoints.MaxChestOpenBatchCount);
    }

    [Fact]
    public async Task OpenBundledChests_Batch200_ReturnsAccurateSummaryAndPreservesVanillaFields()
    {
        var (app, http, dbPath) = await StartTempoNetHostAsync();
        try
        {
            await LoginAsync(http, "ChestBatch200User");

            // 初始 30 箱 + 服务端注入 250 箱 = 280 箱（验证单次 200 箱批量上限与剩余 80 箱二次全开）
            var accounts = app.Services.GetRequiredService<AccountStore>();
            var acc = accounts.FindByUsername("ChestBatch200User")!;
            accounts.AddUnopenedChests(acc, 250);

            var bootBefore = JsonNode.Parse(await http.GetStringAsync("/api/Bootstrap/app"))!;
            Assert.Equal(280, bootBefore["chests"]!["bundledUnopenedCount"]!.GetValue<int>());
            int gemsBefore = bootBefore["wallet"]!["Gems"]!.GetValue<int>();

            // 1) 单次批量开启 200 箱
            var open200Resp = await http.PostAsJsonAsync("/api/app/chests/open-bundled", new { count = 200 });
            open200Resp.EnsureSuccessStatusCode();
            var open200 = JsonNode.Parse(await open200Resp.Content.ReadAsStringAsync())!;

            var chestsArr = open200["Chests"]!.AsArray();
            Assert.Equal(200, chestsArr.Count);

            var stateObj = open200["State"]!;
            var addedVanilla = stateObj["CollectionItemsAdded"]!.AsArray();
            int walletGemsAfter = stateObj["Wallet"]!["Gems"]!.GetValue<int>();

            var summary = open200["summary"]!;
            Assert.NotNull(summary);
            Assert.Equal(200, summary["openedCount"]!.GetValue<int>());
            Assert.Equal(80, summary["remainingChests"]!.GetValue<int>());

            int newCount = summary["newCount"]!.GetValue<int>();
            int dupCount = summary["duplicateCount"]!.GetValue<int>();
            int gemsAwarded = summary["gemsAwarded"]!.GetValue<int>();
            int totalGems = summary["totalGems"]!.GetValue<int>();

            Assert.Equal(200, newCount + dupCount);
            Assert.Equal(newCount, addedVanilla.Count);
            Assert.Equal(newCount, summary["addedCollectionIds"]!.AsArray().Count);
            Assert.Equal(newCount, summary["newItems"]!.AsArray().Count);
            Assert.Equal(walletGemsAfter, totalGems);
            Assert.Equal(gemsBefore + gemsAwarded, walletGemsAfter);

            // 稀有度 5 档之和等于开启总数 200
            var rc = summary["rarityCounts"]!.AsObject();
            int raritySum = (rc["Bronze"]?.GetValue<int>() ?? 0)
                + (rc["Silver"]?.GetValue<int>() ?? 0)
                + (rc["Gold"]?.GetValue<int>() ?? 0)
                + (rc["Diamond"]?.GetValue<int>() ?? 0)
                + (rc["Legendary"]?.GetValue<int>() ?? 0);
            Assert.Equal(200, raritySum);

            // 每条新获物品明细具备规范字段
            foreach (var itemNode in summary["newItems"]!.AsArray())
            {
                Assert.False(string.IsNullOrWhiteSpace(itemNode!["id"]!.GetValue<string>()));
                Assert.False(string.IsNullOrWhiteSpace(itemNode["normalizedId"]!.GetValue<string>()));
                Assert.False(string.IsNullOrWhiteSpace(itemNode["name"]!.GetValue<string>()));
                Assert.False(string.IsNullOrWhiteSpace(itemNode["rarity"]!.GetValue<string>()));
            }

            // 2) 再请求开 200 箱，应按剩余 80 箱准确开启，绝不超扣
            var openRestResp = await http.PostAsJsonAsync("/api/app/chests/open-bundled", new { count = 200 });
            openRestResp.EnsureSuccessStatusCode();
            var openRest = JsonNode.Parse(await openRestResp.Content.ReadAsStringAsync())!;
            Assert.Equal(80, openRest["Chests"]!.AsArray().Count);
            Assert.Equal(80, openRest["summary"]!["openedCount"]!.GetValue<int>());
            Assert.Equal(0, openRest["summary"]!["remainingChests"]!.GetValue<int>());

            // 3) 0 箱时再次请求返回 400 且持久化库存为 0
            var openZeroResp = await http.PostAsJsonAsync("/api/app/chests/open-bundled", new { count = 10 });
            Assert.Equal(HttpStatusCode.BadRequest, openZeroResp.StatusCode);

            var bootAfter = JsonNode.Parse(await http.GetStringAsync("/api/Bootstrap/app"))!;
            Assert.Equal(0, bootAfter["chests"]!["bundledUnopenedCount"]!.GetValue<int>());
            Assert.Equal(openRest["summary"]!["totalGems"]!.GetValue<int>(), bootAfter["wallet"]!["Gems"]!.GetValue<int>());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            http.Dispose();
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task OpenLegacyRoute_ClampsOver200AndNonPositiveCounts_AndReturnsSummary()
    {
        var (app, http, dbPath) = await StartTempoNetHostAsync();
        try
        {
            await LoginAsync(http, "ChestClampUser");
            var accounts = app.Services.GetRequiredService<AccountStore>();
            var acc = accounts.FindByUsername("ChestClampUser")!;
            accounts.AddUnopenedChests(acc, 220);

            // 初始 30 + 220 = 250 箱；请求 999 箱应钳制为单次上限 200 箱
            var respOver = await http.PostAsJsonAsync("/api/app/chests/open", new { SeasonId = 2, Count = 999 });
            respOver.EnsureSuccessStatusCode();
            var jsonOver = JsonNode.Parse(await respOver.Content.ReadAsStringAsync())!;
            Assert.Equal(200, jsonOver["Chests"]!.AsArray().Count);
            Assert.Equal(200, jsonOver["summary"]!["openedCount"]!.GetValue<int>());
            Assert.Equal(50, jsonOver["summary"]!["remainingChests"]!.GetValue<int>());

            // 请求 0 箱与负数箱应安全钳制为 1 箱
            var respZero = await http.PostAsJsonAsync("/api/app/chests/open", new { SeasonId = 2, Count = 0 });
            respZero.EnsureSuccessStatusCode();
            var jsonZero = JsonNode.Parse(await respZero.Content.ReadAsStringAsync())!;
            Assert.Single(jsonZero["Chests"]!.AsArray());
            Assert.Equal(1, jsonZero["summary"]!["openedCount"]!.GetValue<int>());
            Assert.Equal(49, jsonZero["summary"]!["remainingChests"]!.GetValue<int>());

            var respNeg = await http.PostAsJsonAsync("/api/app/chests/open-bundled", new { count = -15 });
            respNeg.EnsureSuccessStatusCode();
            var jsonNeg = JsonNode.Parse(await respNeg.Content.ReadAsStringAsync())!;
            Assert.Single(jsonNeg["Chests"]!.AsArray());
            Assert.Equal(48, jsonNeg["summary"]!["remainingChests"]!.GetValue<int>());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            http.Dispose();
            CleanupDb(dbPath);
        }
    }

    [Fact]
    public async Task SeasonTrackClaimAll_AndClaim_ReturnValidStateDeltaWithWalletAndProgression()
    {
        var (app, http, dbPath) = await StartTempoNetHostAsync();
        try
        {
            await LoginAsync(http, "SeasonClaimUser");

            var claimAllResp = await http.PostAsync("/api/app/seasontrackprogressions/claimall/2", null);
            claimAllResp.EnsureSuccessStatusCode();
            var claimAll = JsonNode.Parse(await claimAllResp.Content.ReadAsStringAsync())!;
            Assert.NotNull(claimAll["State"]);
            Assert.NotNull(claimAll["State"]!["Wallet"]);
            Assert.NotNull(claimAll["State"]!["SeasonTrackProgression"]);
            Assert.Equal(2, claimAll["State"]!["SeasonTrackProgression"]!["seasonId"]!.GetValue<int>());

            var claimSingleResp = await http.PostAsJsonAsync("/api/app/seasontrackprogressions/claim", new { seasonId = 2, tier = 1 });
            claimSingleResp.EnsureSuccessStatusCode();
            var claimSingle = JsonNode.Parse(await claimSingleResp.Content.ReadAsStringAsync())!;
            Assert.NotNull(claimSingle["Wallet"]);
            Assert.NotNull(claimSingle["SeasonTrackProgression"]);
            Assert.Equal(2, claimSingle["SeasonTrackProgression"]!["seasonId"]!.GetValue<int>());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            http.Dispose();
            CleanupDb(dbPath);
        }
    }
}
