using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarGameShared.TempoNet.Enums;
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
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 收藏者每日特惠商店 & 宝箱商店专项回归测试：
/// 覆盖每日特惠正常返回（含 ExpiresAt 与 Bootstrap 同步）、全拥有严返 HTTP 204 NoContent、
/// 宝石购买原子扣钻入库与 StateDelta.DailySpecialPurchased 返回、余额不足/重复购买/无效 ID/未鉴权防护、
/// 以及宝箱商店价目查询与宝石扣钻买箱入库持久化。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class StoreDailySpecialTests
{
    private static readonly Lazy<GameDataRepository> RepoLazy = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static async Task<(WebApplication App, HttpClient Http, AccountStore Accounts, string StateDbPath)> StartHostAsync(
        GameDataRepository repo)
    {
        string stateDbPath = Path.Combine(Path.GetTempPath(), $"bazaar_store_daily_{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var persistence = new Persistence(stateDbPath);
        builder.Services.AddSingleton(persistence);
        builder.Services.AddSingleton(repo);
        builder.Services.AddSingleton<AccountStore>();
        builder.Services.AddSingleton<SessionStore>();

        var app = builder.Build();
        TempoNetEndpoints.Map(app);
        await app.StartAsync();

        string baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var accounts = app.Services.GetRequiredService<AccountStore>();
        return (app, new HttpClient { BaseAddress = new Uri(baseUrl) }, accounts, stateDbPath);
    }

    private static async Task CleanupHostAsync(WebApplication app, HttpClient http, string stateDbPath)
    {
        try { await app.StopAsync(); } catch { }
        try { await app.DisposeAsync(); } catch { }
        http.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (File.Exists(stateDbPath)) File.Delete(stateDbPath); } catch { }
        try { if (File.Exists(stateDbPath + "-wal")) File.Delete(stateDbPath + "-wal"); } catch { }
        try { if (File.Exists(stateDbPath + "-shm")) File.Delete(stateDbPath + "-shm"); } catch { }
    }

    private static async Task<string> LoginAsAsync(HttpClient http, string username)
    {
        var resp = await http.PostAsJsonAsync("/api/auth/login/user", new { username });
        resp.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        string token = node["AccessToken"]!.GetValue<string>();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    [Fact]
    public async Task DailySpecials_ReturnsValidUnownedListingsWithExpiresAt_AndSyncsWithBootstrap()
    {
        var repo = RepoLazy.Value;
        var (app, http, _, stateDbPath) = await StartHostAsync(repo);
        try
        {
            await LoginAsAsync(http, "DailyShopViewer");

            // 1) Bootstrap.marketplace.dailySpecials 应下发带有效未来 ExpiresAt 的未拥有藏品列表
            var bootNode = JsonNode.Parse(await http.GetStringAsync("/api/Bootstrap/app"))!;
            Assert.False(bootNode["account"]!["summary"]!["HasViewedDailySpecial"]!.GetValue<bool>());

            var bootDailyNode = bootNode["marketplace"]!["dailySpecials"];
            Assert.NotNull(bootDailyNode);
            string bootExpiresAtRaw = bootDailyNode!["ExpiresAt"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(bootExpiresAtRaw));
            DateTime bootExpiresUtc = DateTime.Parse(bootExpiresAtRaw).ToUniversalTime();
            Assert.True(bootExpiresUtc > DateTime.UtcNow, $"ExpiresAt 必须晚于当前 UTC 时间: {bootExpiresAtRaw}");

            var bootListings = bootDailyNode["Listings"]!.AsArray();
            Assert.Equal(TempoNetEndpoints.DailySpecialSlotCount, bootListings.Count);

            // 2) GET /api/MarketplaceListings/specials/daily/me 与 Bootstrap 返回完全一致，且仅包含账号未拥有藏品
            var ownedResp = await http.GetStringAsync("/api/CollectionItems");
            var ownedGuids = JsonSerializer.Deserialize<Guid[]>(ownedResp, JsonOpts)!.ToHashSet();

            var dailyResp = await http.GetAsync("/api/MarketplaceListings/specials/daily/me");
            Assert.Equal(HttpStatusCode.OK, dailyResp.StatusCode);
            string dailyBody = await dailyResp.Content.ReadAsStringAsync();
            var dailyNode = JsonNode.Parse(dailyBody)!;

            Assert.Equal(bootExpiresAtRaw, dailyNode["ExpiresAt"]!.GetValue<string>());
            var listingsNode = dailyNode["Listings"]!.AsArray();
            Assert.Equal(bootListings.Count, listingsNode.Count);

            var seenListingIds = new HashSet<int>();
            var seenItemIds = new HashSet<Guid>();
            for (int i = 0; i < listingsNode.Count; i++)
            {
                var item = listingsNode[i]!;
                var bootItem = bootListings[i]!;

                int slot = item["SlotNumber"]!.GetValue<int>();
                int listingId = item["ListingID"]!.GetValue<int>();
                string itemIdStr = item["CollectionItemID"]!.GetValue<string>();
                int gemCost = item["GemCost"]!.GetValue<int>();
                float price = item["Price"]!.GetValue<float>();
                bool isPurchased = item["IsPurchased"]!.GetValue<bool>();
                int collectibleTypeVal = item["CollectibleType"]!.GetValue<int>();

                Assert.Equal(i + 1, slot);
                Assert.True(listingId > 0);
                Assert.True(seenListingIds.Add(listingId), "每日特惠 ListingID 必须唯一");
                Assert.Equal(bootItem["ListingID"]!.GetValue<int>(), listingId);
                Assert.Equal(bootItem["CollectionItemID"]!.GetValue<string>(), itemIdStr);
                Assert.True(Guid.TryParse(itemIdStr, out var itemGuid));
                Assert.True(seenItemIds.Add(itemGuid), "每日特惠藏品不可重复");
                Assert.DoesNotContain(itemGuid, ownedGuids);
                Assert.True(gemCost > 0);
                Assert.True(price > 0f);
                Assert.False(isPurchased);
                Assert.True(Enum.IsDefined(typeof(DailySpecialCollectibleType), collectibleTypeVal));
            }

            // 3) 浏览每日特惠后，AccountSummary.HasViewedDailySpecial 应置为 true
            var summaryNode = JsonNode.Parse(await http.GetStringAsync("/api/Accounts/me/summary"))!;
            Assert.True(summaryNode["HasViewedDailySpecial"]!.GetValue<bool>());
        }
        finally
        {
            await CleanupHostAsync(app, http, stateDbPath);
        }
    }

    [Fact]
    public async Task DailySpecials_WhenAllCandidateCollectiblesOwned_ReturnsStrict204NoContent_AndBootstrapNull()
    {
        var repo = RepoLazy.Value;
        var (app, http, accounts, stateDbPath) = await StartHostAsync(repo);
        try
        {
            await LoginAsAsync(http, "FullCollector");
            var acc = accounts.FindByUsername("FullCollector")!;
            Assert.NotNull(acc);

            // 将客户端白名单中所有可上架藏品全部授予该账号
            var allCandidateIds = TempoNetEndpoints.GetDailySpecialCandidateIds(repo);
            Assert.True(allCandidateIds.Count > 0);
            accounts.GrantOwnedCollectibles(acc, allCandidateIds);

            // 1) GET /api/MarketplaceListings/specials/daily/me 必须严格返回 HTTP 204 NoContent（严禁返回空数组 200）
            var dailyResp = await http.GetAsync("/api/MarketplaceListings/specials/daily/me");
            Assert.Equal(HttpStatusCode.NoContent, dailyResp.StatusCode);
            string body = await dailyResp.Content.ReadAsStringAsync();
            Assert.Equal(string.Empty, body);

            // 2) Bootstrap.marketplace.dailySpecials 应返回 null，确保客户端走 GET -> 204 正确置 AllDaliesOwned=true
            var bootNode = JsonNode.Parse(await http.GetStringAsync("/api/Bootstrap/app"))!;
            Assert.Null(bootNode["marketplace"]!["dailySpecials"]);
            Assert.True(bootNode["account"]!["summary"]!["HasViewedDailySpecial"]!.GetValue<bool>());
        }
        finally
        {
            await CleanupHostAsync(app, http, stateDbPath);
        }
    }

    [Fact]
    public async Task DailySpecialPurchase_WithGems_DeductsWallet_GrantsCollectible_ReturnsDelta_AndPersists()
    {
        var repo = RepoLazy.Value;
        var (app, http, accounts, stateDbPath) = await StartHostAsync(repo);
        try
        {
            await LoginAsAsync(http, "DailyBuyer");
            var acc = accounts.FindByUsername("DailyBuyer")!;
            int initialGems = accounts.GetGems(acc);

            var ownedBefore = JsonSerializer.Deserialize<Guid[]>(
                await http.GetStringAsync("/api/CollectionItems"), JsonOpts)!.ToHashSet();

            // 1) 获取当日每日特惠列表并选取第 1 个槽位
            var specials = JsonSerializer.Deserialize<DailySpecialsDto>(
                await http.GetStringAsync("/api/MarketplaceListings/specials/daily/me"), JsonOpts)!;
            Assert.NotNull(specials);
            Assert.NotEmpty(specials.Listings);

            var target = specials.Listings[0];
            Guid targetGuid = Guid.Parse(target.CollectionItemID);
            Assert.DoesNotContain(targetGuid, ownedBefore);

            // 2) 调用官方客户端同款宝石购买接口
            var buyResp = await http.PostAsync(
                $"/api/app/marketplacelistings/specials/daily/purchase/gems/{target.ListingID}?collectibleType={target.CollectibleType}",
                content: null);
            Assert.Equal(HttpStatusCode.OK, buyResp.StatusCode);

            string buyRaw = await buyResp.Content.ReadAsStringAsync();
            var buyNode = JsonNode.Parse(buyRaw)!;
            Assert.Equal(targetGuid, Guid.Parse(buyNode["CollectionItemId"]!.GetValue<string>()));
            Assert.Equal(target.GemCost, buyNode["PurchaseAmount"]!.GetValue<int>());
            Assert.True(buyNode["PurchaseDate"]!.GetValue<DateTime>().ToUniversalTime() > DateTime.UtcNow.AddMinutes(-5));

            var stateNode = buyNode["State"]!;
            Assert.Equal(initialGems - target.GemCost, stateNode["Wallet"]!["Gems"]!.GetValue<int>());

            var addedGuids = stateNode["CollectionItemsAdded"]!.AsArray()
                .Select(n => Guid.Parse(n!.GetValue<string>()))
                .ToList();
            Assert.Single(addedGuids);
            Assert.Equal(targetGuid, addedGuids[0]);

            var purchasedDelta = stateNode["DailySpecialPurchased"]!;
            Assert.Equal(target.ListingID, purchasedDelta["ListingId"]!.GetValue<int>());
            Assert.Equal((int)target.CollectibleType, purchasedDelta["CollectibleType"]!.GetValue<int>());

            // 3) 钱包与藏品库应实时反映扣钻与入库
            var walletAfter = JsonNode.Parse(await http.GetStringAsync("/api/Wallets/me"))!;
            Assert.Equal(initialGems - target.GemCost, walletAfter["Gems"]!.GetValue<int>());

            var ownedAfter = JsonSerializer.Deserialize<Guid[]>(
                await http.GetStringAsync("/api/CollectionItems"), JsonOpts)!.ToHashSet();
            Assert.Equal(ownedBefore.Count + 1, ownedAfter.Count);
            Assert.Contains(targetGuid, ownedAfter);

            // 4) 同日再次拉取每日特惠列表，该槽位应标记为 IsPurchased = true
            var specialsAfter = JsonSerializer.Deserialize<DailySpecialsDto>(
                await http.GetStringAsync("/api/MarketplaceListings/specials/daily/me"), JsonOpts)!;
            var boughtSlot = specialsAfter.Listings.First(x => x.ListingID == target.ListingID);
            Assert.True(boughtSlot.IsPurchased);

            // 5) 重建 AccountStore 从 SQLite 读盘，验证宝石余额、藏品与每日已购状态全部持久化
            using var reloadedDb = new Persistence(stateDbPath);
            using var reloaded = new AccountStore(reloadedDb);
            reloaded.LoadAllFromDb();
            var reloadedAcc = reloaded.FindByUsername("DailyBuyer")!;
            Assert.NotNull(reloadedAcc);
            Assert.Equal(initialGems - target.GemCost, reloaded.GetGems(reloadedAcc));
            Assert.Contains(AccountStore.NormalizeCollectibleId(target.CollectionItemID), reloaded.GetOpenedCardSkinIds(reloadedAcc));
            string todayKey = DateTime.Parse(specials.ExpiresAt).ToUniversalTime().AddDays(-1).ToString("yyyy-MM-dd");
            Assert.Contains(AccountStore.NormalizeCollectibleId(target.CollectionItemID), reloaded.GetDailySpecialPurchasedIds(reloadedAcc, todayKey));
        }
        finally
        {
            await CleanupHostAsync(app, http, stateDbPath);
        }
    }

    [Fact]
    public async Task DailySpecialPurchase_GuardsInsufficientGems_DuplicatePurchase_InvalidListing_AndUnauthenticated()
    {
        var repo = RepoLazy.Value;
        var (app, http, accounts, stateDbPath) = await StartHostAsync(repo);
        try
        {
            // 1) 未登录禁止购买（严格返回 401）
            var unauthResp = await http.PostAsync("/api/app/marketplacelistings/specials/daily/purchase/gems/12345", null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            await LoginAsAsync(http, "DailyGuardTester");
            var acc = accounts.FindByUsername("DailyGuardTester")!;

            var specials = JsonSerializer.Deserialize<DailySpecialsDto>(
                await http.GetStringAsync("/api/MarketplaceListings/specials/daily/me"), JsonOpts)!;
            Assert.NotEmpty(specials.Listings);
            var target = specials.Listings[0];
            Guid targetGuid = Guid.Parse(target.CollectionItemID);

            // 2) 非法非数字 listingId 应返回 400（绝不落入 /api/{**unmatched} 兜底返 200）
            var badIdResp = await http.PostAsync("/api/app/marketplacelistings/specials/daily/purchase/gems/not-an-int", null);
            Assert.Equal(HttpStatusCode.BadRequest, badIdResp.StatusCode);
            var badIdNode = JsonNode.Parse(await badIdResp.Content.ReadAsStringAsync())!;
            Assert.Equal("TN-1010302", badIdNode["code"]!.GetValue<string>());

            // 3) 不存在的 listingId 应返回 404 + TN-1010302
            int missingListingId = 987_654_321;
            while (specials.Listings.Any(x => x.ListingID == missingListingId))
                missingListingId--;
            var missingResp = await http.PostAsync($"/api/app/marketplacelistings/specials/daily/purchase/gems/{missingListingId}", null);
            Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
            var missingNode = JsonNode.Parse(await missingResp.Content.ReadAsStringAsync())!;
            Assert.Equal("TN-1010302", missingNode["code"]!.GetValue<string>());

            // 4) 宝石不足应返回 400 + TN-40001，且不扣钻、不入库
            int shortGems = Math.Max(0, target.GemCost - 1);
            accounts.SetGems(acc, shortGems);

            var poorResp = await http.PostAsync($"/api/app/marketplacelistings/specials/daily/purchase/gems/{target.ListingID}", null);
            Assert.Equal(HttpStatusCode.BadRequest, poorResp.StatusCode);
            var poorNode = JsonNode.Parse(await poorResp.Content.ReadAsStringAsync())!;
            Assert.Equal("TN-40001", poorNode["code"]!.GetValue<string>());
            Assert.Equal(shortGems, accounts.GetGems(acc));
            Assert.DoesNotContain(AccountStore.NormalizeCollectibleId(target.CollectionItemID), accounts.GetOpenedCardSkinIds(acc));

            // 5) 补足精确宝石后首次购买成功
            accounts.SetGems(acc, target.GemCost);
            var okResp = await http.PostAsync($"/api/app/marketplacelistings/specials/daily/purchase/gems/{target.ListingID}", null);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.Equal(0, accounts.GetGems(acc));
            Assert.Contains(AccountStore.NormalizeCollectibleId(target.CollectionItemID), accounts.GetOpenedCardSkinIds(acc));

            // 6) 再次补钻并重复购买同一 listingId 应被拦截返回 409 + TN-1010301，且绝不重复扣钻
            accounts.SetGems(acc, 50_000);
            var dupResp = await http.PostAsync($"/api/app/marketplacelistings/specials/daily/purchase/gems/{target.ListingID}", null);
            Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);
            var dupNode = JsonNode.Parse(await dupResp.Content.ReadAsStringAsync())!;
            Assert.Equal("TN-1010301", dupNode["code"]!.GetValue<string>());
            Assert.Equal(50_000, accounts.GetGems(acc));

            var collGuids = JsonSerializer.Deserialize<Guid[]>(
                await http.GetStringAsync("/api/CollectionItems"), JsonOpts)!;
            Assert.Equal(1, collGuids.Count(g => g == targetGuid));
        }
        finally
        {
            await CleanupHostAsync(app, http, stateDbPath);
        }
    }

    [Fact]
    public async Task ChestStore_PricesAndPurchase_DeductsGems_GrantsChests_AndGuardsBoundaries()
    {
        var repo = RepoLazy.Value;
        string? prevAllowFreeGrant = Environment.GetEnvironmentVariable("BAZAAR_ALLOW_FREE_CHEST_GRANT");
        var (app, http, accounts, stateDbPath) = await StartHostAsync(repo);
        try
        {
            // 1) GET /api/Chests/store-prices 返回有效可购宝箱礼包列表
            var pricesResp = await http.GetAsync("/api/Chests/store-prices");
            Assert.Equal(HttpStatusCode.OK, pricesResp.StatusCode);
            var bundles = JsonSerializer.Deserialize<ChestBundleDto[]>(
                await pricesResp.Content.ReadAsStringAsync(), JsonOpts)!;
            Assert.NotNull(bundles);
            Assert.Equal(4, bundles.Length);
            Assert.All(bundles, b =>
            {
                Assert.True(b.quantity > 0);
                Assert.True(b.gemCost > 0);
                Assert.InRange(b.discount, 0f, 0.9f);
            });
            Assert.Contains(bundles, b => b.quantity == 1 && b.gemCost == 100);
            Assert.Contains(bundles, b => b.quantity == 5 && b.gemCost == 475);
            Assert.Contains(bundles, b => b.quantity == 10 && b.gemCost == 900);
            Assert.Contains(bundles, b => b.quantity == 25 && b.gemCost == 2000);

            // 2) 未鉴权禁止购买宝箱
            var unauthBuy = await http.PostAsJsonAsync("/api/app/chests/store-purchase", new { quantity = 1 });
            Assert.Equal(HttpStatusCode.Unauthorized, unauthBuy.StatusCode);

            await LoginAsAsync(http, "ChestBuyer");
            var acc = accounts.FindByUsername("ChestBuyer")!;
            int initialGems = accounts.GetGems(acc);
            int initialChests = accounts.GetUnopenedChestCount(acc);

            // 3) 即使服务端关闭自由发箱开关，付费宝石购箱仍应正常工作
            Environment.SetEnvironmentVariable("BAZAAR_ALLOW_FREE_CHEST_GRANT", "0");

            var buyBundleResp = await http.PostAsJsonAsync("/api/app/chests/store-purchase", new { quantity = 5 });
            Assert.Equal(HttpStatusCode.OK, buyBundleResp.StatusCode);
            var buyBundleNode = JsonNode.Parse(await buyBundleResp.Content.ReadAsStringAsync())!;
            Assert.Equal(acc.AccountId, Guid.Parse(buyBundleNode["accountId"]!.GetValue<string>()));
            Assert.Equal("Gem", buyBundleNode["cost"]!["CurrencyType"]!.GetValue<string>());
            Assert.Equal(475, buyBundleNode["cost"]!["Amount"]!.GetValue<int>());
            Assert.Equal(initialGems - 475, buyBundleNode["State"]!["Wallet"]!["Gems"]!.GetValue<int>());
            Assert.Equal(5, buyBundleNode["State"]!["BundledChestsGranted"]!["count"]!.GetValue<int>());

            // 4) 非阶梯自定义数量按单箱基准价（100 钻/箱）结算
            var buyCustomResp = await http.PostAsJsonAsync("/api/app/chests/store-purchase", new { quantity = 3 });
            Assert.Equal(HttpStatusCode.OK, buyCustomResp.StatusCode);
            var buyCustomNode = JsonNode.Parse(await buyCustomResp.Content.ReadAsStringAsync())!;
            Assert.Equal(300, buyCustomNode["cost"]!["Amount"]!.GetValue<int>());
            Assert.Equal(initialGems - 475 - 300, buyCustomNode["State"]!["Wallet"]!["Gems"]!.GetValue<int>());
            Assert.Equal(3, buyCustomNode["State"]!["BundledChestsGranted"]!["count"]!.GetValue<int>());

            var unopenedNode = JsonNode.Parse(await http.GetStringAsync("/api/Chests/unopened"))!;
            Assert.Equal(initialChests + 8, unopenedNode["bundledUnopenedCount"]!.GetValue<int>());

            // 5) 非法数量（<=0 或超上限）返回 400 且不改变资产
            var zeroQtyResp = await http.PostAsJsonAsync("/api/app/chests/store-purchase", new { quantity = 0 });
            Assert.Equal(HttpStatusCode.BadRequest, zeroQtyResp.StatusCode);
            var overQtyResp = await http.PostAsJsonAsync("/api/app/chests/store-purchase", new { quantity = TempoNetEndpoints.MaxChestStorePurchaseQuantity + 1 });
            Assert.Equal(HttpStatusCode.BadRequest, overQtyResp.StatusCode);
            Assert.Equal(initialGems - 775, accounts.GetGems(acc));
            Assert.Equal(initialChests + 8, accounts.GetUnopenedChestCount(acc));

            // 6) 宝石余额不足时返回 400 + TN-40001，且不扣钻、不增箱
            accounts.SetGems(acc, 99);
            var poorChestResp = await http.PostAsJsonAsync("/api/app/chests/store-purchase", new { quantity = 1 });
            Assert.Equal(HttpStatusCode.BadRequest, poorChestResp.StatusCode);
            var poorChestNode = JsonNode.Parse(await poorChestResp.Content.ReadAsStringAsync())!;
            Assert.Equal("TN-40001", poorChestNode["code"]!.GetValue<string>());
            Assert.Equal(99, accounts.GetGems(acc));
            Assert.Equal(initialChests + 8, accounts.GetUnopenedChestCount(acc));

            // 7) SQLite 持久化校验
            using var reloadedDb = new Persistence(stateDbPath);
            using var reloaded = new AccountStore(reloadedDb);
            reloaded.LoadAllFromDb();
            var reloadedAcc = reloaded.FindByUsername("ChestBuyer")!;
            Assert.NotNull(reloadedAcc);
            Assert.Equal(99, reloaded.GetGems(reloadedAcc));
            Assert.Equal(initialChests + 8, reloaded.GetUnopenedChestCount(reloadedAcc));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_ALLOW_FREE_CHEST_GRANT", prevAllowFreeGrant);
            await CleanupHostAsync(app, http, stateDbPath);
        }
    }
}
