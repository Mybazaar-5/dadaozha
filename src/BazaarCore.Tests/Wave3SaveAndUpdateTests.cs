using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarServer.Accounts;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Planner;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 3 存档跨端迁移（.bazaarsave.zip）、PC 独立保档/去误导文案与安卓双保险降级契约全量测试。
/// </summary>
public sealed class Wave3SaveAndUpdateTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave3SaveAndUpdateTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"BazaarWave3SaveTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        SaveBackupEndpoints.ClearRateBucketsForTesting();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // 忽略临时目录清理占用
        }
    }

    [Fact]
    public void ExportAndImport_FullRoundTrip_PreservesGameplayData_AndNeverLeaksSecrets()
    {
        string stateDir = Path.Combine(_tempRoot, "rt_state");
        Directory.CreateDirectory(stateDir);

        using var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
        using var accounts = new AccountStore(db);
        var rules = new PlayerRuleStore(db, modHost: null);
        var svc = new AccountSaveBackupService(db, accounts, rules);

        // 1. 构造含敏感字段 + 完整游戏数据的源账号
        var src = accounts.GetOrCreateByName("SourceHero");
        src.BoundEmail = "private-secret-user@example.org";
        src.AuthSecretHash = "pbkdf2$v1$60000$SUPER_SECRET_HASH_DO_NOT_EXPORT";
        src.RunsCompleted = 23;
        src.Victories = 15;
        src.Defeats = 8;
        src.BestDay = 14;
        src.Gems = 54321;
        src.UnopenedChestCount = 19;
        src.OpenedCardSkinIds.Add("skin_vanessa_gold_001");
        src.OpenedCardSkinIds.Add("skin_mak_foil_002");
        accounts.SaveAccount(src);

        string customRulesJson = """{"specialMode":"HextechAugments","isEndless":true,"startingGold":30}""";
        db.SaveAccountCustomRules(src.AccountId, customRulesJson);

        // 写入赛季进度与一条玩家编排镜像（直连测试库 SQLite 写入，不依赖 internal Persistence.ExecuteWrite）
        using (var conn = new SqliteConnection($"Data Source={db.DbPath}"))
        {
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO account_season_progress(account_id, season_id, experience, is_paid, claimed_free_tiers_json, claimed_paid_tiers_json, updated_at)
                    VALUES($aid, 3, 12500, 1, '[1,2,3]', '[1,2]', datetime('now'));
                    """;
                cmd.Parameters.AddWithValue("$aid", src.AccountId.ToString("D"));
                cmd.ExecuteNonQuery();
            }

            using (var cmd2 = conn.CreateCommand())
            {
                cmd2.CommandText = """
                    INSERT INTO player_ghost_lineups(lineup_id, account_id, name, days_count, lineup_json, created_at, updated_at)
                    VALUES('ln_test_01', $aid, '测试羊驼阵', 1, '{"name":"测试羊驼阵","days":[]}', datetime('now'), datetime('now'));
                    """;
                cmd2.Parameters.AddWithValue("$aid", src.AccountId.ToString("D"));
                cmd2.ExecuteNonQuery();
            }
        }

        // 2. 导出并验证零敏感字段泄露
        var exported = svc.ExportAccountBackupZip(src, sourcePlatform: "pc-test");
        Assert.NotNull(exported.ZipBytes);
        Assert.True(exported.ZipBytes.Length > 100);
        Assert.EndsWith(".bazaarsave.zip", exported.SuggestedFileName, StringComparison.OrdinalIgnoreCase);

        using (var ms = new MemoryStream(exported.ZipBytes, writable: false))
        using (var arch = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            Assert.Contains(arch.Entries, e => e.FullName == "manifest.json");
            Assert.Contains(arch.Entries, e => e.FullName == "account-save.json");
            foreach (var entry in arch.Entries)
            {
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                string content = sr.ReadToEnd();
                Assert.DoesNotContain("private-secret-user@example.org", content, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SUPER_SECRET_HASH_DO_NOT_EXPORT", content, StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(src.AccessToken))
                    Assert.DoesNotContain(src.AccessToken, content, StringComparison.Ordinal);
                if (!string.IsNullOrEmpty(src.RefreshToken))
                    Assert.DoesNotContain(src.RefreshToken, content, StringComparison.Ordinal);
            }
        }

        // 3. 构造独立目标账号（自带口令与邮箱），执行导入
        var dst = accounts.GetOrCreateByName("TargetDeviceUser");
        dst.BoundEmail = "target-own@example.net";
        dst.AuthSecretHash = "pbkdf2$v1$60000$TARGET_OWN_HASH_MUST_STAY";
        dst.RunsCompleted = 2;
        dst.Gems = 100;
        accounts.SaveAccount(dst);

        var imp = svc.ImportAccountBackupZip(dst, exported.ZipBytes, stateDir: stateDir, markImportedRunTainted: false);
        Assert.True(imp.Ok, $"导入应成功，实际失败：{imp.ErrorCode} - {imp.Message}");
        Assert.False(string.IsNullOrWhiteSpace(imp.AutoBackupFileName));
        Assert.Equal(1, imp.ImportedSeasonTracks);
        Assert.Equal(1, imp.ImportedGhostLineups);
        Assert.Equal(2, imp.ImportedCollectibles);

        // 4. 校验目标账号游戏进度已完整还原，且自身口令与邮箱毫发无损
        var reloaded = accounts.GetOrCreateByName("TargetDeviceUser");
        Assert.Equal(23, reloaded.RunsCompleted);
        Assert.Equal(15, reloaded.Victories);
        Assert.Equal(8, reloaded.Defeats);
        Assert.Equal(14u, reloaded.BestDay);
        Assert.Equal(54321, reloaded.Gems);
        Assert.Equal(19, reloaded.UnopenedChestCount);
        Assert.Contains("skin_vanessa_gold_001", reloaded.OpenedCardSkinIds);
        Assert.Contains("skin_mak_foil_002", reloaded.OpenedCardSkinIds);
        Assert.Equal("target-own@example.net", reloaded.BoundEmail);
        Assert.Equal("pbkdf2$v1$60000$TARGET_OWN_HASH_MUST_STAY", reloaded.AuthSecretHash);

        string loadedRules = db.LoadAccountCustomRules(dst.AccountId);
        Assert.Contains("HextechAugments", loadedRules, StringComparison.OrdinalIgnoreCase);

        // 验证导入前自动快照确实落盘在 state/save-backups/
        string snapDir = Path.Combine(stateDir, "save-backups");
        Assert.True(Directory.Exists(snapDir));
        Assert.Contains(Directory.GetFiles(snapDir, "auto_before_import_*.bazaarsave.zip"),
            p => Path.GetFileName(p).Equals(imp.AutoBackupFileName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Import_OfflineStandaloneSqliteArchive_ExtractsGameplayWithoutSecrets()
    {
        string srcDir = Path.Combine(_tempRoot, "offline_src");
        string dstDir = Path.Combine(_tempRoot, "offline_dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        string srcDbPath = Path.Combine(srcDir, "bazaar.db");
        using (var srcDb = new Persistence(srcDbPath))
        using (var srcAccs = new AccountStore(srcDb))
        {
            var a = srcAccs.GetOrCreateByName("OfflinePcPlayer");
            a.RunsCompleted = 9;
            a.Victories = 6;
            a.BestDay = 11;
            a.Gems = 8888;
            a.OpenedCardSkinIds.Add("skin_pyg_offline_99");
            a.AuthSecretHash = "pbkdf2$OFFLINE_HASH_NEVER_COPIED";
            srcAccs.SaveAccount(a);
            srcAccs.FlushPendingAccountSaves();
            srcDb.SaveAccountCustomRules(a.AccountId, """{"startingGold":77}""");
        }
        SqliteConnection.ClearAllPools();

        // 模拟 PC BazaarHub / Android 离线导出的 standalone/bazaar.db 压缩包（无 account-save.json）
        byte[] dbBytes = File.ReadAllBytes(srcDbPath);
        byte[] zipBytes = BuildZip(new Dictionary<string, byte[]>
        {
            ["manifest.json"] = Encoding.UTF8.GetBytes("""
                {
                  "format": "bazaar-save-backup",
                  "schemaVersion": 1,
                  "sourcePlatform": "pc-hub-offline",
                  "accountUsername": "OfflinePcPlayer",
                  "hasStandaloneDb": true
                }
                """),
            ["standalone/bazaar.db"] = dbBytes,
        });

        using var dstDb = new Persistence(Path.Combine(dstDir, "bazaar.db"));
        using var dstAccs = new AccountStore(dstDb);
        var dstRules = new PlayerRuleStore(dstDb, modHost: null);
        var svc = new AccountSaveBackupService(dstDb, dstAccs, dstRules);

        var target = dstAccs.GetOrCreateByName("AndroidPhonePlayer");
        target.AuthSecretHash = "pbkdf2$ANDROID_OWN_HASH";
        dstAccs.SaveAccount(target);

        var res = svc.ImportAccountBackupZip(target, zipBytes, stateDir: dstDir, markImportedRunTainted: false);
        Assert.True(res.Ok, $"跨格式离线库导入应成功，实际：{res.ErrorCode} - {res.Message}");

        var after = dstAccs.GetOrCreateByName("AndroidPhonePlayer");
        Assert.Equal(9, after.RunsCompleted);
        Assert.Equal(6, after.Victories);
        Assert.Equal(11u, after.BestDay);
        Assert.Equal(8888, after.Gems);
        Assert.Contains("skin_pyg_offline_99", after.OpenedCardSkinIds);
        Assert.Equal("pbkdf2$ANDROID_OWN_HASH", after.AuthSecretHash);
        Assert.Contains("77", dstDb.LoadAccountCustomRules(target.AccountId));
    }

    [Fact]
    public void Import_ForwardCompatibleFutureSchemaAndUnknownFields_SucceedsOnDowngrade()
    {
        string stateDir = Path.Combine(_tempRoot, "downgrade_state");
        Directory.CreateDirectory(stateDir);

        using var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
        using var accounts = new AccountStore(db);
        var rules = new PlayerRuleStore(db, modHost: null);
        var svc = new AccountSaveBackupService(db, accounts, rules);

        var src = accounts.GetOrCreateByName("FuturePlayer");
        src.RunsCompleted = 5;
        src.Gems = 1234;
        accounts.SaveAccount(src);

        // 先导出合法包，再人为升级 schemaVersion=2 并注入未知未来字段，模拟“新版导出 → 降级旧版导入”
        var exported = svc.ExportAccountBackupZip(src, sourcePlatform: "android-v17");
        byte[] futureZip = RewriteExportWithFutureFields(exported.ZipBytes, futureSchemaVersion: 2);

        var dst = accounts.GetOrCreateByName("DowngradedTarget");
        var res = svc.ImportAccountBackupZip(dst, futureZip, stateDir: stateDir, markImportedRunTainted: false);
        Assert.True(res.Ok, $"降级导入含未来新增字段的 v2 备份应平滑兼容，实际失败：{res.ErrorCode} - {res.Message}");
        Assert.Equal(5, accounts.GetOrCreateByName("DowngradedTarget").RunsCompleted);
        Assert.Equal(1234, accounts.GetOrCreateByName("DowngradedTarget").Gems);

        // 超出前向兼容上限（如 v999）必须拒绝
        byte[] invalidVerZip = RewriteExportWithFutureFields(exported.ZipBytes, futureSchemaVersion: 999);
        var badRes = svc.ImportAccountBackupZip(dst, invalidVerZip, stateDir: stateDir, markImportedRunTainted: false);
        Assert.False(badRes.Ok);
        Assert.Equal("UNSUPPORTED_VERSION", badRes.ErrorCode);
    }

    [Fact]
    public void Import_SecurityGuards_RejectZipSlip_ForbiddenExt_CorruptSqlite_AndTamperedSha()
    {
        string stateDir = Path.Combine(_tempRoot, "sec_state");
        Directory.CreateDirectory(stateDir);

        using var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
        using var accounts = new AccountStore(db);
        var rules = new PlayerRuleStore(db, modHost: null);
        var svc = new AccountSaveBackupService(db, accounts, rules);
        var acc = accounts.GetOrCreateByName("SecTester");

        // 1. Zip-Slip
        byte[] zipSlip = BuildZip(new Dictionary<string, byte[]>
        {
            ["../escape.txt"] = Encoding.UTF8.GetBytes("pwn"),
            ["manifest.json"] = Encoding.UTF8.GetBytes("""{"format":"bazaar-save-backup","schemaVersion":1}"""),
        });
        var r1 = svc.ImportAccountBackupZip(acc, zipSlip, stateDir: stateDir);
        Assert.False(r1.Ok);

        // 2. 禁止的可执行文件后缀
        byte[] exeZip = BuildZip(new Dictionary<string, byte[]>
        {
            ["manifest.json"] = Encoding.UTF8.GetBytes("""{"format":"bazaar-save-backup","schemaVersion":1}"""),
            ["evil.dll"] = Encoding.UTF8.GetBytes("MZ"),
        });
        var r2 = svc.ImportAccountBackupZip(acc, exeZip, stateDir: stateDir);
        Assert.False(r2.Ok);

        // 3. 损坏 SQLite 头
        byte[] badDbZip = BuildZip(new Dictionary<string, byte[]>
        {
            ["manifest.json"] = Encoding.UTF8.GetBytes("""{"format":"bazaar-save-backup","schemaVersion":1,"hasStandaloneDb":true}"""),
            ["standalone/bazaar.db"] = Encoding.UTF8.GetBytes("NOT_SQLITE_HEADER_BYTES"),
        });
        var r3 = svc.ImportAccountBackupZip(acc, badDbZip, stateDir: stateDir);
        Assert.False(r3.Ok);
        Assert.Equal("INVALID_SQLITE", r3.ErrorCode);

        // 4. 篡改 account-save.json 导致 SHA-256 校验失败
        var validExp = svc.ExportAccountBackupZip(acc, sourcePlatform: "test");
        byte[] tampered = TamperAccountJsonWithoutUpdatingSha(validExp.ZipBytes);
        var r4 = svc.ImportAccountBackupZip(acc, tampered, stateDir: stateDir);
        Assert.False(r4.Ok);
        Assert.Equal("CHECKSUM_MISMATCH", r4.ErrorCode);

        // 5. 非 ZIP 垃圾字节
        var r5 = svc.ImportAccountBackupZip(acc, Encoding.UTF8.GetBytes("NOT_A_ZIP_AT_ALL_0123456789"), stateDir: stateDir);
        Assert.False(r5.Ok);
    }

    [Fact]
    public void Import_PreImportAutoSnapshots_RotateToMaxFive()
    {
        string stateDir = Path.Combine(_tempRoot, "rotate_state");
        Directory.CreateDirectory(stateDir);

        using var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
        using var accounts = new AccountStore(db);
        var rules = new PlayerRuleStore(db, modHost: null);
        var svc = new AccountSaveBackupService(db, accounts, rules);
        var acc = accounts.GetOrCreateByName("RotateTester");

        var exp = svc.ExportAccountBackupZip(acc, sourcePlatform: "test");
        for (int i = 0; i < 7; i++)
        {
            var r = svc.ImportAccountBackupZip(acc, exp.ZipBytes, stateDir: stateDir);
            Assert.True(r.Ok, $"第 {i + 1} 次导入失败：{r.Message}");
            Thread.Sleep(15);
        }

        string snapDir = Path.Combine(stateDir, "save-backups");
        string[] files = Directory.GetFiles(snapDir, "auto_before_import_*.bazaarsave.zip");
        Assert.InRange(files.Length, 1, 5);
    }

    [Fact]
    public async Task SaveBackupEndpoints_HttpAuthAndRoundTrip_WorksEndToEnd()
    {
        string stateDir = Path.Combine(_tempRoot, "http_state");
        Directory.CreateDirectory(stateDir);

        using var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
        using var accounts = new AccountStore(db);
        var rules = new PlayerRuleStore(db, modHost: null);
        var sessions = new SessionStore();
        var plannerSessions = new PlannerSessionStore();

        var alice = accounts.GetOrCreateByName("HttpAlice");
        alice.RunsCompleted = 11;
        alice.Victories = 8;
        alice.Gems = 7777;
        accounts.SaveAccount(alice);

        var protectedAcc = accounts.GetOrCreateByName("LockedBob");
        protectedAcc.AuthSecretHash = "pbkdf2$LOCKED_PASSWORD_HASH";
        accounts.SaveAccount(protectedAcc);

        var target = accounts.GetOrCreateByName("HttpCharlie");

        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(accounts);
        builder.Services.AddSingleton(rules);
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton(plannerSessions);

        await using var app = builder.Build();
        SaveBackupEndpoints.Map(app);
        await app.StartAsync();

        string baseUrl = app.Urls.First().TrimEnd('/');
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

        // 1. 未认证 -> 401
        var unauthResp = await http.GetAsync("/api/account/save-backup/summary");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // 2. 错误 Bearer -> 401（绝不降级）
        using (var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/account/save-backup/summary"))
        {
            badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "invalid_token_xyz");
            var badResp = await http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        // 3. 有口令账号禁止仅凭 X-Username 冒充 -> 401
        using (var spoofReq = new HttpRequestMessage(HttpMethod.Get, "/api/account/save-backup/summary"))
        {
            spoofReq.Headers.TryAddWithoutValidation("X-Username", "LockedBob");
            var spoofResp = await http.SendAsync(spoofReq);
            Assert.Equal(HttpStatusCode.Unauthorized, spoofResp.StatusCode);
        }

        // 4. 有效 Bearer 查询摘要与导出
        using var sumReq = new HttpRequestMessage(HttpMethod.Get, "/api/account/save-backup/summary");
        sumReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", alice.AccessToken);
        var sumResp = await http.SendAsync(sumReq);
        Assert.Equal(HttpStatusCode.OK, sumResp.StatusCode);
        string sumJson = await sumResp.Content.ReadAsStringAsync();
        Assert.Contains("\"runsCompleted\":11", sumJson);
        Assert.Contains("\"gems\":7777", sumJson);

        using var expReq = new HttpRequestMessage(HttpMethod.Get, "/api/account/save-backup/export?platform=test");
        expReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", alice.AccessToken);
        var expResp = await http.SendAsync(expReq);
        Assert.Equal(HttpStatusCode.OK, expResp.StatusCode);
        Assert.True(expResp.Headers.Contains("X-Save-Backup-Sha256"));
        byte[] zipBytes = await expResp.Content.ReadAsByteArrayAsync();
        Assert.True(zipBytes.Length > 100);

        // 5. 用 Charlie 的有效 Bearer 导入 Alice 的存档
        using var impReq = new HttpRequestMessage(HttpMethod.Post, "/api/account/save-backup/import")
        {
            Content = new ByteArrayContent(zipBytes)
        };
        impReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        impReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.AccessToken);
        var impResp = await http.SendAsync(impReq);
        Assert.Equal(HttpStatusCode.OK, impResp.StatusCode);
        string impJson = await impResp.Content.ReadAsStringAsync();
        Assert.Contains("\"ok\":true", impJson);
        Assert.Contains("\"autoBackupFileName\"", impJson);

        var reloadedCharlie = accounts.GetOrCreateByName("HttpCharlie");
        Assert.Equal(11, reloadedCharlie.RunsCompleted);
        Assert.Equal(8, reloadedCharlie.Victories);
        Assert.Equal(7777, reloadedCharlie.Gems);

        await app.StopAsync();
    }

    [Fact]
    public void CrossRepoContract_NoMisleadingOneClickUpdateCopy_AndDualInsuranceWired()
    {
        string repoRoot = LocateRepoRoot();

        // 1. PC BazaarHub 与工坊：零“一键更新/自动升级”误导文案，且已接入独立存档与残留清理
        string hubProj = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarHub", "BazaarHub.csproj"));
        string quickLaunch = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarHub", "UI", "QuickLaunchPage.cs"));
        string updateSyncPage = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarHub", "UI", "UpdateSyncPage.cs"));
        string mainForm = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarHub", "UI", "MainForm.cs"));
        string standaloneHost = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarHub", "Services", "StandaloneServerHost.cs"));
        string workshopHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarServer", "wwwroot", "workshop", "index.html"));
        string plannerHtml = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarServer", "wwwroot", "planner", "index.html"));
        string plannerJs = File.ReadAllText(Path.Combine(repoRoot, "src", "BazaarServer", "wwwroot", "planner", "planner.js"));

        Assert.DoesNotContain("增量热更新器", hubProj);
        Assert.DoesNotContain("同步更新并启动游戏", quickLaunch);
        Assert.DoesNotContain("更新与 Mod 增量同步", updateSyncPage);
        Assert.DoesNotContain("更新与 Mod 同步", mainForm);
        Assert.DoesNotContain("一键更新进游戏", workshopHtml);

        Assert.Contains("GetDefaultPersistentStateDirectory", standaloneHost);
        Assert.Contains("ResolveAndMigrateStateDirectory", standaloneHost);
        Assert.True(File.Exists(Path.Combine(repoRoot, "src", "BazaarHub", "Services", "UpdateArtifactHygieneService.cs")));
        Assert.True(File.Exists(Path.Combine(repoRoot, "src", "BazaarHub", "Services", "SaveBackupService.cs")));
        Assert.Contains("btnSaveBackup", plannerHtml);
        Assert.Contains("/api/account/save-backup/export", plannerJs);
        Assert.Contains("/api/account/save-backup/import", plannerJs);

        // 2. 群机器人仓库（如本机存在）：严禁再说“BazaarHub 一键安装/更新”或“永久链接自动更新”
        string botDefaultsPath = @"E:\bazaar-group-bot\bot\defaults.py";
        if (File.Exists(botDefaultsPath))
        {
            string botDefaults = File.ReadAllText(botDefaultsPath);
            Assert.DoesNotContain("一键安装/更新", botDefaults);
            Assert.DoesNotContain("永久链接自动更新", botDefaults);
            Assert.DoesNotContain("暂未内置一键导出/导入存档", botDefaults);
            Assert.Contains("LOCALAPPDATA", botDefaults);
            Assert.Contains("Download/TheBazaarSave/", botDefaults);
        }

        // 3. 安卓端仓库（如本机存在）：保险 A（Download/TheBazaarSave + SAF + 冷启动恢复横幅）与保险 B（hasFragileUserData=0x0101059A）
        string androidRoot = @".-android";
        if (Directory.Exists(androidRoot))
        {
            string buildApkPy = File.ReadAllText(Path.Combine(androidRoot, "scripts", "build_android_apk.py"));
            string companionManifest = File.ReadAllText(Path.Combine(androidRoot, "companion", "AndroidManifest.xml"));
            string bootstrapJava = File.ReadAllText(Path.Combine(androidRoot, "launcher-java", "com", "bazaar", "selfhosted", "BazaarBootstrapActivity.java"));
            string backupMgrJava = File.ReadAllText(Path.Combine(androidRoot, "launcher-java", "com", "bazaar", "selfhosted", "BazaarSaveBackupManager.java"));
            string consoleHtml = File.ReadAllText(Path.Combine(androidRoot, "assets", "bazaar_console.html"));

            Assert.Contains("0x0101059A", buildApkPy);
            Assert.Contains("hasFragileUserData", buildApkPy);
            Assert.Contains("android:hasFragileUserData=\"true\"", companionManifest);
            Assert.Contains("REQ_PICK_SAVE_SAF", bootstrapJava);
            Assert.Contains("probeColdStartRecoveryBannerAsync", bootstrapJava);
            Assert.Contains("TheBazaarSave", backupMgrJava);
            Assert.Contains("/api/account/save-backup/export", consoleHtml);
        }
    }

    // ── 辅助方法 ──────────────────────────────────────────────────────────────

    private static byte[] BuildZip(Dictionary<string, byte[]> entries)
    {
        using var ms = new MemoryStream();
        using (var arch = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach (var kv in entries)
            {
                var e = arch.CreateEntry(kv.Key, CompressionLevel.Optimal);
                using var s = e.Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        }
        return ms.ToArray();
    }

    private static byte[] RewriteExportWithFutureFields(byte[] originalZip, int futureSchemaVersion)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using (var inMs = new MemoryStream(originalZip, writable: false))
        using (var arch = new ZipArchive(inMs, ZipArchiveMode.Read))
        {
            foreach (var e in arch.Entries)
            {
                using var s = e.Open();
                using var copy = new MemoryStream();
                s.CopyTo(copy);
                files[e.FullName] = copy.ToArray();
            }
        }

        var payloadNode = JsonNode.Parse(files["account-save.json"])!.AsObject();
        payloadNode["schemaVersion"] = futureSchemaVersion;
        payloadNode["futureSystemFieldV99"] = new JsonObject { ["enabled"] = true, ["tag"] = "future_downgrade_safe" };
        if (payloadNode["career"] is JsonObject careerObj)
        {
            careerObj["futureCosmeticV99"] = "rainbow_frame";
        }
        byte[] newPayloadBytes = Encoding.UTF8.GetBytes(payloadNode.ToJsonString());
        string newSha = Convert.ToHexString(SHA256.HashData(newPayloadBytes)).ToLowerInvariant();

        var manifestNode = JsonNode.Parse(files["manifest.json"])!.AsObject();
        manifestNode["schemaVersion"] = futureSchemaVersion;
        manifestNode["contentSha256"] = newSha;
        manifestNode["futureManifestFlag"] = true;
        byte[] newManifestBytes = Encoding.UTF8.GetBytes(manifestNode.ToJsonString());

        files["account-save.json"] = newPayloadBytes;
        files["manifest.json"] = newManifestBytes;
        return BuildZip(files);
    }

    private static byte[] TamperAccountJsonWithoutUpdatingSha(byte[] originalZip)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using (var inMs = new MemoryStream(originalZip, writable: false))
        using (var arch = new ZipArchive(inMs, ZipArchiveMode.Read))
        {
            foreach (var e in arch.Entries)
            {
                using var s = e.Open();
                using var copy = new MemoryStream();
                s.CopyTo(copy);
                files[e.FullName] = copy.ToArray();
            }
        }

        string text = Encoding.UTF8.GetString(files["account-save.json"]);
        files["account-save.json"] = Encoding.UTF8.GetBytes(text + " ");
        return BuildZip(files);
    }

    [Fact]
    public async Task LargeOver10Mb_PcOfflineBackup_WithMultiAccountAndRank_ImportsCleanlyViaHttpAndAndroidOfflineReplace()
    {
        string pcStateDir = Path.Combine(_tempRoot, "pc_large_state");
        string dstHttpDir = Path.Combine(_tempRoot, "android_http_state");
        string dstAndroidOfflineDir = Path.Combine(_tempRoot, "android_offline_state");
        Directory.CreateDirectory(pcStateDir);
        Directory.CreateDirectory(dstHttpDir);
        Directory.CreateDirectory(dstAndroidOfflineDir);

        string srcDbPath = Path.Combine(pcStateDir, "bazaar.db");
        using (var srcDb = new Persistence(srcDbPath))
        using (var srcAccs = new AccountStore(srcDb))
        {
            // 多账号共存场景：旧号在先、目标排位主号在后，验证导入精准匹配 manifest.playerName（而非抓错账号）
            var decoy = srcAccs.GetOrCreateByName("OldTrialAccount");
            decoy.RunsCompleted = 1;
            decoy.Gems = 100;
            srcAccs.SaveAccount(decoy);

            var mainAcc = srcAccs.GetOrCreateByName("草泥马");
            mainAcc.RunsCompleted = 42;
            mainAcc.Victories = 31;
            mainAcc.Defeats = 11;
            mainAcc.BestDay = 15;
            mainAcc.Gems = 98765;
            mainAcc.LocalRankTier = 3;      // Diamond
            mainAcc.LocalRankDivision = 2;  // II
            mainAcc.LocalRankPoints = 3;    // 3 Stars
            mainAcc.LocalRankRating = 2150;
            mainAcc.LocalRankDisplayEnabled = true;
            mainAcc.OpenedCardSkinIds.Add("skin_vanessa_rank_master");
            srcAccs.SaveAccount(mainAcc);
            srcAccs.FlushPendingAccountSaves();
            srcDb.SaveAccountCustomRules(mainAcc.AccountId, """{"startingGold":188}""");

            // 向数据库写入不可压缩随机回放 BLOB，使压缩后的 .bazaarsave.zip 真实超过 10 MB（复现 9.78 MB 群友实况）
            var rng = new Random(20261214);
            byte[] noiseBlob = new byte[1024 * 1024];
            using (var rawConn = new SqliteConnection($"Data Source={srcDbPath}"))
            {
                rawConn.Open();
                using var tx = rawConn.BeginTransaction();
                using (var createCmd = rawConn.CreateCommand())
                {
                    createCmd.Transaction = tx;
                    createCmd.CommandText = "CREATE TABLE IF NOT EXISTS _test_large_blobs (id INTEGER PRIMARY KEY, payload BLOB);";
                    createCmd.ExecuteNonQuery();
                }

                for (int i = 0; i < 11; i++)
                {
                    rng.NextBytes(noiseBlob);
                    using var ins = rawConn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT INTO _test_large_blobs (payload) VALUES ($p);";
                    ins.Parameters.AddWithValue("$p", noiseBlob);
                    ins.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        SqliteConnection.ClearAllPools();

        // 按 PC BazaarHub 离线导出格式打包（manifest 同时含 playerName / accountUsername，不含 bazaar.db-shm）
        string exportedZipPath = Path.Combine(_tempRoot, "pc_large_11mb.bazaarsave.zip");
        string dbSha;
        long dbLen;
        using (var fs = File.OpenRead(srcDbPath))
        {
            dbLen = fs.Length;
            dbSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
        byte[] manifestBytes = Encoding.UTF8.GetBytes($$"""
            {
              "format": "bazaar-save-backup",
              "schemaVersion": 1,
              "source": "pc-hub-offline",
              "sourcePlatform": "pc-hub-offline",
              "playerName": "草泥马",
              "hasStandaloneDb": true,
              "files": [
                { "path": "standalone/bazaar.db", "sizeBytes": {{dbLen}}, "sha256": "{{dbSha}}" }
              ]
            }
            """);
        using (var zipFs = File.Create(exportedZipPath))
        using (var arch = new ZipArchive(zipFs, ZipArchiveMode.Create))
        {
            var me = arch.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using (var s = me.Open()) s.Write(manifestBytes, 0, manifestBytes.Length);

            var de = arch.CreateEntry("standalone/bazaar.db", CompressionLevel.Optimal);
            using (var s = de.Open())
            using (var src = File.OpenRead(srcDbPath))
                src.CopyTo(s);
        }

        long zipBytesLen = new FileInfo(exportedZipPath).Length;
        Assert.True(zipBytesLen > 10L * 1024 * 1024, $"测试压缩包应真实超过 10 MB，实际 {zipBytesLen / (1024.0 * 1024.0):F2} MB");

        // 通道 A：走真实 HTTP Kestrel POST /api/account/save-backup/import 流式导入到手机目标账号
        SaveBackupEndpoints.ClearRateBucketsForTesting();
        using (var dstDb = new Persistence(Path.Combine(dstHttpDir, "bazaar.db")))
        using (var dstAccs = new AccountStore(dstDb))
        {
            var dstRules = new PlayerRuleStore(dstDb, modHost: null);
            var sessions = new SessionStore();
            var plannerSessions = new PlannerSessionStore();
            var phoneAcc = dstAccs.GetOrCreateByName("安卓端_草泥马");

            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(dstDb);
            builder.Services.AddSingleton(dstAccs);
            builder.Services.AddSingleton(dstRules);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddSingleton(plannerSessions);

            await using var app = builder.Build();
            SaveBackupEndpoints.Map(app);
            await app.StartAsync();

            try
            {
                string baseUrl = app.Urls.First();
                using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromMinutes(2) };
                using var fileStream = File.OpenRead(exportedZipPath);
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/account/save-backup/import")
                {
                    Content = new StreamContent(fileStream, 65536),
                };
                req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
                req.Headers.Add("X-Bazaar-Username-Utf8", Uri.EscapeDataString("安卓端_草泥马"));
                req.Headers.Add("X-Username-B64", Convert.ToBase64String(Encoding.UTF8.GetBytes("安卓端_草泥马")));

                var resp = await http.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();
                Assert.True(resp.IsSuccessStatusCode, $">10 MB PC 存档 HTTP 流式导入必须成功，实际 {(int)resp.StatusCode}: {body}");

                var restored = dstAccs.GetOrCreateByName("安卓端_草泥马");
                Assert.Equal(42, restored.RunsCompleted);
                Assert.Equal(31, restored.Victories);
                Assert.Equal(15u, restored.BestDay);
                Assert.Equal(98765, restored.Gems);
                Assert.Equal(3, restored.LocalRankTier);
                Assert.Equal(2, restored.LocalRankDivision);
                Assert.Equal(3, restored.LocalRankPoints);
                Assert.Equal(2150, restored.LocalRankRating);
                Assert.True(restored.LocalRankDisplayEnabled);
                Assert.Contains("skin_vanessa_rank_master", restored.OpenedCardSkinIds);
                Assert.Contains("188", dstDb.LoadAccountCustomRules(phoneAcc.AccountId));
            }
            finally
            {
                await app.StopAsync();
            }
        }

        // 通道 B：模拟安卓启动大厅离线替换 files/state/bazaar.db + 删除旧 -shm + SQL 探测并切到原账号读取排位
        string androidDbTarget = Path.Combine(dstAndroidOfflineDir, "bazaar.db");
        File.WriteAllText(Path.Combine(dstAndroidOfflineDir, "bazaar.db-shm"), "STALE_SHM");
        using (var arch = ZipFile.OpenRead(exportedZipPath))
        {
            Assert.Null(arch.GetEntry("standalone/bazaar.db-shm"));
            arch.GetEntry("standalone/bazaar.db")!.ExtractToFile(androidDbTarget, overwrite: true);
        }
        File.Delete(Path.Combine(dstAndroidOfflineDir, "bazaar.db-shm"));

        using (var androidDb = new Persistence(androidDbTarget))
        using (var androidAccs = new AccountStore(androidDb))
        {
            string detectedUser;
            using (var rawConn = new SqliteConnection($"Data Source={androidDbTarget};Mode=ReadOnly"))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                cmd.CommandText = """
                    SELECT username FROM accounts
                    ORDER BY CASE WHEN LOWER(username) = LOWER($pref) AND $pref != '' THEN 0
                                  WHEN LOWER(username) != 'guest' THEN 1 ELSE 2 END ASC,
                             last_seen DESC
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$pref", "草泥马");
                detectedUser = cmd.ExecuteScalar() as string ?? "";
            }
            Assert.Equal("草泥马", detectedUser);

            var acc = androidAccs.GetOrCreateByName(detectedUser);
            Assert.Equal(3, acc.LocalRankTier);
            Assert.Equal(2, acc.LocalRankDivision);
            Assert.Equal(3, acc.LocalRankPoints);
            Assert.Equal(2150, acc.LocalRankRating);
            Assert.Equal(42, acc.RunsCompleted);
            Assert.Equal(98765, acc.Gems);
        }
        SqliteConnection.ClearAllPools();
    }

    private static string LocateRepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(cur); i++)
        {
            if (File.Exists(Path.Combine(cur, "src", "BazaarServer", "BazaarServer.csproj")))
                return cur;
            cur = Directory.GetParent(cur)?.FullName;
        }
        return @".";
    }
}
