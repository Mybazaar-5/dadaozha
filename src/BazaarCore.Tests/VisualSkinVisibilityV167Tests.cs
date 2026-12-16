using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using BazaarCore.Mods;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Accounts;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// v16.7 视觉换肤皮肤包全链路可见性回归与源码契约测试：
/// 1. ServerModHost.ResolveModsDirectory 跳过空 data/mods 与空 server/mods，命中外层真实内置样例目录，同时保留显式空覆盖隔离性；
/// 2. 真实 Kestrel 端点 /api/mods/manifest、/api/workshop/mods、/api/workshop/visual-skins 均暴露隔离纯视觉皮肤包且携带 isVisualOnly 与 heroPortraitCount；
/// 3. 视觉换肤前端（visual-skin-studio.js / app.js / index.html / styles.css）零裸 /api/、兼容 sessionStorage Token、窄屏不裁切；
/// 4. deploy_remote.py 与 StandaloneServerHost.cs 具备内置样例增量同步（不删用户 Mod、且已下架旧版 vanessa-anime-skin）与 BAZAAR_MODS 显式注入。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class VisualSkinVisibilityV167Tests
{
    [Fact]
    public void ResolveModsDirectory_SkipsEmptyDataAndServerMods_AndRespectsExplicitOverride()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_mods_resolve_{Guid.NewGuid():N}");
        try
        {
            string pkgRoot = Path.Combine(tempRoot, "pkg");
            string dataDir = Path.Combine(pkgRoot, "data");
            string emptyDataMods = Path.Combine(dataDir, "mods");
            string serverDir = Path.Combine(pkgRoot, "server");
            string emptyServerMods = Path.Combine(serverDir, "mods");
            string realOuterMods = Path.Combine(pkgRoot, "mods");
            string sampleModDir = Path.Combine(realOuterMods, "sample-visual-skin");

            Directory.CreateDirectory(Path.Combine(emptyDataMods, "_disabled"));
            Directory.CreateDirectory(emptyServerMods);
            Directory.CreateDirectory(sampleModDir);
            File.WriteAllText(Path.Combine(sampleModDir, "mod.json"), "{\"id\":\"sample-visual-skin\",\"isVisualOnly\":true}");

            // 1. 前置 data/mods 与 server/mods 虽已存在但为空（含下划线辅助目录），必须跳过并命中外层真实 mods/
            string resolved = ServerModHost.ResolveModsDirectory(
                dataRoot: dataDir,
                explicitOverride: null,
                envModsOverride: null,
                currentDirOverride: serverDir,
                baseDirOverride: serverDir);

            Assert.Equal(Path.GetFullPath(realOuterMods), resolved, ignoreCase: true);
            Assert.True(ServerModHost.HasAnyValidModSubdirectory(realOuterMods));
            Assert.False(ServerModHost.HasAnyValidModSubdirectory(emptyDataMods));

            // 2. 若显式传入已存在的空 explicitOverride（单元测试常见空宿主隔离），必须继续尊重
            string explicitEmpty = Path.Combine(tempRoot, "explicit_empty_mods");
            Directory.CreateDirectory(explicitEmpty);
            string resolvedExplicit = ServerModHost.ResolveModsDirectory(
                dataRoot: dataDir,
                explicitOverride: explicitEmpty,
                envModsOverride: null,
                currentDirOverride: serverDir,
                baseDirOverride: serverDir);

            Assert.Equal(Path.GetFullPath(explicitEmpty), resolvedExplicit, ignoreCase: true);

            // 3. 若全部候选目录均不含任何真实 Mod，回退首个已存在目录
            File.Delete(Path.Combine(sampleModDir, "mod.json"));
            string resolvedAllEmpty = ServerModHost.ResolveModsDirectory(
                dataRoot: dataDir,
                explicitOverride: null,
                envModsOverride: null,
                currentDirOverride: serverDir,
                baseDirOverride: serverDir);

            Assert.Equal(Path.GetFullPath(emptyDataMods), resolvedAllEmpty, ignoreCase: true);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task IsolatedVisualSkinPack_IsVisibleInManifestWorkshopAndVisualSkinsEndpoints()
    {
        var fx = SharedGameDataFixture.Shared;
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_vskin_api_{Guid.NewGuid():N}");
        string tempState = Path.Combine(tempRoot, "state");
        string tempModsDir = Path.Combine(tempRoot, "mods");
        Directory.CreateDirectory(tempState);
        const string skinId = "synthetic-visual-skin";
        VisualSkinStudioTests.CreateSyntheticVisualSkinPack(Path.Combine(tempModsDir, skinId), skinId);

        WebApplication? app = null;
        HttpClient? http = null;
        Persistence? db = null;
        try
        {
            // 校验真实仓库已彻底下架 vanessa-anime-skin，同时自动解析仍命中真实仓库 mods/（mirror-world / clockwork-forge 等）
            string realRepoModsDir = Path.Combine(fx.RepoRoot, "mods");
            Assert.False(Directory.Exists(Path.Combine(realRepoModsDir, "vanessa-anime-skin")));
            string autoResolvedRepoMods = ServerModHost.ResolveModsDirectory(
                dataRoot: fx.DataDir,
                explicitOverride: null,
                envModsOverride: null,
                currentDirOverride: tempState,
                baseDirOverride: tempState);
            Assert.Equal(Path.GetFullPath(realRepoModsDir), autoResolvedRepoMods, ignoreCase: true);

            db = new Persistence(Path.Combine(tempState, "state.db"));
            var accounts = new AccountStore(db);
            var modHost = new ServerModHost(
                fx.Repo,
                fx.DataDir,
                tempState,
                fx.CreateValidCardIdsCopy(),
                modsRootOverride: tempModsDir);
            var validator = new WorkshopValidatorService(modHost);
            var guard = new AdminAccessGuard(_ => null);

            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(accounts);
            builder.Services.AddSingleton(new SessionStore());
            builder.Services.AddSingleton(modHost);
            builder.Services.AddSingleton(validator);
            builder.Services.AddSingleton(guard);

            app = builder.Build();
            ModEndpoints.Map(app);
            WorkshopEndpoints.Map(app);
            await app.StartAsync();

            string baseUrl = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };

            // 1. /api/mods/manifest（PC F8 工坊与安卓端核心清单）
            using (var resp = await http.GetAsync("/api/mods/manifest"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var mods = doc.RootElement.GetProperty("mods").EnumerateArray().ToList();
                var skin = mods.FirstOrDefault(m =>
                    string.Equals(m.GetProperty("id").GetString(), skinId, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(JsonValueKind.Object, skin.ValueKind);
                Assert.True(skin.GetProperty("isVisualOnly").GetBoolean());
                Assert.True(skin.GetProperty("heroPortraitCount").GetInt32() >= 1);
                Assert.True(skin.GetProperty("cardPatchCount").GetInt32() >= 2);
                Assert.False(skin.GetProperty("affectsGhostPool").GetBoolean());
            }

            // 2. /api/workshop/mods（Web 创意工坊「我的扩展包」列表）
            using (var resp = await http.GetAsync("/api/workshop/mods"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                var mods = doc.RootElement.GetProperty("mods").EnumerateArray().ToList();
                var skin = mods.FirstOrDefault(m =>
                    string.Equals(m.GetProperty("id").GetString(), skinId, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(JsonValueKind.Object, skin.ValueKind);
                Assert.True(skin.GetProperty("isVisualOnly").GetBoolean());
                Assert.True(skin.GetProperty("heroPortraitCount").GetInt32() >= 1);
                Assert.True(skin.GetProperty("patchCount").GetInt32() >= 2);
                Assert.True(skin.GetProperty("cardPatchCount").GetInt32() >= 2);
                Assert.False(skin.GetProperty("affectsGhostPool").GetBoolean());
            }

            // 3. /api/workshop/visual-skins（Web 视觉换肤工坊专用接口）
            using (var resp = await http.GetAsync("/api/workshop/visual-skins"))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                var packs = doc.RootElement.GetProperty("packs").EnumerateArray().ToList();
                var skin = packs.FirstOrDefault(p =>
                    string.Equals(p.GetProperty("id").GetString(), skinId, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(JsonValueKind.Object, skin.ValueKind);
                Assert.True(skin.GetProperty("isVisualOnly").GetBoolean());
                Assert.True(skin.GetProperty("heroPortraitCount").GetInt32() >= 1);
                Assert.True(skin.GetProperty("cardPatchCount").GetInt32() >= 2);

                var heroPortraits = skin.GetProperty("heroPortraits").EnumerateArray().ToList();
                Assert.Contains(heroPortraits, hp =>
                    string.Equals(hp.GetProperty("hero").GetString(), "Vanessa", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(hp.GetProperty("previewUrl").GetString()));
            }
        }
        finally
        {
            try { http?.Dispose(); } catch { }
            if (app != null)
            {
                try { await app.StopAsync(); } catch { }
                try { await app.DisposeAsync(); } catch { }
            }
            try { db?.Dispose(); } catch { }
            SqliteConnection.ClearAllPools();
            ModRuntimeHooks.ClearAll();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VisualSkinFrontendContract_NoHardcodedApiPaths_SupportsSessionToken_AndMobileVisible()
    {
        string repoRoot = SharedGameDataFixture.Shared.RepoRoot;
        string workshopDir = Path.Combine(repoRoot, "src", "BazaarServer", "wwwroot", "workshop");

        string vsJs = File.ReadAllText(Path.Combine(workshopDir, "visual-skin-studio.js"));
        string appJs = File.ReadAllText(Path.Combine(workshopDir, "app.js"));
        string indexHtml = File.ReadAllText(Path.Combine(workshopDir, "index.html"));
        string stylesCss = File.ReadAllText(Path.Combine(workshopDir, "styles.css"));

        // 1. visual-skin-studio.js 绝不允许裸写 fetch('/api/...) 或 window.location.href = `/api/...`
        Assert.DoesNotMatch(new Regex(@"fetch\s*\(\s*['""`]/api/"), vsJs);
        Assert.DoesNotMatch(new Regex(@"location\.href\s*=\s*['""`]/api/"), vsJs);
        Assert.Contains("function apiUrl(", vsJs);
        Assert.Contains("function resolveAssetUrl(", vsJs);
        Assert.Contains("sessionStorage.getItem('bazaar_workshop_token')", vsJs);
        Assert.Contains("window.VisualSkinStudio =", vsJs);
        Assert.DoesNotContain("badge-ok", vsJs);

        // 2. app.js 概览页展示纯视觉皮肤徽标并支持一键跳入视觉换肤工坊
        Assert.Contains("🎨 纯视觉皮肤", appJs);
        Assert.Contains("VisualSkinStudio.openPack", appJs);
        Assert.Contains("loadModsList,", appJs);

        // 3. index.html 将「视觉换肤」页签置于紧随「我的扩展包」之后的显著位置
        int idxOverview = indexHtml.IndexOf("data-tab=\"overview\"", StringComparison.Ordinal);
        int idxVisual = indexHtml.IndexOf("data-tab=\"visual-skins\"", StringComparison.Ordinal);
        int idxCards = indexHtml.IndexOf("data-tab=\"cards\"", StringComparison.Ordinal);
        Assert.True(idxOverview > 0 && idxVisual > idxOverview && idxVisual < idxCards,
            "「视觉换肤」页签应紧跟「我的扩展包」之后，确保手机与桌面端首屏立即可见。");

        // 4. styles.css 包含窄屏 tabbar 换行与移动端视觉换肤面板响应式规则
        Assert.Contains(".badge-skin", stylesCss);
        Assert.Contains("flex-wrap: wrap", stylesCss);
        Assert.Contains(".vs-hero-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }", stylesCss);
    }

    [Fact]
    public void DeployRemoteAndStandaloneHubContract_SyncBuiltinModsSafely_AndInjectBazaarMods()
    {
        string repoRoot = SharedGameDataFixture.Shared.RepoRoot;
        string deployPy = File.ReadAllText(Path.Combine(
            repoRoot, ".agents", "skills", "bazaar-release-pipeline", "scripts", "deploy_remote.py"));
        string hubHostCs = File.ReadAllText(Path.Combine(
            repoRoot, "src", "BazaarHub", "Services", "StandaloneServerHost.cs"));

        // 1. deploy_remote.py 同步与安卓对齐的内置样例 Mod 白名单（已下架 vanessa-anime-skin），且严禁清空整个远端 mods 根目录
        Assert.Contains("BUILTIN_SAMPLE_MODS", deployPy);
        Assert.DoesNotContain("\"vanessa-anime-skin\"", deployPy);
        Assert.Contains("\"mirror-world\"", deployPy);
        Assert.Contains("\"clockwork-forge\"", deployPy);
        Assert.Contains(".builtin_sync_sha256", deployPy);
        Assert.Contains("{q_root}/mods", deployPy);
        Assert.DoesNotContain("rm -rf {q_root}/mods", deployPy);

        // 2. StandaloneServerHost.cs 显式探测并传递 BAZAAR_MODS，跳过空目录
        Assert.Contains("public static string ResolveModsDirectory(", hubHostCs);
        Assert.Contains("public static bool HasAnyValidModSubdirectory(", hubHostCs);
        Assert.Contains("psi.Environment[\"BAZAAR_MODS\"] = modsDir;", hubHostCs);
    }
}
