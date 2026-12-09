using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BazaarServer.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace BazaarCore.Tests;

/// <summary>
/// 验证安卓轻量化框架 APK 动态底包配置端点（GET /api/android/base-pack-config.json）：
/// - 外置文件缺失返回 404
/// - 合法 JSON 返回 200、正确响应头并仅透出白名单安全字段
/// - 非 https:// URL 自动剔除并记录警告
/// - 损坏 JSON / 非对象顶层 / 空文件 / 超大文件安全记录警告并返回 503，绝不崩溃服务端
/// </summary>
public sealed class AndroidBasePackConfigTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    [Fact]
    public async Task GetConfig_WhenFileMissing_Returns404WithoutWarning()
    {
        string tempDir = CreateTempDir("android_base_pack_missing");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartServerAsync(dataDir, logCollector);

            using var resp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
            Assert.True(resp.Headers.CacheControl?.NoStore ?? false);
            Assert.DoesNotContain(logCollector.Entries, e => e.Level >= LogLevel.Warning);
        }
        finally
        {
            await StopServerAsync(app, http, tempDir);
        }
    }

    [Fact]
    public async Task GetConfig_WhenValidJson_Returns200WithWhitelistAndRequiredHeaders()
    {
        string tempDir = CreateTempDir("android_base_pack_valid");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);

        string configPath = Path.Combine(dataDir, AndroidBasePackConfigEndpoints.ConfigFileName);
        string rawJson = """
        {
          "requiredPackVersion": "2026.05.01",
          "baseGameLabel": "测试底包 v1.0",
          "expectedFileName": "base-pack-sample.zip",
          "expectedSizeBytes": 2147483648,
          "quarkUrl": "https://example.com/s/sample-pack-id",
          "quarkCode": "test",
          "mirrorUrl": "https://mirror.example.org/packs/base-pack-sample.zip",
          "qqGroup": "000000000",
          "notice": "请优先使用示例网盘下载，核对文件体积后再导入。",
          "updatedAt": "2026-05-01T12:00:00Z",
          "internalSecret": "should-never-leak",
          "adminToken": "secret-token",
          "extraNested": { "danger": true }
        }
        """;
        File.WriteAllText(configPath, rawJson, Utf8NoBom);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartServerAsync(dataDir, logCollector);

            using var resp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("utf-8", resp.Content.Headers.ContentType?.CharSet, ignoreCase: true);

            Assert.NotNull(resp.Headers.CacheControl);
            Assert.True(resp.Headers.CacheControl!.Public);
            Assert.Equal(TimeSpan.FromSeconds(300), resp.Headers.CacheControl.MaxAge);

            string body = await resp.Content.ReadAsStringAsync();
            Assert.Contains("测试底包 v1.0", body, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Object, root.ValueKind);

            Assert.Equal("2026.05.01", root.GetProperty("requiredPackVersion").GetString());
            Assert.Equal("测试底包 v1.0", root.GetProperty("baseGameLabel").GetString());
            Assert.Equal("base-pack-sample.zip", root.GetProperty("expectedFileName").GetString());
            Assert.Equal(2147483648L, root.GetProperty("expectedSizeBytes").GetInt64());
            Assert.Equal("https://example.com/s/sample-pack-id", root.GetProperty("quarkUrl").GetString());
            Assert.Equal("test", root.GetProperty("quarkCode").GetString());
            Assert.Equal("https://mirror.example.org/packs/base-pack-sample.zip", root.GetProperty("mirrorUrl").GetString());
            Assert.Equal("000000000", root.GetProperty("qqGroup").GetString());
            Assert.Equal("请优先使用示例网盘下载，核对文件体积后再导入。", root.GetProperty("notice").GetString());
            Assert.Equal("2026-05-01T12:00:00Z", root.GetProperty("updatedAt").GetString());

            // 非白名单字段必须严格剔除
            Assert.False(root.TryGetProperty("internalSecret", out _));
            Assert.False(root.TryGetProperty("adminToken", out _));
            Assert.False(root.TryGetProperty("extraNested", out _));
            Assert.Equal(10, root.EnumerateObject().Count());
            Assert.DoesNotContain(logCollector.Entries, e => e.Level >= LogLevel.Warning);
        }
        finally
        {
            await StopServerAsync(app, http, tempDir);
        }
    }

    [Theory]
    [InlineData("http://example.com/insecure-pack")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.com/base-pack.zip")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative/path/pack.zip")]
    [InlineData("https://user:pass@example.com/phishing")]
    [InlineData("https://")]
    [InlineData("https://example.com\\evil")]
    public async Task GetConfig_NonHttpsUrl_IsAutomaticallyStrippedAndLogged(string unsafeUrl)
    {
        string tempDir = CreateTempDir("android_base_pack_unsafe_url");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);

        string configPath = Path.Combine(dataDir, AndroidBasePackConfigEndpoints.ConfigFileName);
        var payload = new Dictionary<string, object?>
        {
            ["requiredPackVersion"] = "2026.05.02",
            ["quarkUrl"] = unsafeUrl,
            ["mirrorUrl"] = "HTTPS://Mirror.Example.Org/safe-pack.zip",
            ["notice"] = "仅保留安全 HTTPS 链接",
        };
        File.WriteAllText(configPath, JsonSerializer.Serialize(payload), Utf8NoBom);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartServerAsync(dataDir, logCollector);

            using var resp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;

            Assert.False(root.TryGetProperty("quarkUrl", out _), $"非 https:// 链接未被剔除：{unsafeUrl}");
            Assert.Equal("https://Mirror.Example.Org/safe-pack.zip", root.GetProperty("mirrorUrl").GetString());
            Assert.Equal("2026.05.02", root.GetProperty("requiredPackVersion").GetString());
            Assert.Equal("仅保留安全 HTTPS 链接", root.GetProperty("notice").GetString());
            Assert.Contains(logCollector.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("quarkUrl", StringComparison.Ordinal));
        }
        finally
        {
            await StopServerAsync(app, http, tempDir);
        }
    }

    [Fact]
    public async Task GetConfig_EmptyOrInvalidTypedOptionalFields_AreSafelySanitized()
    {
        string tempDir = CreateTempDir("android_base_pack_field_types");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);

        string configPath = Path.Combine(dataDir, AndroidBasePackConfigEndpoints.ConfigFileName);
        string rawJson = """
        {
          "requiredPackVersion": "2026.05.03",
          "expectedSizeBytes": -128,
          "quarkUrl": "   ",
          "mirrorUrl": 12345,
          "qqGroup": "000000000"
        }
        """;
        File.WriteAllText(configPath, rawJson, Utf8NoBom);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartServerAsync(dataDir, logCollector);

            using var resp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal("2026.05.03", root.GetProperty("requiredPackVersion").GetString());
            Assert.Equal("000000000", root.GetProperty("qqGroup").GetString());
            Assert.False(root.TryGetProperty("expectedSizeBytes", out _));
            Assert.False(root.TryGetProperty("quarkUrl", out _));
            Assert.False(root.TryGetProperty("mirrorUrl", out _));
            Assert.Contains(logCollector.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("expectedSizeBytes", StringComparison.Ordinal));
            Assert.Contains(logCollector.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("mirrorUrl", StringComparison.Ordinal));
        }
        finally
        {
            await StopServerAsync(app, http, tempDir);
        }
    }

    [Theory]
    [InlineData("{ \"quarkUrl\": \"https://example.com/broken\"")]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("[\"https://example.com/array-root\"]")]
    [InlineData("\"string-root\"")]
    [InlineData("null")]
    [InlineData("12345")]
    public async Task GetConfig_CorruptedOrNonObjectJson_Returns503LogsWarningAndKeepsServerHealthy(string badContent)
    {
        string tempDir = CreateTempDir("android_base_pack_corrupt");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);

        string configPath = Path.Combine(dataDir, AndroidBasePackConfigEndpoints.ConfigFileName);
        File.WriteAllText(configPath, badContent, Utf8NoBom);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartServerAsync(dataDir, logCollector);

            using (var badResp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, badResp.StatusCode);
                Assert.True(badResp.Headers.CacheControl?.NoStore ?? false);
                Assert.Contains(logCollector.Entries, e => e.Level == LogLevel.Warning);
            }

            // 修复外置文件后，服务端进程持续可用并立即恢复 200 OK
            File.WriteAllText(configPath, """{"requiredPackVersion":"recovered","quarkUrl":"https://example.com/s/ok"}""", Utf8NoBom);
            using (var okResp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath))
            {
                Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
                using var doc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync());
                Assert.Equal("recovered", doc.RootElement.GetProperty("requiredPackVersion").GetString());
                Assert.Equal("https://example.com/s/ok", doc.RootElement.GetProperty("quarkUrl").GetString());
            }
        }
        finally
        {
            await StopServerAsync(app, http, tempDir);
        }
    }

    [Fact]
    public async Task GetConfig_OversizedFile_Returns503AndLogsWarning()
    {
        string tempDir = CreateTempDir("android_base_pack_oversized");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);

        string configPath = Path.Combine(dataDir, AndroidBasePackConfigEndpoints.ConfigFileName);
        string giantNotice = new('a', AndroidBasePackConfigEndpoints.MaxConfigFileBytes + 1024);
        File.WriteAllText(configPath, "{\"notice\":\"" + giantNotice + "\"}", Utf8NoBom);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartServerAsync(dataDir, logCollector);

            using var resp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
            Assert.True(resp.Headers.CacheControl?.NoStore ?? false);
            Assert.Contains(logCollector.Entries, e => e.Level == LogLevel.Warning);
        }
        finally
        {
            await StopServerAsync(app, http, tempDir);
        }
    }

    [Fact]
    public async Task GetConfig_SupportsUtf8BomAndDynamicPresenceWithoutRestart()
    {
        string tempDir = CreateTempDir("android_base_pack_bom_hot");
        string dataDir = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(dataDir);
        string configPath = Path.Combine(dataDir, AndroidBasePackConfigEndpoints.ConfigFileName);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartServerAsync(dataDir, logCollector);

            // 1. 初始缺失 -> 404
            using (var r1 = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath))
            {
                Assert.Equal(HttpStatusCode.NotFound, r1.StatusCode);
            }

            // 2. 运维按需放入带 UTF-8 BOM 的合法文件 -> 200
            File.WriteAllText(
                configPath,
                """{"requiredPackVersion":"bom-v1","quarkUrl":"https://example.com/s/bom"}""",
                Utf8WithBom);

            using (var r2 = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath))
            {
                Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
                using var doc = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
                Assert.Equal("bom-v1", doc.RootElement.GetProperty("requiredPackVersion").GetString());
                Assert.Equal("https://example.com/s/bom", doc.RootElement.GetProperty("quarkUrl").GetString());
            }

            // 3. 删除外置文件 -> 立即恢复 404
            File.Delete(configPath);
            using (var r3 = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath))
            {
                Assert.Equal(HttpStatusCode.NotFound, r3.StatusCode);
            }
        }
        finally
        {
            await StopServerAsync(app, http, tempDir);
        }
    }

    [Theory]
    [InlineData("https://example.com/s/pack", true, "https://example.com/s/pack")]
    [InlineData("  HTTPS://Example.ORG:8443/dl?v=1  ", true, "https://Example.ORG:8443/dl?v=1")]
    [InlineData("http://example.com/s/pack", false, "")]
    [InlineData("javascript:void(0)", false, "")]
    [InlineData("https://user:pass@example.com/pack", false, "")]
    [InlineData("https://example.com/a\nb", false, "")]
    [InlineData("", false, "")]
    [InlineData(null, false, "")]
    public void TryValidateHttpsUrl_EnforcesStrictHttpsPolicy(string? input, bool expectedValid, string expectedNormalized)
    {
        bool actual = AndroidBasePackConfigEndpoints.TryValidateHttpsUrl(input, out string normalized);
        Assert.Equal(expectedValid, actual);
        Assert.Equal(expectedNormalized, normalized);
    }

    [Theory]
    [InlineData("/android_base_pack_config.json", true)]
    [InlineData("//android_base_pack_config.json", true)]
    [InlineData("///android_base_pack_config.json", true)]
    [InlineData("/ANDROID_BASE_PACK_CONFIG.JSON", true)]
    [InlineData("/\\android_base_pack_config.json", true)]
    [InlineData("/\\\\android_base_pack_config.json", true)]
    [InlineData("/./android_base_pack_config.json", true)]
    [InlineData("/././android_base_pack_config.json", true)]
    [InlineData("/%61ndroid_base_pack_config.json", true)]
    [InlineData("/%5candroid_base_pack_config.json", true)]
    [InlineData("/%2fandroid_base_pack_config.json", true)]
    [InlineData("/%255candroid_base_pack_config.json", true)]
    [InlineData("/android_base_pack_config.json/", true)]
    [InlineData("/android_base_pack_config.json\\", true)]
    [InlineData("/android_base_pack_config.json.", true)]
    [InlineData("/android_base_pack_config.json ", true)]
    [InlineData("/android_base_pack_config.json%20", true)]
    [InlineData("/android_base_pack_config.json::$DATA", true)]
    [InlineData("/sub/dir/android_base_pack_config.json", true)]
    [InlineData("/bz-static-data//android_base_pack_config.json", true)]
    [InlineData("/android_base_pack_config.json?v=1", true)]
    [InlineData("android_base_pack_config.json", true)]
    [InlineData("/api/android/base-pack-config.json", false)]
    [InlineData("/manifest.json", false)]
    [InlineData("/cards.json", false)]
    [InlineData("/translations/zh-CN.bytes", false)]
    [InlineData("/android_base_pack_config.json.example", false)]
    [InlineData("/api/health?next=/android_base_pack_config.json", false)]
    [InlineData("/", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsBlockedStaticConfigPath_NormalizesAndClassifiesPathsAccurately(string? requestPath, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, AndroidBasePackConfigEndpoints.IsBlockedStaticConfigPath(requestPath));
    }

    [Fact]
    public async Task StaticFilesPipeline_BlocksAllDirectConfigBypassVariants_AndPreservesApiAndNormalStaticFiles()
    {
        string tempDir = CreateTempDir("android_base_pack_static_guard");
        string dataDir = Path.Combine(tempDir, "data");
        string nestedDir = Path.Combine(dataDir, "nested");
        Directory.CreateDirectory(nestedDir);

        string rawConfigJson = """
        {
          "requiredPackVersion": "2026.05.10",
          "quarkUrl": "https://example.com/s/safe-pack",
          "internalSecret": "should-never-leak"
        }
        """;
        File.WriteAllText(Path.Combine(dataDir, AndroidBasePackConfigEndpoints.ConfigFileName), rawConfigJson, Utf8NoBom);
        File.WriteAllText(Path.Combine(nestedDir, AndroidBasePackConfigEndpoints.ConfigFileName), """{"internalSecret":"nested-should-never-leak"}""", Utf8NoBom);
        File.WriteAllText(Path.Combine(dataDir, "manifest.json"), """{"version":"1.0.0","ok":true}""", Utf8NoBom);

        var logCollector = new InMemoryLogCollector();
        WebApplication? app = null;
        HttpClient? http = null;
        PhysicalFileProvider? fileProvider = null;
        try
        {
            fileProvider = new PhysicalFileProvider(dataDir);
            (app, http) = await StartServerWithStaticFilesAsync(dataDir, fileProvider, logCollector);
            Uri serverUri = http.BaseAddress!;

            // 使用原始 HTTP/1.1 TCP 报文发送路径，避免 .NET HttpClient/Uri 在客户端预先归一化多斜杠、点段或百分号编码
            (string Method, string RawTarget)[] blockedRequests =
            [
                ("GET", "/android_base_pack_config.json"),
                ("GET", "//android_base_pack_config.json"),
                ("GET", "///android_base_pack_config.json"),
                ("GET", "/ANDROID_BASE_PACK_CONFIG.JSON"),
                ("GET", "/%61ndroid_base_pack_config.json"),
                ("GET", "/%5candroid_base_pack_config.json"),
                ("GET", "/%2fandroid_base_pack_config.json"),
                ("GET", "/./android_base_pack_config.json"),
                ("GET", "/android_base_pack_config.json/"),
                ("GET", "/android_base_pack_config.json."),
                ("GET", "/android_base_pack_config.json%20"),
                ("GET", "/nested/android_base_pack_config.json"),
                ("GET", "/bz-static-data//android_base_pack_config.json"),
                ("HEAD", "//android_base_pack_config.json"),
            ];

            foreach (var (method, rawTarget) in blockedRequests)
            {
                var rawResp = await SendRawHttpRequestAsync(serverUri, method, rawTarget);
                Assert.True(
                    rawResp.StatusCode == HttpStatusCode.NotFound,
                    $"预期 {method} {rawTarget} 返回 404，实际返回 {(int)rawResp.StatusCode}，Body={rawResp.Body}");
                Assert.True(
                    rawResp.Headers.TryGetValue("Cache-Control", out string? cacheControl)
                    && cacheControl.Contains("no-store", StringComparison.OrdinalIgnoreCase),
                    $"预期 {method} {rawTarget} 包含 Cache-Control: no-store，实际为：{cacheControl ?? "<missing>"}");
                Assert.DoesNotContain("should-never-leak", rawResp.Body, StringComparison.Ordinal);
            }

            // 正常白名单 API 端点仍返回 200 且仅含净化后字段
            using (var apiResp = await http.GetAsync(AndroidBasePackConfigEndpoints.RoutePath))
            {
                Assert.Equal(HttpStatusCode.OK, apiResp.StatusCode);
                string apiBody = await apiResp.Content.ReadAsStringAsync();
                Assert.DoesNotContain("should-never-leak", apiBody, StringComparison.Ordinal);
                using var doc = JsonDocument.Parse(apiBody);
                Assert.Equal("2026.05.10", doc.RootElement.GetProperty("requiredPackVersion").GetString());
                Assert.Equal("https://example.com/s/safe-pack", doc.RootElement.GetProperty("quarkUrl").GetString());
                Assert.False(doc.RootElement.TryGetProperty("internalSecret", out _));
            }

            // 普通静态文件仍正常返回 200
            using (var staticResp = await http.GetAsync("/manifest.json"))
            {
                Assert.Equal(HttpStatusCode.OK, staticResp.StatusCode);
                string staticBody = await staticResp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(staticBody);
                Assert.Equal("1.0.0", doc.RootElement.GetProperty("version").GetString());
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            }
        }
        finally
        {
            await StopServerAsync(app, http, tempDir, fileProvider);
        }
    }

    private static async Task<(WebApplication App, HttpClient Http)> StartServerWithStaticFilesAsync(
        string dataDir,
        PhysicalFileProvider fileProvider,
        InMemoryLogCollector logCollector)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddProvider(logCollector);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        BazaarStaticDataPipeline.UseBazaarRoutePrefixStrip(app);
        app.UseRouting();
        AndroidBasePackConfigEndpoints.Map(app, dataDir);
        AndroidBasePackConfigEndpoints.UseBlockDirectStaticConfigAccess(app);
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            ServeUnknownFileTypes = true,
            DefaultContentType = "application/octet-stream",
        });

        await app.StartAsync();
        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        return (app, http);
    }

    private sealed record RawHttpResponse(HttpStatusCode StatusCode, Dictionary<string, string> Headers, string Body);

    private static async Task<RawHttpResponse> SendRawHttpRequestAsync(Uri serverUri, string method, string rawTarget)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(serverUri.Host, serverUri.Port);
        using NetworkStream stream = client.GetStream();

        string requestText =
            $"{method} {rawTarget} HTTP/1.1\r\n" +
            $"Host: {serverUri.Host}:{serverUri.Port}\r\n" +
            "Connection: close\r\n\r\n";
        byte[] requestBytes = Encoding.ASCII.GetBytes(requestText);
        await stream.WriteAsync(requestBytes);
        await stream.FlushAsync();

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        string rawResponse = Encoding.UTF8.GetString(ms.ToArray());

        int headerEnd = rawResponse.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(headerEnd > 0, $"收到非完整 HTTP 响应（{method} {rawTarget}）：{rawResponse}");

        string headerSection = rawResponse[..headerEnd];
        string body = rawResponse[(headerEnd + 4)..];
        string[] lines = headerSection.Split("\r\n", StringSplitOptions.None);
        Assert.True(lines.Length >= 1, $"响应缺少状态行（{method} {rawTarget}）");

        string[] statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        Assert.True(statusParts.Length >= 2, $"无法解析状态行：{lines[0]}");
        Assert.True(int.TryParse(statusParts[1], out int statusCode), $"无法解析状态码：{lines[0]}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colonIdx = lines[i].IndexOf(':');
            if (colonIdx <= 0)
                continue;

            string key = lines[i][..colonIdx].Trim();
            string val = lines[i][(colonIdx + 1)..].Trim();
            headers[key] = headers.TryGetValue(key, out string? existing) ? $"{existing}, {val}" : val;
        }

        return new RawHttpResponse((HttpStatusCode)statusCode, headers, body);
    }

    private static async Task<(WebApplication App, HttpClient Http)> StartServerAsync(
        string dataDir,
        InMemoryLogCollector logCollector)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddProvider(logCollector);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        AndroidBasePackConfigEndpoints.Map(app, dataDir);

        await app.StartAsync();
        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        return (app, http);
    }

    private static async Task StopServerAsync(
        WebApplication? app,
        HttpClient? http,
        string tempDir,
        IDisposable? extraDisposable = null)
    {
        http?.Dispose();
        if (app != null)
        {
            try { await app.StopAsync(); } catch { }
            try { await app.DisposeAsync(); } catch { }
        }
        try { extraDisposable?.Dispose(); } catch { }
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed record LogRecord(LogLevel Level, string Category, string Message);

    private sealed class InMemoryLogCollector : ILoggerProvider
    {
        public ConcurrentQueue<LogRecord> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CollectorLogger(categoryName, Entries);

        public void Dispose() { }

        private sealed class CollectorLogger(string category, ConcurrentQueue<LogRecord> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue(new LogRecord(logLevel, category, formatter(state, exception)));
            }
        }
    }
}
