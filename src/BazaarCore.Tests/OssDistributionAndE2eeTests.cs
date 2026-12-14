using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BazaarServer.Accounts;
using BazaarServer.Endpoints;
using BazaarServer.Services;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BazaarCore.Tests;

/// <summary>
/// 阿里云 OSS V1 预签名、ECDSA P-256 清单签名、/api/oss/* 服务端 HTTP 端点与 BZSAVE1 端到端加密契约全链路单测。
/// </summary>
public sealed class OssDistributionAndE2eeTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const string SampleSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    // ── 1. 阿里云 OSS V1 Pre-signed PUT/GET 签名确定性校验与非法路径拦截 ──────────

    [Fact]
    public void OssV1PresignedPutAndGet_MatchesDeterministicHmacSha1Vector_AndNormalizesLeadingSlash()
    {
        var cfg = OssConfig.CreateNormalized(
            bucket: "example-bucket",
            endpoint: "https://OSS-CN-BEIJING.ALIYUNCS.COM/",
            accessKeyId: "LTAI_TEST_KEY_ID",
            accessKeySecret: "TEST_SECRET_KEY_VALUE_123456");

        Assert.Equal("oss-cn-beijing.aliyuncs.com", cfg.Endpoint);
        Assert.Equal("https://example-bucket.oss-cn-beijing.aliyuncs.com", cfg.PublicBaseUrl);
        Assert.True(cfg.Enabled);
        Assert.True(cfg.TransferEnabled);
        Assert.True(cfg.SharedUploadEnabled);

        var client = new AliyunOssClient(cfg);
        const long expires = 1800000000L;

        // PUT（含中文与空格路径段：CanonicalizedResource 保持原始未编码，URL Path 逐段百分号编码）
        string putKey = "/private/transfer/20261214/测试 存档.enc";
        string putUrl = client.GeneratePresignedUrlAt("PUT", putKey, expires, contentType: "application/octet-stream");

        string expectedPutSts = $"PUT\n\napplication/octet-stream\n{expires}\n/example-bucket/private/transfer/20261214/测试 存档.enc";
        string expectedPutSig = Convert.ToBase64String(
            HMACSHA1.HashData(Utf8NoBom.GetBytes(cfg.AccessKeySecret), Utf8NoBom.GetBytes(expectedPutSts)));
        string expectedPutUrl =
            $"https://example-bucket.oss-cn-beijing.aliyuncs.com/private/transfer/20261214/{Uri.EscapeDataString("测试 存档.enc")}" +
            $"?OSSAccessKeyId={Uri.EscapeDataString(cfg.AccessKeyId)}&Expires={expires}&Signature={Uri.EscapeDataString(expectedPutSig)}";
        Assert.Equal(expectedPutUrl, putUrl);

        // GET
        string getKey = "private/transfer/20261214/sample.enc";
        string getUrl = client.GeneratePresignedUrlAt("GET", getKey, expires);
        string expectedGetSts = $"GET\n\n\n{expires}\n/example-bucket/{getKey}";
        string expectedGetSig = Convert.ToBase64String(
            HMACSHA1.HashData(Utf8NoBom.GetBytes(cfg.AccessKeySecret), Utf8NoBom.GetBytes(expectedGetSts)));
        string expectedGetUrl =
            $"https://example-bucket.oss-cn-beijing.aliyuncs.com/{getKey}" +
            $"?OSSAccessKeyId={Uri.EscapeDataString(cfg.AccessKeyId)}&Expires={expires}&Signature={Uri.EscapeDataString(expectedGetSig)}";
        Assert.Equal(expectedGetUrl, getUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData("../secret.txt")]
    [InlineData("a/../b.enc")]
    [InlineData("public/blobs/..")]
    [InlineData("foo\0bar.enc")]
    [InlineData("foo\nbar.enc")]
    [InlineData("foo\rbar.enc")]
    [InlineData("foo\\bar.enc")]
    [InlineData("public//double-slash.enc")]
    [InlineData("public/a?injected=1")]
    public void OssObjectKey_InvalidOrTraversalPath_ThrowsArgumentException(string badKey)
    {
        var cfg = OssConfig.CreateNormalized(
            bucket: "example-bucket",
            endpoint: "oss-cn-beijing.aliyuncs.com",
            accessKeyId: "LTAI_TEST_ID",
            accessKeySecret: "TEST_SECRET");
        var client = new AliyunOssClient(cfg);

        Assert.Throws<ArgumentException>(() => AliyunOssClient.NormalizeAndValidateObjectKey(badKey));
        Assert.Throws<ArgumentException>(() => client.GeneratePresignedUrlAt("GET", badKey, 1800000000L));
    }

    [Fact]
    public void OssConfig_ReadOnlyPublicBaseUrlWithoutCredentials_EnablesReadOnlyOnly_AndClampsTransferMaxBytes()
    {
        var readOnlyCfg = OssConfig.CreateNormalized(
            publicBaseUrl: "https://cdn.example.invalid/bazaar/",
            transferMaxBytes: 999L * 1024 * 1024);

        Assert.True(readOnlyCfg.Enabled);
        Assert.False(readOnlyCfg.TransferEnabled);
        Assert.False(readOnlyCfg.SharedUploadEnabled);
        Assert.Equal("https://cdn.example.invalid/bazaar", readOnlyCfg.PublicBaseUrl);
        Assert.Equal("https://cdn.example.invalid/bazaar/public/releases/stable/latest.json", readOnlyCfg.ManifestUrl);
        Assert.Equal("https://cdn.example.invalid/bazaar/public/releases/stable/latest.json.sig", readOnlyCfg.SignatureUrl);
        Assert.Equal(OssConfig.MaxTransferMaxBytes, readOnlyCfg.TransferMaxBytes);

        var tinyCfg = OssConfig.CreateNormalized(transferMaxBytes: 128);
        Assert.Equal(OssConfig.MinTransferMaxBytes, tinyCfg.TransferMaxBytes);
    }

    [Fact]
    public void OssConfig_Load_EnvOverridesLocalFile()
    {
        string tempDir = CreateTempDir("oss_cfg_load");
        try
        {
            string localPath = Path.Combine(tempDir, OssConfig.LocalConfigFileName);
            File.WriteAllText(localPath, """
            {
              "bucket": "file-bucket",
              "endpoint": "https://oss-cn-shanghai.aliyuncs.com/",
              "accessKeyId": "FILE_AK",
              "accessKeySecret": "FILE_SK",
              "transferMaxBytes": 8388608
            }
            """, Utf8NoBom);

            var envMap = new Dictionary<string, string?>
            {
                [OssConfig.EnvBucket] = "env-bucket",
                [OssConfig.EnvTransferMaxBytes] = "16777216",
            };

            var loaded = OssConfig.Load(stateDir: tempDir, envReader: key => envMap.TryGetValue(key, out var v) ? v : null);
            Assert.Equal("env-bucket", loaded.Bucket);
            Assert.Equal("oss-cn-shanghai.aliyuncs.com", loaded.Endpoint);
            Assert.Equal("FILE_AK", loaded.AccessKeyId);
            Assert.Equal("FILE_SK", loaded.AccessKeySecret);
            Assert.Equal(16777216L, loaded.TransferMaxBytes);
            Assert.Equal("https://env-bucket.oss-cn-shanghai.aliyuncs.com", loaded.PublicBaseUrl);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    // ── 2. ECDSA P-256 清单签名验证 + 篡改 1 字节必拒 ─────────────────────────────

    [Fact]
    public void EcdsaP256ManifestSignature_ValidPasses_SingleByteTamperRejected()
    {
        byte[] manifestBytes = Utf8NoBom.GetBytes(
            """{"schemaVersion":1,"channel":"stable","version":"17.1","notes":"测试清单","blobs":[]}""");

        var (pubKeySpkiB64, sigB64) = AliyunOssClient.SignEcdsaP256ForTests(manifestBytes);

        Assert.True(AliyunOssClient.VerifyEcdsaP256ManifestSignature(manifestBytes, sigB64, pubKeySpkiB64));

        // 篡改清单任意 1 字节必拒
        byte[] tamperedManifest = (byte[])manifestBytes.Clone();
        tamperedManifest[tamperedManifest.Length / 2] ^= 0x01;
        Assert.False(AliyunOssClient.VerifyEcdsaP256ManifestSignature(tamperedManifest, sigB64, pubKeySpkiB64));

        // 篡改签名 1 字节必拒
        byte[] sigRaw = Convert.FromBase64String(sigB64);
        sigRaw[^1] ^= 0xFF;
        Assert.False(AliyunOssClient.VerifyEcdsaP256ManifestSignature(manifestBytes, Convert.ToBase64String(sigRaw), pubKeySpkiB64));

        // 换用另一把公钥必拒
        var (otherPubKeyB64, _) = AliyunOssClient.SignEcdsaP256ForTests(manifestBytes);
        Assert.False(AliyunOssClient.VerifyEcdsaP256ManifestSignature(manifestBytes, sigB64, otherPubKeyB64));
    }

    // ── 3. Kestrel 真实 HTTP：/api/oss/config & /api/oss/transfer/* 全链路 ────────

    [Fact]
    public async Task OssConfigAndTransferLifecycle_EndToEnd_GuardsSecretsLimitsAndReadyState()
    {
        string tempDir = CreateTempDir("oss_transfer_e2e");
        const string fakeAk = "LTAI_SUPER_SECRET_AK_DO_NOT_LEAK";
        const string fakeSk = "SUPER_SECRET_SK_987654321_DO_NOT_LEAK";
        const string fakePubKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEtestPublicKeyPlaceholderBase64==";

        var cfg = OssConfig.CreateNormalized(
            bucket: "test-bazaar-bucket",
            endpoint: "https://oss-cn-beijing.aliyuncs.com",
            accessKeyId: fakeAk,
            accessKeySecret: fakeSk,
            manifestPublicKeyB64: fakePubKey,
            transferMaxBytes: 4L * 1024 * 1024,
            fallbackReleaseUrl: "https://github.com/example/bazaar/releases/latest");

        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartOssServerAsync(tempDir, cfg);

            // 3.1 GET /api/oss/config 严禁泄露任何 AccessKey / Secret
            using (var cfgResp = await http.GetAsync("/api/oss/config"))
            {
                Assert.Equal(HttpStatusCode.OK, cfgResp.StatusCode);
                string rawBody = await cfgResp.Content.ReadAsStringAsync();

                Assert.DoesNotContain(fakeAk, rawBody, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(fakeSk, rawBody, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("accessKeyId", rawBody, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("accessKeySecret", rawBody, StringComparison.OrdinalIgnoreCase);

                using var doc = JsonDocument.Parse(rawBody);
                var root = doc.RootElement;
                Assert.True(root.GetProperty("enabled").GetBoolean());
                Assert.Equal("https://test-bazaar-bucket.oss-cn-beijing.aliyuncs.com", root.GetProperty("publicBaseUrl").GetString());
                Assert.Equal("https://test-bazaar-bucket.oss-cn-beijing.aliyuncs.com/public/releases/stable/latest.json", root.GetProperty("manifestUrl").GetString());
                Assert.Equal("https://test-bazaar-bucket.oss-cn-beijing.aliyuncs.com/public/releases/stable/latest.json.sig", root.GetProperty("signatureUrl").GetString());
                Assert.Equal(fakePubKey, root.GetProperty("manifestPublicKeyB64").GetString());
                Assert.True(root.GetProperty("transferEnabled").GetBoolean());
                Assert.Equal(4L * 1024 * 1024, root.GetProperty("transferMaxBytes").GetInt64());
                Assert.True(root.GetProperty("sharedEnabled").GetBoolean());
                Assert.True(root.GetProperty("cloudSaveEnabled").GetBoolean());
                Assert.Equal("https://github.com/example/bazaar/releases/latest", root.GetProperty("fallbackReleaseUrl").GetString());
            }

            // 3.2 超限大小与非法 sha256Hex 拦截
            using (var oversizeResp = await http.PostAsJsonAsync("/api/oss/transfer/init", new
            {
                sizeBytes = 5L * 1024 * 1024,
                sha256Hex = SampleSha256,
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, oversizeResp.StatusCode);
            }

            using (var badShaResp = await http.PostAsJsonAsync("/api/oss/transfer/init", new
            {
                sizeBytes = 1024,
                sha256Hex = "not-a-valid-sha256",
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badShaResp.StatusCode);
            }

            // 3.3 正常 init -> 未 complete 时 GET 拒绝 -> complete -> GET 返回有效下载预签名
            string transferCode;
            using (var initResp = await http.PostAsJsonAsync("/api/oss/transfer/init", new
            {
                sizeBytes = 4096,
                sha256Hex = SampleSha256.ToUpperInvariant(),
                fileName = "my-run.bazaarsave.enc",
                sourcePlatform = "pc",
            }))
            {
                Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
                using var doc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                transferCode = root.GetProperty("transferCode").GetString()!;
                Assert.Equal(6, transferCode.Length);
                Assert.All(transferCode, ch => Assert.True("23456789ABCDEFGHJKLMNPQRSTUVWXYZ".Contains(ch), $"意外字符：{ch}"));
                Assert.Equal("PUT", root.GetProperty("method").GetString());
                Assert.Equal("application/octet-stream", root.GetProperty("headers").GetProperty("Content-Type").GetString());
                Assert.Equal(4L * 1024 * 1024, root.GetProperty("maxBytes").GetInt64());

                string uploadUrl = root.GetProperty("uploadUrl").GetString()!;
                Assert.StartsWith("https://test-bazaar-bucket.oss-cn-beijing.aliyuncs.com/private/transfer/", uploadUrl, StringComparison.Ordinal);
                Assert.Contains("OSSAccessKeyId=", uploadUrl, StringComparison.Ordinal);
                Assert.Contains("Expires=", uploadUrl, StringComparison.Ordinal);
                Assert.Contains("Signature=", uploadUrl, StringComparison.Ordinal);
            }

            // 未调用 complete 前严格拒绝拉取
            using (var beforeCompleteResp = await http.GetAsync($"/api/oss/transfer/{transferCode}"))
            {
                Assert.Equal(HttpStatusCode.Conflict, beforeCompleteResp.StatusCode);
                string body = await beforeCompleteResp.Content.ReadAsStringAsync();
                Assert.DoesNotContain("downloadUrl", body, StringComparison.Ordinal);
            }

            // 调用 complete 标记就绪
            using (var completeResp = await http.PostAsJsonAsync("/api/oss/transfer/complete", new
            {
                transferCode = transferCode.ToLowerInvariant(),
            }))
            {
                Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
                using var doc = JsonDocument.Parse(await completeResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(transferCode, doc.RootElement.GetProperty("transferCode").GetString());
            }

            // 已就绪后 GET 返回预签名下载链接及元数据
            using (var getResp = await http.GetAsync($"/api/oss/transfer/{transferCode}"))
            {
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                using var doc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                Assert.Equal(transferCode, root.GetProperty("transferCode").GetString());
                Assert.Equal(4096L, root.GetProperty("sizeBytes").GetInt64());
                Assert.Equal(SampleSha256, root.GetProperty("sha256Hex").GetString());
                Assert.Equal("my-run.bazaarsave.enc", root.GetProperty("fileName").GetString());
                Assert.Equal("pc", root.GetProperty("sourcePlatform").GetString());

                string downloadUrl = root.GetProperty("downloadUrl").GetString()!;
                Assert.StartsWith("https://test-bazaar-bucket.oss-cn-beijing.aliyuncs.com/private/transfer/", downloadUrl, StringComparison.Ordinal);
                Assert.Contains("Signature=", downloadUrl, StringComparison.Ordinal);
            }

            // 确认元数据已落盘到 {stateDir}/oss-transfers.json
            Assert.True(File.Exists(Path.Combine(tempDir, OssDistributionEndpoints.TransfersFileName)));
        }
        finally
        {
            await StopOssServerAsync(app, http, tempDir);
        }
    }

    [Fact]
    public async Task OssTransferInit_WithoutWriteCredentials_Returns503()
    {
        string tempDir = CreateTempDir("oss_unconfigured");
        var readOnlyCfg = OssConfig.CreateNormalized(publicBaseUrl: "https://cdn.example.invalid");

        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartOssServerAsync(tempDir, readOnlyCfg);

            using var resp = await http.PostAsJsonAsync("/api/oss/transfer/init", new
            {
                sizeBytes = 512,
                sha256Hex = SampleSha256,
            });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        }
        finally
        {
            await StopOssServerAsync(app, http, tempDir);
        }
    }

    // ── 4. Kestrel 真实 HTTP：/api/oss/shared/* 全链路 + 非法 kind 拦截 ──────────

    [Fact]
    public async Task OssSharedLifecycle_UploadInitPublishListGet_AndRejectsInvalidKind()
    {
        string tempDir = CreateTempDir("oss_shared_e2e");
        var cfg = OssConfig.CreateNormalized(
            bucket: "test-shared-bucket",
            endpoint: "oss-cn-beijing.aliyuncs.com",
            accessKeyId: "LTAI_SHARED_AK",
            accessKeySecret: "SHARED_SECRET_KEY");

        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            (app, http) = await StartOssServerAsync(tempDir, cfg);

            // 非法 kind 拦截
            using (var badKindResp = await http.PostAsJsonAsync("/api/oss/shared/upload-init", new
            {
                kind = "executable",
                title = "非法类型",
                sizeBytes = 1024,
                sha256Hex = SampleSha256,
                fileName = "bad.json",
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badKindResp.StatusCode);
            }

            // 非法扩展名拦截
            using (var badExtResp = await http.PostAsJsonAsync("/api/oss/shared/upload-init", new
            {
                kind = "mod",
                title = "非法扩展名",
                sizeBytes = 1024,
                sha256Hex = SampleSha256,
                fileName = "evil.exe",
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badExtResp.StatusCode);
            }

            // 超 32 MB 拦截
            using (var oversizeResp = await http.PostAsJsonAsync("/api/oss/shared/upload-init", new
            {
                kind = "mod",
                title = "超大 Mod",
                sizeBytes = OssDistributionEndpoints.SharedUploadMaxBytes + 1,
                sha256Hex = SampleSha256,
                fileName = "huge.bazaarmod.zip",
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, oversizeResp.StatusCode);
            }

            // 4.1 正常 upload-init (blueprint)
            string shortCode;
            string publicUrl;
            using (var initResp = await http.PostAsJsonAsync("/api/oss/shared/upload-init", new
            {
                kind = "blueprint",
                title = "毒伤范妮莎十胜蓝图",
                description = "第 10 天成型毒暴流",
                author = "测绘师",
                sizeBytes = 2048,
                sha256Hex = SampleSha256,
                fileName = "vanessa_poison.json",
            }))
            {
                Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
                using var doc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                shortCode = root.GetProperty("shortCode").GetString()!;
                publicUrl = root.GetProperty("publicUrl").GetString()!;
                Assert.StartsWith("SH-", shortCode, StringComparison.Ordinal);
                Assert.Equal(9, shortCode.Length);
                Assert.Equal("PUT", root.GetProperty("method").GetString());
                Assert.Equal("application/json", root.GetProperty("headers").GetProperty("Content-Type").GetString());
                Assert.StartsWith("https://test-shared-bucket.oss-cn-beijing.aliyuncs.com/public/shared/blueprint/", publicUrl, StringComparison.Ordinal);
                Assert.EndsWith(".json", publicUrl, StringComparison.Ordinal);
                Assert.Contains("Signature=", root.GetProperty("uploadUrl").GetString()!, StringComparison.Ordinal);
            }

            // 未 publish 前不可见
            using (var preGetResp = await http.GetAsync($"/api/oss/shared/{shortCode}"))
            {
                Assert.Equal(HttpStatusCode.NotFound, preGetResp.StatusCode);
            }

            // 4.2 publish
            using (var pubResp = await http.PostAsJsonAsync("/api/oss/shared/publish", new { shortCode }))
            {
                Assert.Equal(HttpStatusCode.OK, pubResp.StatusCode);
                using var doc = JsonDocument.Parse(await pubResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(shortCode, doc.RootElement.GetProperty("shortCode").GetString());
            }

            // 4.3 list 过滤与倒序检查
            using (var listResp = await http.GetAsync("/api/oss/shared/list?kind=blueprint&limit=30"))
            {
                Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
                using var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                var items = root.GetProperty("items").EnumerateArray().ToList();
                Assert.Single(items);
                Assert.Equal(shortCode, items[0].GetProperty("shortCode").GetString());
                Assert.Equal("毒伤范妮莎十胜蓝图", items[0].GetProperty("title").GetString());
                Assert.Equal(publicUrl, items[0].GetProperty("downloadUrl").GetString());
            }

            // 其他 kind 筛选不含 blueprint
            using (var otherKindList = await http.GetAsync("/api/oss/shared/list?kind=mod&limit=30"))
            {
                Assert.Equal(HttpStatusCode.OK, otherKindList.StatusCode);
                using var doc = JsonDocument.Parse(await otherKindList.Content.ReadAsStringAsync());
                Assert.Empty(doc.RootElement.GetProperty("items").EnumerateArray());
            }

            // 4.4 GET /api/oss/shared/{shortCode}
            using (var getResp = await http.GetAsync($"/api/oss/shared/{shortCode.ToLowerInvariant()}"))
            {
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                using var doc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
                var item = doc.RootElement.GetProperty("item");
                Assert.Equal(shortCode, item.GetProperty("shortCode").GetString());
                Assert.Equal("blueprint", item.GetProperty("kind").GetString());
                Assert.Equal("毒伤范妮莎十胜蓝图", item.GetProperty("title").GetString());
                Assert.Equal("第 10 天成型毒暴流", item.GetProperty("description").GetString());
                Assert.Equal("测绘师", item.GetProperty("author").GetString());
                Assert.Equal(2048L, item.GetProperty("sizeBytes").GetInt64());
                Assert.Equal(SampleSha256, item.GetProperty("sha256Hex").GetString());
                Assert.Equal(publicUrl, item.GetProperty("downloadUrl").GetString());
                Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("createdAtUtc").GetString()));
            }

            // 确认索引落盘
            Assert.True(File.Exists(Path.Combine(tempDir, OssDistributionEndpoints.SharedIndexFileName)));
        }
        finally
        {
            await StopOssServerAsync(app, http, tempDir);
        }
    }

    // ── 5. BZSAVE1 AES-256-GCM 端到端加密契约测试 ───────────────────────────────

    [Fact]
    public void BzSave1E2ee_RoundTripLayoutWrongPinAndTamperDetection()
    {
        byte[] plaintext = Utf8NoBom.GetBytes("""{"hero":"Vanessa","day":9,"gold":42,"note":"大盗扎存档端到端加密测试"}""");
        const string pin = "  8842-MyPin!  ";

        byte[] envelope = BzSaveE2eeCrypto.Encrypt(plaintext, pin);

        // 验证 BZSAVE1 二进制头部字节级契约
        Assert.Equal(BzSaveE2eeCrypto.HeaderLength + plaintext.Length + BzSaveE2eeCrypto.TagLength, envelope.Length);
        Assert.Equal("BZSAVE1\0"u8.ToArray(), envelope[..8]);
        Assert.Equal(100_000u, BinaryPrimitives.ReadUInt32BigEndian(envelope.AsSpan(8, 4)));

        // 正确口令（含空白自动 Trim）往返一致
        byte[] decrypted = BzSaveE2eeCrypto.Decrypt(envelope, "8842-MyPin!");
        Assert.Equal(plaintext, decrypted);

        // 空明文也支持往返
        byte[] emptyEnvelope = AliyunOssClient.EncryptBzSave1(ReadOnlySpan<byte>.Empty, "123456");
        Assert.Equal(BzSaveE2eeCrypto.MinEnvelopeLength, emptyEnvelope.Length);
        Assert.Empty(AliyunOssClient.DecryptBzSave1(emptyEnvelope, "123456"));

        // 错误口令必抛 CryptographicException
        Assert.ThrowsAny<CryptographicException>(() => BzSaveE2eeCrypto.Decrypt(envelope, "wrong-pin"));

        // 篡改密文 1 字节必拒
        byte[] tamperedCipher = (byte[])envelope.Clone();
        tamperedCipher[BzSaveE2eeCrypto.HeaderLength + 3] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => BzSaveE2eeCrypto.Decrypt(tamperedCipher, "8842-MyPin!"));

        // 篡改 GCM Tag 1 字节必拒
        byte[] tamperedTag = (byte[])envelope.Clone();
        tamperedTag[^1] ^= 0x80;
        Assert.ThrowsAny<CryptographicException>(() => BzSaveE2eeCrypto.Decrypt(tamperedTag, "8842-MyPin!"));

        // 篡改 Magic 头必拒
        byte[] tamperedMagic = (byte[])envelope.Clone();
        tamperedMagic[6] = (byte)'2';
        Assert.ThrowsAny<CryptographicException>(() => BzSaveE2eeCrypto.Decrypt(tamperedMagic, "8842-MyPin!"));
    }

    // ── 6. 银行级账号云存档 API：强鉴权、版本防覆盖、双版本下载与跨账号严格隔离 ──

    [Fact]
    public async Task OssV1DeleteAuthorizationHeader_AndBestEffortGuard_MatchSpecAndNeverThrow()
    {
        var cfg = OssConfig.CreateNormalized(
            bucket: "cloud-save-bucket",
            endpoint: "oss-cn-beijing.aliyuncs.com",
            accessKeyId: "LTAI_DEL_AK",
            accessKeySecret: "DEL_SECRET_KEY_123456");

        const string key = "private/cloud-saves/00000000-0000-0000-0000-000000000001/rev_1_abcd1234.enc";
        const string gmtDate = "Mon, 14 Dec 2026 06:30:00 GMT";
        string authHeader = AliyunOssClient.BuildOssV1DeleteAuthorizationHeader(cfg, key, gmtDate);

        string expectedSts = $"DELETE\n\n\n{gmtDate}\n/cloud-save-bucket/{key}";
        string expectedSig = Convert.ToBase64String(
            HMACSHA1.HashData(Utf8NoBom.GetBytes(cfg.AccessKeySecret), Utf8NoBom.GetBytes(expectedSts)));
        Assert.Equal($"OSS {cfg.AccessKeyId}:{expectedSig}", authHeader);

        // 未配置写凭证或非法对象键时 best-effort 删除必须静默返回 false，绝不抛异常
        var readOnlyCfg = OssConfig.CreateNormalized(publicBaseUrl: "https://cdn.example.invalid");
        Assert.False(await AliyunOssClient.TryDeleteObjectBestEffortAsync(readOnlyCfg, key));
        Assert.False(await AliyunOssClient.TryDeleteObjectBestEffortAsync(cfg, "../illegal.enc"));
    }

    [Fact]
    public async Task CloudSave_UnauthenticatedAndSpoofedUsernameHeaders_AlwaysReturn401()
    {
        string tempDir = CreateTempDir("oss_cloud_save_auth");
        var cfg = OssConfig.CreateNormalized(
            bucket: "test-cloud-auth-bucket",
            endpoint: "oss-cn-beijing.aliyuncs.com",
            accessKeyId: "LTAI_CLOUD_AUTH_AK",
            accessKeySecret: "CLOUD_AUTH_SECRET_KEY");

        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            AccountStore accounts;
            (app, http, accounts) = await StartOssServerWithAccountsAsync(tempDir, cfg);

            var loginA = accounts.LoginByNameWithSecret("VictimPlayer", "VictimSecret123", clientKind: "launcher");
            Assert.True(loginA.Ok);
            Assert.NotNull(loginA.Account);
            Assert.NotNull(loginA.Tokens);

            string victimAccountId = loginA.Account!.AccountId.ToString("D");
            string victimUtf8B64 = Convert.ToBase64String(Utf8NoBom.GetBytes("VictimPlayer"));

            // 1) 无任何鉴权头访问 4 个云存档端点一律返回 401 AUTH_REQUIRED
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Get, "/api/oss/cloud-save/status");
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-init", new { sizeBytes = 1024, sha256Hex = SampleSha256 });
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-commit", new { uploadToken = "0123456789abcdef0123456789abcdef" });
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Get, "/api/oss/cloud-save/download?slot=latest");

            // 2) 伪造 X-Bazaar-Username-Utf8 / X-Username / X-Account-Id / uid / aid 头一律拒收 401
            var spoofHeaders = new Dictionary<string, string>
            {
                ["X-Bazaar-Username-Utf8"] = victimUtf8B64,
                ["X-Username"] = "VictimPlayer",
                ["uid"] = "VictimPlayer",
                ["X-Account-Id"] = victimAccountId,
                ["aid"] = victimAccountId,
            };
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Get, "/api/oss/cloud-save/status", headers: spoofHeaders);
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-init", new { sizeBytes = 1024, sha256Hex = SampleSha256 }, headers: spoofHeaders);
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-commit", new { uploadToken = "0123456789abcdef0123456789abcdef" }, headers: spoofHeaders);
            await AssertCloudSaveUnauthorizedAsync(http, HttpMethod.Get, "/api/oss/cloud-save/download?slot=latest", headers: spoofHeaders);

            // 3) 伪造无效 Bearer Token 或缺少 Bearer 前缀的裸 Token 一律拒收 401
            await AssertCloudSaveUnauthorizedAsync(
                http,
                HttpMethod.Get,
                "/api/oss/cloud-save/status",
                headers: new Dictionary<string, string> { ["Authorization"] = "Bearer invalid_fake_token_xyz" });
            await AssertCloudSaveUnauthorizedAsync(
                http,
                HttpMethod.Get,
                "/api/oss/cloud-save/status",
                headers: new Dictionary<string, string> { ["Authorization"] = loginA.Tokens!.AccessToken });
        }
        finally
        {
            await StopOssServerAsync(app, http, tempDir);
        }
    }

    [Fact]
    public async Task CloudSave_FullLifecycle_ConflictGuard_DualSlots_AndCrossAccountIsolation()
    {
        string tempDir = CreateTempDir("oss_cloud_save_e2e");
        const string shaRev1 = "1111111111111111111111111111111111111111111111111111111111111111";
        const string shaRev2 = "2222222222222222222222222222222222222222222222222222222222222222";
        const string shaRev3 = "3333333333333333333333333333333333333333333333333333333333333333";
        const string shaRev4 = "4444444444444444444444444444444444444444444444444444444444444444";

        var cfg = OssConfig.CreateNormalized(
            bucket: "test-cloud-bucket",
            endpoint: "oss-cn-beijing.aliyuncs.com",
            accessKeyId: "LTAI_CLOUD_AK",
            accessKeySecret: "CLOUD_SECRET_KEY_987654",
            transferMaxBytes: 16L * 1024 * 1024);

        WebApplication? app = null;
        HttpClient? http = null;
        try
        {
            AccountStore accounts;
            (app, http, accounts) = await StartOssServerWithAccountsAsync(tempDir, cfg);

            // 注册/登录账号 A 与账号 B，拿到各自真实 Bearer Token
            var loginA = accounts.LoginByNameWithSecret("CloudPlayerA", "SecretPassA123", clientKind: "launcher");
            Assert.True(loginA.Ok);
            string tokenA = loginA.Tokens!.AccessToken;
            string accountIdA = loginA.Account!.AccountId.ToString("D");

            var loginB = accounts.LoginByNameWithSecret("CloudPlayerB", "SecretPassB456", clientKind: "launcher");
            Assert.True(loginB.Ok);
            string tokenB = loginB.Tokens!.AccessToken;
            string accountIdB = loginB.Account!.AccountId.ToString("D");
            Assert.NotEqual(accountIdA, accountIdB);

            // 1) 账号 A 初始状态：hasCloudSave = false, latest/previous 均为 null
            using (var status0 = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/status", tokenA))
            {
                Assert.Equal(HttpStatusCode.OK, status0.StatusCode);
                using var doc = JsonDocument.Parse(await status0.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                Assert.True(root.GetProperty("enabled").GetBoolean());
                Assert.Equal(accountIdA, root.GetProperty("accountId").GetString());
                Assert.Equal("CloudPlayerA", root.GetProperty("username").GetString());
                Assert.False(root.GetProperty("hasCloudSave").GetBoolean());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("latest").ValueKind);
                Assert.Equal(JsonValueKind.Null, root.GetProperty("previous").ValueKind);
            }

            // 初始 download 返回 404 NO_CLOUD_SAVE
            using (var dlEmpty = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/download", tokenA))
            {
                Assert.Equal(HttpStatusCode.NotFound, dlEmpty.StatusCode);
                using var doc = JsonDocument.Parse(await dlEmpty.Content.ReadAsStringAsync());
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("NO_CLOUD_SAVE", doc.RootElement.GetProperty("code").GetString());
            }

            // 2) 账号 A 上传并提交 rev1
            string uploadToken1;
            string uploadUrl1;
            using (var init1 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-init", tokenA, new
            {
                sizeBytes = 8192L,
                sha256Hex = shaRev1.ToUpperInvariant(),
                expectedBaseRevision = 0,
                forceOverwrite = false,
                deviceLabel = "PC-Home",
                sourcePlatform = "pc",
                summary = new
                {
                    runsCompleted = 12,
                    victories = 8,
                    rankLabel = "黄金 III",
                    activeRunSummary = "范妮莎 第6天",
                },
            }))
            {
                Assert.Equal(HttpStatusCode.OK, init1.StatusCode);
                using var doc = JsonDocument.Parse(await init1.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                uploadToken1 = root.GetProperty("uploadToken").GetString()!;
                Assert.Equal(32, uploadToken1.Length);
                Assert.Equal(1, root.GetProperty("nextRevision").GetInt32());
                Assert.Equal("PUT", root.GetProperty("method").GetString());
                Assert.Equal("application/octet-stream", root.GetProperty("headers").GetProperty("Content-Type").GetString());
                Assert.Equal(16L * 1024 * 1024, root.GetProperty("maxBytes").GetInt64());
                Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("expiresAtUtc").GetString()));

                uploadUrl1 = root.GetProperty("uploadUrl").GetString()!;
                Assert.StartsWith($"https://test-cloud-bucket.oss-cn-beijing.aliyuncs.com/private/cloud-saves/{accountIdA}/rev_1_", uploadUrl1, StringComparison.Ordinal);
                Assert.Contains(".enc?OSSAccessKeyId=", uploadUrl1, StringComparison.Ordinal);
                Assert.Contains("&Expires=", uploadUrl1, StringComparison.Ordinal);
                Assert.Contains("&Signature=", uploadUrl1, StringComparison.Ordinal);
            }

            using (var commit1 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-commit", tokenA, new { uploadToken = uploadToken1 }))
            {
                Assert.Equal(HttpStatusCode.OK, commit1.StatusCode);
                using var doc = JsonDocument.Parse(await commit1.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                var latest = root.GetProperty("latest");
                Assert.Equal(1, latest.GetProperty("revision").GetInt32());
                Assert.Equal(8192L, latest.GetProperty("sizeBytes").GetInt64());
                Assert.Equal(shaRev1, latest.GetProperty("sha256Hex").GetString());
                Assert.Equal("PC-Home", latest.GetProperty("deviceLabel").GetString());
                Assert.Equal("pc", latest.GetProperty("sourcePlatform").GetString());
                Assert.Equal(12, latest.GetProperty("summary").GetProperty("runsCompleted").GetInt32());
                Assert.Equal(8, latest.GetProperty("summary").GetProperty("victories").GetInt32());
                Assert.Equal("黄金 III", latest.GetProperty("summary").GetProperty("rankLabel").GetString());
                Assert.Equal("范妮莎 第6天", latest.GetProperty("summary").GetProperty("activeRunSummary").GetString());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("previous").ValueKind);
            }

            // 提交 rev1 后 status 返回 latest=rev1, previous=null
            using (var status1 = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/status", tokenA))
            {
                Assert.Equal(HttpStatusCode.OK, status1.StatusCode);
                using var doc = JsonDocument.Parse(await status1.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("hasCloudSave").GetBoolean());
                Assert.Equal(1, root.GetProperty("latest").GetProperty("revision").GetInt32());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("previous").ValueKind);
            }

            // 3) 用过期 expectedBaseRevision=0 且 forceOverwrite=false 发起二次上传 -> 触发 409 CONFLICT_NEWER_CLOUD
            using (var conflictResp = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-init", tokenA, new
            {
                sizeBytes = 12000L,
                sha256Hex = shaRev2,
                expectedBaseRevision = 0,
                forceOverwrite = false,
                deviceLabel = "Stale-Device",
                sourcePlatform = "android",
            }))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
                using var doc = JsonDocument.Parse(await conflictResp.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.False(root.GetProperty("ok").GetBoolean());
                Assert.Equal("CONFLICT_NEWER_CLOUD", root.GetProperty("code").GetString());
                Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("message").GetString()));
                Assert.Equal(1, root.GetProperty("latest").GetProperty("revision").GetInt32());
            }

            // 4) 用正确 expectedBaseRevision=1 上传并 commit rev2
            string uploadToken2;
            using (var init2 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-init", tokenA, new
            {
                sizeBytes = 16384L,
                sha256Hex = shaRev2,
                expectedBaseRevision = 1,
                forceOverwrite = false,
                deviceLabel = "Android-Phone",
                sourcePlatform = "android",
                summary = new
                {
                    runsCompleted = 15,
                    victories = 10,
                    rankLabel = "钻石 V",
                    activeRunSummary = "皮格马利翁 第9天",
                },
            }))
            {
                Assert.Equal(HttpStatusCode.OK, init2.StatusCode);
                using var doc = JsonDocument.Parse(await init2.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                uploadToken2 = root.GetProperty("uploadToken").GetString()!;
                Assert.Equal(2, root.GetProperty("nextRevision").GetInt32());
                string uploadUrl2 = root.GetProperty("uploadUrl").GetString()!;
                Assert.StartsWith($"https://test-cloud-bucket.oss-cn-beijing.aliyuncs.com/private/cloud-saves/{accountIdA}/rev_2_", uploadUrl2, StringComparison.Ordinal);
                Assert.NotEqual(uploadUrl1, uploadUrl2);
            }

            using (var commit2 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-commit", tokenA, new { uploadToken = uploadToken2 }))
            {
                Assert.Equal(HttpStatusCode.OK, commit2.StatusCode);
                using var doc = JsonDocument.Parse(await commit2.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                Assert.Equal(2, root.GetProperty("latest").GetProperty("revision").GetInt32());
                Assert.Equal(1, root.GetProperty("previous").GetProperty("revision").GetInt32());
            }

            // status 返回 latest=rev2, previous=rev1
            using (var status2 = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/status", tokenA))
            {
                Assert.Equal(HttpStatusCode.OK, status2.StatusCode);
                using var doc = JsonDocument.Parse(await status2.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("hasCloudSave").GetBoolean());
                Assert.Equal(2, root.GetProperty("latest").GetProperty("revision").GetInt32());
                Assert.Equal(1, root.GetProperty("previous").GetProperty("revision").GetInt32());
            }

            // 5) download?slot=latest 与 download?slot=previous 分别返回指向 rev_2_ 与 rev_1_ 的 60 秒预签名 GET URL
            DateTimeOffset beforeDl = DateTimeOffset.UtcNow;
            using (var dlLatest = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/download?slot=latest", tokenA))
            {
                Assert.Equal(HttpStatusCode.OK, dlLatest.StatusCode);
                using var doc = JsonDocument.Parse(await dlLatest.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                Assert.Equal("latest", root.GetProperty("slot").GetString());
                Assert.Equal(2, root.GetProperty("metadata").GetProperty("revision").GetInt32());
                Assert.Equal(shaRev2, root.GetProperty("metadata").GetProperty("sha256Hex").GetString());

                string dlUrl = root.GetProperty("downloadUrl").GetString()!;
                Assert.StartsWith($"https://test-cloud-bucket.oss-cn-beijing.aliyuncs.com/private/cloud-saves/{accountIdA}/rev_2_", dlUrl, StringComparison.Ordinal);
                Assert.Contains("OSSAccessKeyId=LTAI_CLOUD_AK", dlUrl, StringComparison.Ordinal);
                Assert.Contains("&Expires=", dlUrl, StringComparison.Ordinal);
                Assert.Contains("&Signature=", dlUrl, StringComparison.Ordinal);

                DateTimeOffset expiresAt = DateTimeOffset.Parse(root.GetProperty("expiresAtUtc").GetString()!);
                double ttlSeconds = (expiresAt - beforeDl).TotalSeconds;
                Assert.InRange(ttlSeconds, 45, 75);
            }

            using (var dlPrev = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/download?slot=previous", tokenA))
            {
                Assert.Equal(HttpStatusCode.OK, dlPrev.StatusCode);
                using var doc = JsonDocument.Parse(await dlPrev.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean());
                Assert.Equal("previous", root.GetProperty("slot").GetString());
                Assert.Equal(1, root.GetProperty("metadata").GetProperty("revision").GetInt32());
                Assert.Equal(shaRev1, root.GetProperty("metadata").GetProperty("sha256Hex").GetString());

                string dlUrl = root.GetProperty("downloadUrl").GetString()!;
                Assert.StartsWith($"https://test-cloud-bucket.oss-cn-beijing.aliyuncs.com/private/cloud-saves/{accountIdA}/rev_1_", dlUrl, StringComparison.Ordinal);
                Assert.Contains("Signature=", dlUrl, StringComparison.Ordinal);
            }

            // 6) 跨账号绝对隔离：账号 B 看不到账号 A 的任何云存档，且盗用账号 A 的 uploadToken 必拒
            using (var statusB = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/status", tokenB))
            {
                Assert.Equal(HttpStatusCode.OK, statusB.StatusCode);
                using var doc = JsonDocument.Parse(await statusB.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.Equal(accountIdB, root.GetProperty("accountId").GetString());
                Assert.False(root.GetProperty("hasCloudSave").GetBoolean());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("latest").ValueKind);
                Assert.Equal(JsonValueKind.Null, root.GetProperty("previous").ValueKind);
            }

            using (var dlB = await SendBearerAsync(http, HttpMethod.Get, "/api/oss/cloud-save/download?slot=latest", tokenB))
            {
                Assert.Equal(HttpStatusCode.NotFound, dlB.StatusCode);
            }

            // 账号 A 申请 rev3 的 uploadToken，账号 B 试图抢先 commit 必拒（404 或 403）
            string uploadTokenA3;
            using (var init3 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-init", tokenA, new
            {
                sizeBytes = 20480L,
                sha256Hex = shaRev3,
                expectedBaseRevision = 2,
                deviceLabel = "PC-Home",
                sourcePlatform = "pc",
            }))
            {
                Assert.Equal(HttpStatusCode.OK, init3.StatusCode);
                using var doc = JsonDocument.Parse(await init3.Content.ReadAsStringAsync());
                uploadTokenA3 = doc.RootElement.GetProperty("uploadToken").GetString()!;
                Assert.Equal(3, doc.RootElement.GetProperty("nextRevision").GetInt32());
            }

            using (var hijackCommit = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-commit", tokenB, new { uploadToken = uploadTokenA3 }))
            {
                Assert.True(
                    hijackCommit.StatusCode == HttpStatusCode.NotFound || hijackCommit.StatusCode == HttpStatusCode.Forbidden,
                    $"期望 404/403，实际为 {(int)hijackCommit.StatusCode}");
            }

            // 确认账号 A 的 uploadTokenA3 未受干扰，可由账号 A 正常提交至 rev3，再经 forceOverwrite 推至 rev4 并验证历史最多保留 3 份
            using (var commit3 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-commit", tokenA, new { uploadToken = uploadTokenA3 }))
            {
                Assert.Equal(HttpStatusCode.OK, commit3.StatusCode);
                using var doc = JsonDocument.Parse(await commit3.Content.ReadAsStringAsync());
                Assert.Equal(3, doc.RootElement.GetProperty("latest").GetProperty("revision").GetInt32());
                Assert.Equal(2, doc.RootElement.GetProperty("previous").GetProperty("revision").GetInt32());
            }

            string uploadTokenA4;
            using (var init4 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-init", tokenA, new
            {
                sizeBytes = 24576L,
                sha256Hex = shaRev4,
                expectedBaseRevision = 0,
                forceOverwrite = true,
                deviceLabel = "PC-Force",
                sourcePlatform = "pc",
            }))
            {
                Assert.Equal(HttpStatusCode.OK, init4.StatusCode);
                using var doc = JsonDocument.Parse(await init4.Content.ReadAsStringAsync());
                uploadTokenA4 = doc.RootElement.GetProperty("uploadToken").GetString()!;
                Assert.Equal(4, doc.RootElement.GetProperty("nextRevision").GetInt32());
            }

            using (var commit4 = await SendBearerAsync(http, HttpMethod.Post, "/api/oss/cloud-save/upload-commit", tokenA, new { uploadToken = uploadTokenA4 }))
            {
                Assert.Equal(HttpStatusCode.OK, commit4.StatusCode);
                using var doc = JsonDocument.Parse(await commit4.Content.ReadAsStringAsync());
                Assert.Equal(4, doc.RootElement.GetProperty("latest").GetProperty("revision").GetInt32());
                Assert.Equal(3, doc.RootElement.GetProperty("previous").GetProperty("revision").GetInt32());
            }

            // 确认持久化文件落盘、历史仅保留最近 3 个 revision（4, 3, 2），且账号 B 仍完全隔离
            string cloudSavesPath = Path.Combine(tempDir, OssDistributionEndpoints.CloudSavesFileName);
            Assert.True(File.Exists(cloudSavesPath));
            using (var persistedDoc = JsonDocument.Parse(await File.ReadAllTextAsync(cloudSavesPath)))
            {
                var accRecord = persistedDoc.RootElement.GetProperty(accountIdA);
                var history = accRecord.GetProperty("history").EnumerateArray().ToList();
                Assert.Equal(OssDistributionEndpoints.CloudSaveMaxHistoryCount, history.Count);
                Assert.Equal(4, history[0].GetProperty("revision").GetInt32());
                Assert.Equal(3, history[1].GetProperty("revision").GetInt32());
                Assert.Equal(2, history[2].GetProperty("revision").GetInt32());
                Assert.Empty(accRecord.GetProperty("pendingUploads").EnumerateArray());
                Assert.False(persistedDoc.RootElement.TryGetProperty(accountIdB, out _));
            }
        }
        finally
        {
            await StopOssServerAsync(app, http, tempDir);
        }
    }

    // ── 测试宿主辅助方法 ──────────────────────────────────────────────────────────

    private static async Task<(WebApplication App, HttpClient Http)> StartOssServerAsync(string stateDir, OssConfig config)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        OssDistributionEndpoints.Map(app, stateDir, config);

        await app.StartAsync();
        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        return (app, http);
    }

    private static async Task<(WebApplication App, HttpClient Http, AccountStore Accounts)> StartOssServerWithAccountsAsync(
        string stateDir,
        OssConfig config)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        string dbPath = Path.Combine(stateDir, "bazaar.db");
        var persistence = new Persistence(dbPath);
        builder.Services.AddSingleton(persistence);
        builder.Services.AddSingleton<AccountStore>();

        var app = builder.Build();
        OssDistributionEndpoints.Map(app, stateDir, config);

        await app.StartAsync();
        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };
        var accounts = app.Services.GetRequiredService<AccountStore>();
        return (app, http, accounts);
    }

    private static async Task<HttpResponseMessage> SendBearerAsync(
        HttpClient http,
        HttpMethod method,
        string path,
        string bearerToken,
        object? jsonBody = null)
    {
        using var req = new HttpRequestMessage(method, path);
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearerToken}");
        if (jsonBody != null)
            req.Content = JsonContent.Create(jsonBody);
        return await http.SendAsync(req);
    }

    private static async Task AssertCloudSaveUnauthorizedAsync(
        HttpClient http,
        HttpMethod method,
        string path,
        object? jsonBody = null,
        Dictionary<string, string>? headers = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (headers != null)
        {
            foreach (var kv in headers)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        if (jsonBody != null)
            req.Content = JsonContent.Create(jsonBody);

        using var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("AUTH_REQUIRED", doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("message").GetString()));
    }

    private static async Task StopOssServerAsync(WebApplication? app, HttpClient? http, string tempDir)
    {
        http?.Dispose();
        if (app != null)
        {
            try { await app.StopAsync(); } catch { }
            try { await app.DisposeAsync(); } catch { }
        }
        OssDistributionEndpoints.ClearStateForTesting();
        TryDeleteDir(tempDir);
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }
}
