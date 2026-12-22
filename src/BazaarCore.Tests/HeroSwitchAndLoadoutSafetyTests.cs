using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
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
/// 英雄切换（含 Dooley / 鸡煲及全部 8 位可玩英雄）与配装资产目录安全性专项回归测试：
/// 覆盖白名单过滤、槽位类型校验、英雄皮肤归属校验、批量 equip-loadout 清洗以及历史脏数据读取自愈。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class HeroSwitchAndLoadoutSafetyTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static readonly string[] AllPlayableHeroIds =
    {
        "Vanessa", "Pygmalien", "Dooley", "Mak", "Stelle", "Jules", "Karnok", "Hero8",
    };

    private static string FindWhitelistFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            string p = Path.Combine(dir.FullName, "dist", "data", "valid_collectible_ids.json");
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException("dist/data/valid_collectible_ids.json not found");
    }

    private static async Task<(WebApplication App, HttpClient Http, string DbPath, AccountStore Accounts)> StartTempoNetWithGameDataAsync(
        GameDataRepository repo)
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"bazaar_hero_safety_{Guid.NewGuid():N}.db");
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
    public async Task DooleyAndAllEightHeroes_AllDooleySkinsWhitelistedAndEquippable()
    {
        var repo = TestInfrastructure.SharedGameDataFixture.Shared.Repo;
        var whitelist = JsonSerializer.Deserialize<List<TempoNetEndpoints.ValidCollectibleEntry>>(
            await File.ReadAllTextAsync(FindWhitelistFile()), JsonOpts)!;
        var whitelistIds = new HashSet<string>(
            whitelist.Select(x => AccountStore.NormalizeCollectibleId(x.Id)),
            StringComparer.OrdinalIgnoreCase);

        // 确认 GameData.db 中全部 Dooley HeroSkin 均在客户端白名单中（防止客户端 Addressables 缺键）
        var dbDooleySkins = repo.CollectiblesById.Values
            .Where(c => string.Equals(c.GetCanonicalCategoryKey(), "hero_skin", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(c.HeroId, "Dooley", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(dbDooleySkins);
        foreach (var skin in dbDooleySkins)
        {
            Assert.Contains(AccountStore.NormalizeCollectibleId(skin.Id), whitelistIds);
        }

        var (app, http, dbPath, _) = await StartTempoNetWithGameDataAsync(repo);
        try
        {
            var loginResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "DooleyTester" });
            loginResp.EnsureSuccessStatusCode();
            var loginJson = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginJson["AccessToken"]!.GetValue<string>());

            // 全部 8 位可玩英雄均在 owned 与 loadouts 返回中，且各英雄均可穿戴自己的白名单皮肤并正常卸下
            var ownedHeroes = JsonNode.Parse(await http.GetStringAsync("/api/Heroes/owned"))!
                .AsArray()
                .Select(x => x!["heroId"]!.GetValue<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string heroId in AllPlayableHeroIds)
            {
                Assert.Contains(heroId, ownedHeroes);

                var heroSkin = whitelist.First(x =>
                    string.Equals(x.Type, "hero_skin", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.HeroId, heroId, StringComparison.OrdinalIgnoreCase));

                var eqResp = await http.PostAsync($"/api/Loadouts/hero/{heroId}/equip/{heroSkin.Id}", null);
                eqResp.EnsureSuccessStatusCode();
                var eqJson = JsonNode.Parse(await eqResp.Content.ReadAsStringAsync())!;
                Assert.Equal(AccountStore.NormalizeCollectibleId(heroSkin.Id), eqJson["heroSkinId"]!.GetValue<string>());

                var uneqResp = await http.PostAsync($"/api/Loadouts/hero/{heroId}/unequip/{heroSkin.Id}", null);
                uneqResp.EnsureSuccessStatusCode();
                var uneqJson = JsonNode.Parse(await uneqResp.Content.ReadAsStringAsync())!;
                Assert.Equal("", uneqJson["heroSkinId"]!.GetValue<string>());
            }

            // 逐个验证 Dooley 全部皮肤均可合法装备
            foreach (var dooleySkin in dbDooleySkins)
            {
                var resp = await http.PostAsync($"/api/Loadouts/hero/Dooley/equip/{dooleySkin.Id}", null);
                resp.EnsureSuccessStatusCode();
                var dto = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal(AccountStore.NormalizeCollectibleId(dooleySkin.Id), dto["heroSkinId"]!.GetValue<string>());
            }
        }
        finally
        {
            await CleanupHostAsync(app, http, dbPath);
        }
    }

    [Fact]
    public async Task EquipCollectible_RejectsNonWhitelistAndCrossHeroSkins()
    {
        var repo = TestInfrastructure.SharedGameDataFixture.Shared.Repo;
        var whitelist = JsonSerializer.Deserialize<List<TempoNetEndpoints.ValidCollectibleEntry>>(
            await File.ReadAllTextAsync(FindWhitelistFile()), JsonOpts)!;
        var whitelistIds = new HashSet<string>(
            whitelist.Select(x => AccountStore.NormalizeCollectibleId(x.Id)),
            StringComparer.OrdinalIgnoreCase);

        // 找出存在于 GameData.db 但不在客户端白名单中的资产（S21 仅剩余黑名单变身皮肤 Skin_KAR_01_Creature: a416f947）
        var nonWhitelistItems = repo.CollectiblesById.Values
            .Where(c => !whitelistIds.Contains(AccountStore.NormalizeCollectibleId(c.Id)))
            .ToList();
        Assert.NotEmpty(nonWhitelistItems);
        Assert.Contains(nonWhitelistItems, c => string.Equals(c.Id, "a416f947-7a14-7134-cb12-74f1c402bcd6", StringComparison.OrdinalIgnoreCase));

        var vanessaSkin = whitelist.First(x => x.Type == "hero_skin" && string.Equals(x.HeroId, "Vanessa", StringComparison.OrdinalIgnoreCase));
        var dooleySkin = whitelist.First(x => x.Type == "hero_skin" && string.Equals(x.HeroId, "Dooley", StringComparison.OrdinalIgnoreCase));

        var (app, http, dbPath, _) = await StartTempoNetWithGameDataAsync(repo);
        try
        {
            var loginResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "EquipGuardTester" });
            loginResp.EnsureSuccessStatusCode();
            var loginJson = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginJson["AccessToken"]!.GetValue<string>());

            // 1) 所有非客户端白名单藏品（即使存在于 GameData.db）必须被 equip 拒绝（404）
            foreach (var bad in nonWhitelistItems)
            {
                string targetHero = string.IsNullOrWhiteSpace(bad.HeroId) ? "Dooley" : bad.HeroId;
                var badResp = await http.PostAsync($"/api/Loadouts/hero/{targetHero}/equip/{bad.Id}", null);
                Assert.Equal(HttpStatusCode.NotFound, badResp.StatusCode);
            }

            // 2) 跨英雄皮肤穿戴必须被拒绝（400），且不得污染原配置
            var validEq = await http.PostAsync($"/api/Loadouts/hero/Dooley/equip/{dooleySkin.Id}", null);
            validEq.EnsureSuccessStatusCode();

            var crossHeroOnDooley = await http.PostAsync($"/api/Loadouts/hero/Dooley/equip/{vanessaSkin.Id}", null);
            Assert.Equal(HttpStatusCode.BadRequest, crossHeroOnDooley.StatusCode);

            var crossHeroOnPyg = await http.PostAsync($"/api/Loadouts/hero/Pygmalien/equip/{dooleySkin.Id}", null);
            Assert.Equal(HttpStatusCode.BadRequest, crossHeroOnPyg.StatusCode);

            var dooleyLoadout = JsonNode.Parse(await http.GetStringAsync("/api/Loadouts/me/Dooley"))!;
            Assert.Equal(AccountStore.NormalizeCollectibleId(dooleySkin.Id), dooleyLoadout["heroSkinId"]!.GetValue<string>());
        }
        finally
        {
            await CleanupHostAsync(app, http, dbPath);
        }
    }

    [Fact]
    public async Task EquipLoadoutAndReadEndpoints_SanitizeInvalidSlotTypesCrossHeroAndLegacyPoisonedData()
    {
        var repo = TestInfrastructure.SharedGameDataFixture.Shared.Repo;
        var whitelist = JsonSerializer.Deserialize<List<TempoNetEndpoints.ValidCollectibleEntry>>(
            await File.ReadAllTextAsync(FindWhitelistFile()), JsonOpts)!;
        var whitelistIds = new HashSet<string>(
            whitelist.Select(x => AccountStore.NormalizeCollectibleId(x.Id)),
            StringComparer.OrdinalIgnoreCase);

        var validBoard = whitelist.First(x => x.Type == "board");
        var validCarpet = whitelist.First(x => x.Type == "carpet");
        var validCardBack = whitelist.First(x => x.Type == "card_back");
        var validDooleySkin = whitelist.First(x => x.Type == "hero_skin" && string.Equals(x.HeroId, "Dooley", StringComparison.OrdinalIgnoreCase));
        var validVanessaSkin = whitelist.First(x => x.Type == "hero_skin" && string.Equals(x.HeroId, "Vanessa", StringComparison.OrdinalIgnoreCase));
        // S21 全部 108 款地毯均已入白名单，DB 仅余 a416f947 (Skin_KAR_01_Creature) 非白名单；地毯脏数据用合法格式的非白名单合成 GUID 构造
        var nonWhitelistBlockedSkin = repo.CollectiblesById.Values.First(c =>
            string.Equals(c.Id, "a416f947-7a14-7134-cb12-74f1c402bcd6", StringComparison.OrdinalIgnoreCase));
        const string nonWhitelistCarpetId = "11111111-2222-3333-4444-555555555555";
        Assert.DoesNotContain(AccountStore.NormalizeCollectibleId(nonWhitelistCarpetId), whitelistIds);

        var (app, http, dbPath, accounts) = await StartTempoNetWithGameDataAsync(repo);
        try
        {
            var loginResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "LoadoutSanitizeTester" });
            loginResp.EnsureSuccessStatusCode();
            var loginJson = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!;
            string token = loginJson["AccessToken"]!.GetValue<string>();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 先给 Dooley 装一个合法棋盘
            (await http.PostAsync($"/api/Loadouts/hero/Dooley/equip/{validBoard.Id}", null)).EnsureSuccessStatusCode();

            // 1) 批量 equip-loadout：null 槽位保留原值，非法/错类型/跨英雄/非白名单槽位自动清洗为空字符串，合法槽位正常写入
            var batchResp = await http.PostAsJsonAsync("/api/Loadouts/hero/Dooley/equip-loadout", new
            {
                boardId = (string?)null,
                carpetId = nonWhitelistCarpetId,
                cardBackId = validCardBack.Id,
                toyId = validBoard.Id,           // 错类型（棋盘填入 toy）
                heroSkinId = validVanessaSkin.Id // 跨英雄皮肤填入 Dooley
            });
            batchResp.EnsureSuccessStatusCode();
            var batchDto = JsonNode.Parse(await batchResp.Content.ReadAsStringAsync())!;
            Assert.Equal(AccountStore.NormalizeCollectibleId(validBoard.Id), batchDto["boardId"]!.GetValue<string>());
            Assert.Equal("", batchDto["carpetId"]!.GetValue<string>());
            Assert.Equal(AccountStore.NormalizeCollectibleId(validCardBack.Id), batchDto["cardBackId"]!.GetValue<string>());
            Assert.Equal("", batchDto["toyId"]!.GetValue<string>());
            Assert.Equal("", batchDto["heroSkinId"]!.GetValue<string>());

            // 再通过 equip-loadout 写入合法 Dooley 皮肤与合法地毯，应正常生效
            var batchValidResp = await http.PostAsJsonAsync("/api/Loadouts/hero/Dooley/equip-loadout", new
            {
                carpetId = validCarpet.Id,
                heroSkinId = validDooleySkin.Id,
            });
            batchValidResp.EnsureSuccessStatusCode();
            var batchValidDto = JsonNode.Parse(await batchValidResp.Content.ReadAsStringAsync())!;
            Assert.Equal(AccountStore.NormalizeCollectibleId(validCarpet.Id), batchValidDto["carpetId"]!.GetValue<string>());
            Assert.Equal(AccountStore.NormalizeCollectibleId(validDooleySkin.Id), batchValidDto["heroSkinId"]!.GetValue<string>());

            // 2) 模拟历史遗留脏数据直接落盘（绕过新接口校验），验证读取端 (/api/Loadouts/me/{hero}、/api/Loadouts/me、/api/Bootstrap/app) 全量自愈
            var acc = accounts.FindByAccessToken(token);
            Assert.NotNull(acc);
            accounts.ApplyEquipLoadout(
                acc!, "Dooley",
                boardId: "deadbeefdeadbeefdeadbeefdeadbeef",
                carpetId: validBoard.Id,         // 错类型
                cardBackId: validCardBack.Id,    // 合法
                toyId: "",
                stashId: "",
                bankId: "",
                albumId: "",
                heroSkinId: validVanessaSkin.Id); // 跨英雄脏数据
            accounts.ApplyEquipLoadout(
                acc!, "Pygmalien",
                boardId: null, carpetId: null, cardBackId: null, toyId: null,
                stashId: null, bankId: null, albumId: null,
                heroSkinId: nonWhitelistBlockedSkin.Id); // 非白名单皮肤脏数据
            accounts.ApplyEquipLoadout(
                acc!, "Vanessa",
                boardId: null, carpetId: null, cardBackId: null, toyId: null,
                stashId: null, bankId: null, albumId: null,
                heroSkinId: validVanessaSkin.Id); // 合法数据应保留

            var dooleyRead = JsonNode.Parse(await http.GetStringAsync("/api/Loadouts/me/Dooley"))!;
            Assert.Equal("", dooleyRead["boardId"]!.GetValue<string>());
            Assert.Equal("", dooleyRead["carpetId"]!.GetValue<string>());
            Assert.Equal(AccountStore.NormalizeCollectibleId(validCardBack.Id), dooleyRead["cardBackId"]!.GetValue<string>());
            Assert.Equal("", dooleyRead["heroSkinId"]!.GetValue<string>());

            var allLoadouts = JsonNode.Parse(await http.GetStringAsync("/api/Loadouts/me"))!;
            var pygDto = allLoadouts["loadouts"]!.AsArray()
                .First(x => string.Equals(x!["heroId"]!.GetValue<string>(), "Pygmalien", StringComparison.OrdinalIgnoreCase))!;
            Assert.Equal("", pygDto["heroSkinId"]!.GetValue<string>());

            var vanDto = allLoadouts["loadouts"]!.AsArray()
                .First(x => string.Equals(x!["heroId"]!.GetValue<string>(), "Vanessa", StringComparison.OrdinalIgnoreCase))!;
            Assert.Equal(AccountStore.NormalizeCollectibleId(validVanessaSkin.Id), vanDto["heroSkinId"]!.GetValue<string>());

            // collection.heroSkinIds 只能包含合法且匹配对应英雄的皮肤
            var collectionSkinIds = allLoadouts["collection"]!["heroSkinIds"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
            Assert.Contains(AccountStore.NormalizeCollectibleId(validVanessaSkin.Id), collectionSkinIds);
            Assert.DoesNotContain(AccountStore.NormalizeCollectibleId(nonWhitelistBlockedSkin.Id), collectionSkinIds);

            // Bootstrap 同样返回已清洗的配装
            var boot = JsonNode.Parse(await http.GetStringAsync("/api/Bootstrap/app"))!;
            var bootDooley = boot["collection"]!["loadouts"]!["loadouts"]!.AsArray()
                .First(x => string.Equals(x!["heroId"]!.GetValue<string>(), "Dooley", StringComparison.OrdinalIgnoreCase))!;
            Assert.Equal("", bootDooley["heroSkinId"]!.GetValue<string>());
            Assert.Equal("", bootDooley["boardId"]!.GetValue<string>());
        }
        finally
        {
            await CleanupHostAsync(app, http, dbPath);
        }
    }

    [Fact]
    public void ResolveEffectiveStartHero_SupportsDooleyAndAllPlayableHeroes()
    {
        EHero[] playable =
        {
            EHero.Vanessa, EHero.Pygmalien, EHero.Dooley, EHero.Mak,
            EHero.Stelle, EHero.Jules, EHero.Karnok, EHero.Hero8,
        };

        foreach (EHero hero in playable)
        {
            Assert.Equal(hero, GameServerEndpoints.ResolveEffectiveStartHero(hero, null));
            Assert.Equal(hero, GameServerEndpoints.ResolveEffectiveStartHero(hero, new CustomRunRuleSet()));
        }
    }
}
