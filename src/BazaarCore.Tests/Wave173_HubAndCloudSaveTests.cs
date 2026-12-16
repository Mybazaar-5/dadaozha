using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Accounts;
using BazaarServer.Endpoints;
using BazaarServer.Services;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 173 PC 启动器 BazaarHub 高 DPI / 云存档 Bug-10 端到端契约回归测试：
/// 1. 运行真实 BazaarHub.exe --self-test 验证全部 25 项（含 4K 高 DPI 布局限幅、savedAtUtc 时间解析与自动同步防覆盖冲突矩阵）；
/// 2. 启动真实内存 Kestrel BazaarServer（OssDistributionEndpoints + AccountStore），加载真实 BazaarHub.dll 中的
///    CloudSaveSyncService 执行无 Mock 端到端登录 → upload-init(uploadToken) → PUT → upload-commit(uploadToken) →
///    status(savedAtUtc 非「未知时间」) → download 解密还原 + 409 冲突拦截全链路验证；
/// 3. 验证 HubPreferences.AutoSyncCloudSave 默认关闭与 CloudSaveAutoSyncPolicy 纯函数防丢档契约。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave173_HubAndCloudSaveTests : IClassFixture<BazaarHubExecutableFixture>
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly BazaarHubExecutableFixture _fx;

    public Wave173_HubAndCloudSaveTests(BazaarHubExecutableFixture fx) => _fx = fx;

    [Fact]
    public void Wave173_BazaarHub_SelfTest_PassesAll25CasesIncluding4KDpiAndAutoSync()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (exitCode, stdout, stderr) = _fx.RunHubCli("--self-test", timeoutMs: 90000);
        Assert.True(exitCode == 0, $"BazaarHub --self-test 失败 (ExitCode={exitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");

        int passCount = stdout.Split('\n').Count(line => line.TrimStart().StartsWith("[PASS]", StringComparison.Ordinal));
        Assert.True(passCount >= 25, $"预期至少通过 25 项自检用例（含 Case 24/25），实际 {passCount} 项：\n{stdout}");
        Assert.Contains("24.", stdout, StringComparison.Ordinal);
        Assert.Contains("25.", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave173_Bug10_RealHubCloudSaveClient_AgainstRealServerOssEndpoints_UploadAndTimestampSucceed()
    {
        if (!OperatingSystem.IsWindows()) return;

        string tempDir = Path.Combine(Path.GetTempPath(), $"w173_cloud_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var ossCfg = OssConfig.CreateNormalized(
            bucket: "w173-cloud-e2e-bucket",
            endpoint: "oss-cn-beijing.aliyuncs.com",
            accessKeyId: "LTAI_W173_E2E_AK",
            accessKeySecret: "W173_E2E_SECRET_KEY",
            transferMaxBytes: 16L * 1024 * 1024);

        WebApplication? app = null;
        var alc = new AssemblyLoadContext($"Wave173_Hub_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            // 1. 启动真实 BazaarServer Kestrel 宿主（挂载真实 OssDistributionEndpoints + AccountStore + /api/auth/login/user）
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            string dbPath = Path.Combine(tempDir, "bazaar.db");
            var persistence = new Persistence(dbPath);
            builder.Services.AddSingleton(persistence);
            builder.Services.AddSingleton<AccountStore>();

            app = builder.Build();
            var accounts = app.Services.GetRequiredService<AccountStore>();

            app.MapPost("/api/auth/login/user", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                string username = doc.RootElement.GetProperty("username").GetString() ?? string.Empty;
                string password = doc.RootElement.GetProperty("password").GetString() ?? string.Empty;
                var login = accounts.LoginByNameWithSecret(username, password, clientKind: "hub");
                if (!login.Ok || login.Tokens == null)
                {
                    return Results.Json(new { ok = false, message = login.ErrorZh ?? "登录失败" }, statusCode: 401);
                }
                return Results.Json(new
                {
                    ok = true,
                    accessToken = login.Tokens.AccessToken,
                    refreshToken = login.Tokens.RefreshToken
                });
            });

            OssDistributionEndpoints.Map(app, tempDir, ossCfg);
            await app.StartAsync();

            string baseUrl = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            // 2. 拦截外发至 Aliyun OSS 预签名链接的 PUT/GET 到内存桶，同时将全部 /api/* 请求直通真实 Kestrel 服务端
            var ossBucket = new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            bool leakedAuthToOss = false;
            using var realInner = new HttpClientHandler();
            using var routingHandler = new OssInterceptingHandler(realInner, ossBucket, () => leakedAuthToOss = true);
            using var hubHttp = new HttpClient(routingHandler) { Timeout = TimeSpan.FromSeconds(20) };

            // 3. 加载真实 BazaarHub.dll 中的 CloudSaveSyncService
            string hubDll = Path.ChangeExtension(_fx.HubExePath, ".dll");
            Assert.True(File.Exists(hubDll), $"未找到 BazaarHub.dll：{hubDll}");
            using var dllStream = new MemoryStream(File.ReadAllBytes(hubDll));
            Assembly hubAsm = alc.LoadFromStream(dllStream);

            Type svcType = hubAsm.GetType("BazaarHub.Services.CloudSaveSyncService", throwOnError: true)!;
            Type prefsType = hubAsm.GetType("BazaarHub.Models.HubPreferences", throwOnError: true)!;

            // 核验自动同步开关默认关闭（安全默认）
            object defaultPrefs = Activator.CreateInstance(prefsType)!;
            bool defaultAutoSync = (bool)prefsType.GetProperty("AutoSyncCloudSave")!.GetValue(defaultPrefs)!;
            Assert.False(defaultAutoSync);

            string sessionPath = Path.Combine(tempDir, "cloud-session.dat");
            object cloudSvc = Activator.CreateInstance(svcType, new object?[] { hubHttp, sessionPath, "PC · Wave173Rig" })!;
            try
            {
                // 3A. 真实登录
                MethodInfo loginMethod = svcType.GetMethod("LoginAsync", BindingFlags.Public | BindingFlags.Instance)!;
                dynamic loginTask = loginMethod.Invoke(cloudSvc, new object?[] { baseUrl, "Wave173Player", "StrongPass!2026", CancellationToken.None })!;
                object loginRes = await loginTask;
                bool loginOk = (bool)loginRes.GetType().GetProperty("Ok")!.GetValue(loginRes)!;
                string loginMsg = (string)loginRes.GetType().GetProperty("Message")!.GetValue(loginRes)!;
                Assert.True(loginOk, $"真实服务端登录应成功：{loginMsg}");

                // 3B. 真实上传（必须通过真实 OssDistributionEndpoints 的 uploadToken 校验并返回非「未知时间」的 savedAtUtc）
                byte[] sampleZipPayload = Encoding.UTF8.GetBytes("PK\x03\x04WAVE173_REAL_END_TO_END_CLOUD_SAVE_PAYLOAD_001");
                string uploadZipPath = Path.Combine(tempDir, "pc_save_rev1.bazaarsave.zip");
                File.WriteAllBytes(uploadZipPath, sampleZipPayload);

                MethodInfo uploadMethod = svcType.GetMethod("UploadCloudSaveAsync", BindingFlags.Public | BindingFlags.Instance)!;
                dynamic upTask1 = uploadMethod.Invoke(cloudSvc, new object?[] { uploadZipPath, null, false, null, CancellationToken.None })!;
                object upRes1 = await upTask1;
                bool upOk1 = (bool)upRes1.GetType().GetProperty("Ok")!.GetValue(upRes1)!;
                long upRev1 = (long)upRes1.GetType().GetProperty("Revision")!.GetValue(upRes1)!;
                string upMsg1 = (string)upRes1.GetType().GetProperty("Message")!.GetValue(upRes1)!;
                object? upLatest1 = upRes1.GetType().GetProperty("Latest")!.GetValue(upRes1);

                Assert.True(upOk1, $"PC 端对接真实服务端 upload-init/upload-commit 必须成功（Bug-10 回归）：{upMsg1}");
                Assert.Equal(1L, upRev1);
                Assert.NotNull(upLatest1);
                string formattedTime1 = (string)upLatest1!.GetType().GetMethod("FormatLocalTime")!.Invoke(upLatest1, null)!;
                Assert.NotEqual("未知时间", formattedTime1);
                Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$", formattedTime1);
                Assert.False(leakedAuthToOss, "向 OSS 直传链接 PUT 时绝不可携带账号 Authorization 头");
                Assert.Single(ossBucket);

                // 3C. 真实状态查询（核验服务端返回的 savedAtUtc 正确解析，不显示「未知时间」）
                MethodInfo statusMethod = svcType.GetMethod("GetStatusAsync", BindingFlags.Public | BindingFlags.Instance)!;
                dynamic statusTask = statusMethod.Invoke(cloudSvc, new object?[] { CancellationToken.None })!;
                object statusRes = await statusTask;
                Assert.True((bool)statusRes.GetType().GetProperty("Ok")!.GetValue(statusRes)!);
                object? statusLatest = statusRes.GetType().GetProperty("Latest")!.GetValue(statusRes);
                Assert.NotNull(statusLatest);
                string statusFormattedTime = (string)statusLatest!.GetType().GetMethod("FormatLocalTime")!.Invoke(statusLatest, null)!;
                Assert.NotEqual("未知时间", statusFormattedTime);

                // 3D. 真实下载与端到端解密往返（逐字节一致）
                string restoredZipPath = Path.Combine(tempDir, "pc_restored_rev1.bazaarsave.zip");
                MethodInfo downloadMethod = svcType.GetMethod("DownloadCloudSaveAsync", BindingFlags.Public | BindingFlags.Instance)!;
                dynamic dlTask = downloadMethod.Invoke(cloudSvc, new object?[] { "latest", restoredZipPath, CancellationToken.None })!;
                object dlRes = await dlTask;
                bool dlOk = (bool)dlRes.GetType().GetProperty("Ok")!.GetValue(dlRes)!;
                string dlMsg = (string)dlRes.GetType().GetProperty("Message")!.GetValue(dlRes)!;
                Assert.True(dlOk, $"下载并解密真实服务端云存档应成功：{dlMsg}");
                Assert.Equal(sampleZipPayload, File.ReadAllBytes(restoredZipPath));
                Assert.False(leakedAuthToOss, "向 OSS 预签名链接 GET 时绝不可携带账号 Authorization 头");

                // 3E. 乐观并发冲突保护：用陈旧基线 expectedBaseRevision=0 且 forceOverwrite=false 上传必须被真实服务端 409 拦截
                dynamic conflictTask = uploadMethod.Invoke(cloudSvc, new object?[] { uploadZipPath, 0L, false, null, CancellationToken.None })!;
                object conflictRes = await conflictTask;
                Assert.False((bool)conflictRes.GetType().GetProperty("Ok")!.GetValue(conflictRes)!);
                Assert.True((bool)conflictRes.GetType().GetProperty("IsConflict")!.GetValue(conflictRes)!);
            }
            finally
            {
                (cloudSvc as IDisposable)?.Dispose();
            }
        }
        finally
        {
            try { alc.Unload(); } catch { }
            if (app != null)
            {
                try { await app.StopAsync(); } catch { }
                try { await app.DisposeAsync(); } catch { }
            }
            OssDistributionEndpoints.ClearStateForTesting();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class OssInterceptingHandler : DelegatingHandler
    {
        private readonly ConcurrentDictionary<string, byte[]> _bucket;
        private readonly Action _onAuthLeak;

        public OssInterceptingHandler(HttpMessageHandler inner, ConcurrentDictionary<string, byte[]> bucket, Action onAuthLeak)
            : base(inner)
        {
            _bucket = bucket;
            _onAuthLeak = onAuthLeak;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri? uri = request.RequestUri;
            if (uri != null && uri.Host.Contains("aliyuncs.com", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Headers.Authorization != null)
                {
                    _onAuthLeak();
                }

                string key = uri.AbsolutePath.TrimStart('/');
                if (request.Method == HttpMethod.Put)
                {
                    byte[] body = request.Content != null
                        ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
                        : Array.Empty<byte>();
                    _bucket[key] = body;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                if (request.Method == HttpMethod.Get)
                {
                    if (_bucket.TryGetValue(key, out byte[]? data))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(data)
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
