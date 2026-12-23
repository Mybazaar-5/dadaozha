using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using BazaarCore.Tests.TestInfrastructure;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 1D（P0-48）：真实调用 tools/sync-github-public.ps1 -ScanOnlyTarget 验证：
/// 1. 本测试源码自身零静态敏感明文（闭环 #22-3）；
/// 2. .bat 独立行 ::PS_BEGIN:: Base64 解码与防第 5 行字面量误杀（闭环 #22-2）；
/// 3. >5MB 文件 2MB 滑窗跨块边界流式扫描（裸文件与 ZIP 内）；
/// 4. 泛化私钥/Token/公网 IP/盘符规则拦截与 RFC1918/回环/RFC5737/版本号零误报；
/// 5. 版权产物门禁（含反斜杠路径归一化，闭环 #23-3；放行发布包内置 data/translations/zh-CN.bytes 且继续拦截其他商业资产）；
/// 6. 发布包内置健康 zh-CN.bytes 时 StandaloneServerHost.EnsureVanillaRuntimeAssets 优先保全不被陈旧/污染缓存覆写。
/// </summary>
public sealed class Wave1D_PublicSyncGateTests : IClassFixture<BazaarHubExecutableFixture>
{
    private readonly BazaarHubExecutableFixture _hubFx;

    public Wave1D_PublicSyncGateTests(BazaarHubExecutableFixture hubFx)
    {
        _hubFx = hubFx;
    }
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // 运行期动态构造攻击样本，绝不在源代码中静态出现任何触发零泄露门禁的明文模式
    private static string BuildSamplePrivateIp() => string.Join('.', "62", "234", "34", "130");
    private static string BuildSamplePublicIp() => string.Join('.', "8", "8", "4", "4");
    private static string BuildSamplePrivateKeyHeader() => string.Concat("-----", "BEGIN OPENSSH ", "PRIVATE KEY", "-----");
    private static string BuildSampleGhToken() => string.Concat("ghp", "_", new string('A', 24));
    private static string BuildSampleWorkspacePath() => string.Concat("E:", "\\", "the", "bazaar", "\\", "secret.txt");
    private static string BuildSampleUserPemPath() => string.Concat("C:", "\\", "Users", "\\", "alice", "\\", "prod", ".", "pem");
    private static string BuildSampleCompassKeyword() => "\u5df4\u624e" + "\u7f57\u76d8";

    [Fact]
    public void SelfAudit_Wave1DPublicSyncGateTestsSourceFile_PassesZeroLeakScan()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string selfPath = Path.Combine(repoRoot, "src", "BazaarCore.Tests", "Wave1D_PublicSyncGateTests.cs");
        Assert.True(File.Exists(selfPath), $"未找到本测试文件：{selfPath}");

        var (exitCode, stdout, stderr) = RunPublicSyncScan(selfPath, checkCopyright: false);
        Assert.True(exitCode == 0, $"测试源码自身必须通过零泄露自检 (ExitCode={exitCode})：\n{stdout}\n{stderr}");
    }

    [Fact]
    public void ZeroLeakScan_BatBase64_MatchesStandaloneMarkerLine_BlocksHiddenLeak_AllowsCleanBat()
    {
        string sandbox = CreateSandbox("w1d_gate_bat");
        try
        {
            string batHeader =
                "@echo off\r\n" +
                "setlocal\r\n" +
                "set \"SELF_BAT=%~f0\"\r\n" +
                "set \"BAT_DIR=%~dp0\"\r\n" +
                "powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"$raw=[System.IO.File]::ReadAllLines($env:SELF_BAT,[System.Text.Encoding]::ASCII); $idx=[Array]::IndexOf($raw,'::PS_BEGIN::'); $b64=($raw[($idx+1)..($raw.Length-1)] -join ''); $code=[System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($b64)); & ([scriptblock]::Create($code)) @args\" -- %*\r\n" +
                "exit /b %ERRORLEVEL%\r\n" +
                "::PS_BEGIN::\r\n";

            // 1. 真实格式洁净 .bat（含第 5 行字面量 + 第 7 行独立标记 + 洁净 Base64）必须退出码 0 放行
            string cleanPs = "Write-Host 'Starting local server on http://127.0.0.1:8080'\n";
            string cleanBatPath = Path.Combine(sandbox, "clean_launcher.bat");
            File.WriteAllText(cleanBatPath, batHeader + Convert.ToBase64String(Utf8NoBom.GetBytes(cleanPs)) + "\r\n", Encoding.ASCII);

            var cleanRes = RunPublicSyncScan(cleanBatPath, checkCopyright: false);
            Assert.True(cleanRes.ExitCode == 0, $"洁净真实格式 .bat 不应误杀：\n{cleanRes.StdOut}\n{cleanRes.StdErr}");

            // 2. 同格式但 Base64 内藏私人 IP 必须非 0 拦截
            string leakedPs = $"$url = 'http://{BuildSamplePrivateIp()}:8080/bz'\n";
            string leakedBatPath = Path.Combine(sandbox, "leaked_installer.bat");
            File.WriteAllText(leakedBatPath, batHeader + Convert.ToBase64String(Utf8NoBom.GetBytes(leakedPs)) + "\r\n", Encoding.ASCII);

            var leakRes = RunPublicSyncScan(leakedBatPath, checkCopyright: false);
            Assert.NotEqual(0, leakRes.ExitCode);
            Assert.Contains("[ZERO-LEAK-HIT]", leakRes.StdErr, StringComparison.Ordinal);

            // 3. 独立 ::PS_BEGIN:: 后接损坏 Base64 必须 fail-closed 拦截
            string brokenBatPath = Path.Combine(sandbox, "broken_base64.bat");
            File.WriteAllText(brokenBatPath, batHeader + "!!!NOT_VALID_BASE64!!!\r\n", Encoding.ASCII);

            var brokenRes = RunPublicSyncScan(brokenBatPath, checkCopyright: false);
            Assert.NotEqual(0, brokenRes.ExitCode);
            Assert.Contains("[BAT-BASE64-INVALID]", brokenRes.StdErr, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(sandbox);
        }
    }

    [Fact]
    public void ZeroLeakScan_StreamsOver5MB_AndCatchesSecretAcross2MBChunkBoundary()
    {
        string sandbox = CreateSandbox("w1d_gate_bigfile");
        try
        {
            string bigFile = Path.Combine(sandbox, "large_dump.txt");
            const int totalSize = 6 * 1024 * 1024 + 256 * 1024; // 6.25 MB > 5 MB
            byte[] payload = new byte[totalSize];
            Array.Fill(payload, (byte)'A');

            // 精确跨 2MB 块边界写入私钥头，检验 4KB 重叠滑窗零边界漏报
            byte[] secretBytes = Encoding.ASCII.GetBytes(BuildSamplePrivateKeyHeader());
            int boundaryOffset = 2 * 1024 * 1024 - 10;
            Buffer.BlockCopy(secretBytes, 0, payload, boundaryOffset, secretBytes.Length);
            File.WriteAllBytes(bigFile, payload);

            var rawRes = RunPublicSyncScan(bigFile, checkCopyright: false);
            Assert.NotEqual(0, rawRes.ExitCode);
            Assert.Contains("[ZERO-LEAK-HIT]", rawRes.StdErr, StringComparison.Ordinal);

            // 打包进 ZIP 后再扫同样不能跳过 >5MB 条目
            string bigZip = Path.Combine(sandbox, "large_bundle.zip");
            using (var za = ZipFile.Open(bigZip, ZipArchiveMode.Create))
            {
                za.CreateEntryFromFile(bigFile, "data/large_dump.txt", CompressionLevel.Fastest);
            }

            var zipRes = RunPublicSyncScan(bigZip, checkCopyright: false);
            Assert.NotEqual(0, zipRes.ExitCode);
            Assert.Contains("[ZERO-LEAK-HIT]", zipRes.StdErr, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(sandbox);
        }
    }

    [Fact]
    public void ZeroLeakScan_GeneralizedRules_BlockSecretsAndPublicIp_AllowLoopbackAndRfc5737()
    {
        string sandbox = CreateSandbox("w1d_gate_general");
        try
        {
            // 洁净样本：合法回环、RFC1918、RFC5737 文档段、0.0.0.0 与版本号全部零误报
            string cleanFile = Path.Combine(sandbox, "clean_sample.cs");
            File.WriteAllText(
                cleanFile,
                "using System.Reflection;\n" +
                "[assembly: AssemblyVersion(\"15.4.0.0\")]\n" +
                "[assembly: AssemblyFileVersion(\"1.0.0.0\")]\n" +
                "// Local: http://127.0.0.1:8080, LAN: 10.0.0.8 / 192.168.1.5 / 172.16.0.12\n" +
                "// RFC5737 Docs: http://203.0.113.10:8080, 198.51.100.2, 192.0.2.1, Bind: 0.0.0.0\n",
                Utf8NoBom);
            var cleanRes = RunPublicSyncScan(cleanFile, checkCopyright: false);
            Assert.True(cleanRes.ExitCode == 0, $"合法地址与版本号不应误报：\n{cleanRes.StdOut}\n{cleanRes.StdErr}");

            // 5 类泛化泄露样本必须 100% 拦截
            (string Name, string Content)[] badSamples =
            {
                ("token.txt", $"token = \"{BuildSampleGhToken()}\"\n"),
                ("pubip.txt", $"remote = \"http://{BuildSamplePublicIp()}:8080\"\n"),
                ("ws.txt", $"repo = \"{BuildSampleWorkspacePath()}\"\n"),
                ("pem.txt", $"key = \"{BuildSampleUserPemPath()}\"\n"),
                ("compass.txt", $"source = \"{BuildSampleCompassKeyword()}\"\n"),
            };

            foreach (var (name, content) in badSamples)
            {
                string f = Path.Combine(sandbox, name);
                File.WriteAllText(f, content, Utf8NoBom);
                var res = RunPublicSyncScan(f, checkCopyright: false);
                Assert.NotEqual(0, res.ExitCode);
                Assert.Contains("[ZERO-LEAK-HIT]", res.StdErr, StringComparison.Ordinal);
            }
        }
        finally
        {
            CleanupDir(sandbox);
        }
    }

    [Fact]
    public void CopyrightGate_BlocksVanillaDllsGameDataDbReconAndBackslashBypass_AllowsCleanBundle()
    {
        string sandbox = CreateSandbox("w1d_gate_copyright");
        try
        {
            string[] forbiddenEntries =
            {
                "server/BazaarGameShared.dll",
                @"server\BazaarBattleService.dll",
                "data/GameData.db",
                "docs/recon/src_runtime/Foo.cs",
                "data/translations/en-US.bytes",
                "server/BazaarServer.pdb",
                "BazaarHub/hub-presets.json",
            };

            foreach (string entryName in forbiddenEntries)
            {
                string badZip = Path.Combine(sandbox, $"bad_{Guid.NewGuid():N}.zip");
                using (var za = ZipFile.Open(badZip, ZipArchiveMode.Create))
                {
                    var e = za.CreateEntry(entryName);
                    using var s = e.Open();
                    byte[] b = Utf8NoBom.GetBytes("stub");
                    s.Write(b, 0, b.Length);
                }

                var res = RunPublicSyncScan(badZip, checkCopyright: true);
                Assert.NotEqual(0, res.ExitCode);
                Assert.Contains("[COPYRIGHT-GATE-HIT]", res.StdErr, StringComparison.Ordinal);
            }

            // 洁净自研 Release 包（含 ghost_pool_balanced.jsonl + 内置 data/translations/zh-CN.bytes + custom_zh_overlay.json + LOCAL_ASSET_EXTRACTION.md）必须放行
            string repoRoot = TestDataLocator.ResolveRepoRoot();
            string realZhBytes = Path.Combine(repoRoot, "dist", "data", "translations", "zh-CN.bytes");
            string goodZip = Path.Combine(sandbox, "clean_release.zip");
            using (var za = ZipFile.Open(goodZip, ZipArchiveMode.Create))
            {
                void AddText(string name, string text)
                {
                    var e = za.CreateEntry(name);
                    using var s = e.Open();
                    byte[] b = Utf8NoBom.GetBytes(text);
                    s.Write(b, 0, b.Length);
                }

                AddText("README.md", "# Clean Release (PTR)\n");
                AddText("LOCAL_ASSET_EXTRACTION.md", "Copy from your local Steam PTR installation.\n");
                AddText("data/ghost_pool_balanced.jsonl", "{\"day\":1,\"hero\":\"Vanessa\"}\n");
                AddText("data/translations/custom_zh_overlay.json", "{\"schemaVersion\":1}\n");
                AddText("data/translations/manifest.json", "{\"locales\":[\"zh-CN\"]}\n");
                if (File.Exists(realZhBytes))
                {
                    za.CreateEntryFromFile(realZhBytes, "data/translations/zh-CN.bytes", CompressionLevel.Fastest);
                }
                else
                {
                    AddText("data/translations/zh-CN.bytes", "STUB_ZH_CN_BYTES_PAYLOAD");
                }
                string realSponsorQr = Path.Combine(repoRoot, "docs", "assets", "sponsor_qr.png");
                if (File.Exists(realSponsorQr))
                {
                    za.CreateEntryFromFile(realSponsorQr, "docs/assets/sponsor_qr.png", CompressionLevel.Fastest);
                    za.CreateEntryFromFile(realSponsorQr, "请作者喝杯咖啡_赞助码.png", CompressionLevel.Fastest);
                }
                AddText("payload/BazaarLauncher.dll", "FAKE_OPEN_SOURCE_PLUGIN");
            }

            var goodRes = RunPublicSyncScan(goodZip, checkCopyright: true);
            Assert.True(goodRes.ExitCode == 0, $"含内置 zh-CN.bytes 的洁净发布包应通过版权与零泄露门禁：\n{goodRes.StdOut}\n{goodRes.StdErr}");
        }
        finally
        {
            CleanupDir(sandbox);
        }
    }

    [Fact]
    public void ReleasePackScript_BundlesZhCnBytes_AndStandaloneServerHostPreservesBundledZhCnBytes()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string scriptText = File.ReadAllText(Path.Combine(repoRoot, "tools", "sync-github-public.ps1"), Encoding.UTF8);
        Assert.Contains("\"translations\\zh-CN.bytes\"", scriptText, StringComparison.OrdinalIgnoreCase);

        string hubDll = Path.Combine(Path.GetDirectoryName(_hubFx.HubExePath)!, "BazaarHub.dll");
        Assert.True(File.Exists(hubDll), $"未找到 BazaarHub.dll：{hubDll}");

        Assembly hubAsm = Assembly.LoadFrom(hubDll);
        Type hostType = hubAsm.GetType("BazaarHub.Services.StandaloneServerHost", throwOnError: true)!;
        MethodInfo ensureMethod = hostType.GetMethod("EnsureVanillaRuntimeAssets", BindingFlags.Public | BindingFlags.Static)!;
        string[] requiredDlls = (string[])hostType.GetField("RequiredVanillaServerDlls", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        string sandbox = CreateSandbox("w1d_bundled_zh_preserve");
        try
        {
            string srvDir = Path.Combine(sandbox, "server");
            string dataDir = Path.Combine(sandbox, "data");
            string dataTransDir = Path.Combine(dataDir, "translations");
            string fakeGameDir = Path.Combine(sandbox, "game");
            string fakeManaged = Path.Combine(fakeGameDir, "TheBazaar_Data", "Managed");
            string fakeStreaming = Path.Combine(fakeGameDir, "TheBazaar_Data", "StreamingAssets");
            string fakeLocalLow = Path.Combine(sandbox, "LocalLow");
            string fakeProdTrans = Path.Combine(fakeLocalLow, "prod", "cache", "translations");
            string fakePtrTrans = Path.Combine(fakeLocalLow, "ptr", "cache", "translations");

            Directory.CreateDirectory(srvDir);
            Directory.CreateDirectory(dataTransDir);
            Directory.CreateDirectory(fakeManaged);
            Directory.CreateDirectory(fakeStreaming);
            Directory.CreateDirectory(fakeProdTrans);
            Directory.CreateDirectory(fakePtrTrans);

            foreach (string dll in requiredDlls)
            {
                File.WriteAllText(Path.Combine(fakeManaged, dll), $"FAKE_{dll}", Utf8NoBom);
            }
            string zipSrc = Path.Combine(fakeStreaming, "GameData.db.zip");
            using (var za = ZipFile.Open(zipSrc, ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("GameData.db");
                using var s = e.Open();
                byte[] dbPayload = Utf8NoBom.GetBytes("FAKE_GAMEDATA_DB");
                s.Write(dbPayload, 0, dbPayload.Length);
            }

            // 预置发布包内置健康 zh-CN.bytes（300 KB，故意设置较旧修改时间），
            // 同时在本机 prod 放缩小版（10 KB）、在 ptr 放放大污染版（400 KB）且均为较新修改时间
            byte[] bundledZhPayload = new byte[300 * 1024];
            Array.Fill(bundledZhPayload, (byte)'B');
            string bundledZhPath = Path.Combine(dataTransDir, "zh-CN.bytes");
            File.WriteAllBytes(bundledZhPath, bundledZhPayload);
            File.SetLastWriteTimeUtc(bundledZhPath, DateTime.UtcNow.AddDays(-7));

            byte[] staleProdPayload = new byte[10 * 1024];
            Array.Fill(staleProdPayload, (byte)'P');
            File.WriteAllBytes(Path.Combine(fakeProdTrans, "zh-CN.bytes"), staleProdPayload);
            File.WriteAllText(Path.Combine(fakeProdTrans, "ko-KR.bytes"), "FAKE_KO_KR", Utf8NoBom);

            byte[] pollutedPtrPayload = new byte[400 * 1024];
            Array.Fill(pollutedPtrPayload, (byte)'X');
            File.WriteAllBytes(Path.Combine(fakePtrTrans, "zh-CN.bytes"), pollutedPtrPayload);

            var logs = new List<string>();
            object? resObj = ensureMethod.Invoke(null, new object?[]
            {
                srvDir,
                dataDir,
                fakeGameDir,
                fakeLocalLow,
                (Action<string>)(msg => logs.Add(msg))
            });
            Assert.NotNull(resObj);

            Type resType = resObj!.GetType();
            bool ready = (bool)resType.GetProperty("Ready")!.GetValue(resObj)!;
            int copiedTrans = (int)resType.GetProperty("CopiedTranslationCount")!.GetValue(resObj)!;
            bool hasZh = (bool)resType.GetProperty("HasZhCnTranslation")!.GetValue(resObj)!;

            Assert.True(ready, "预置内置 zh-CN.bytes 场景下 EnsureVanillaRuntimeAssets 应成功就绪");
            Assert.True(hasZh, "HasZhCnTranslation 应为 true");
            Assert.Equal(1, copiedTrans); // 仅补齐 ko-KR.bytes，绝不覆写内置 zh-CN.bytes
            Assert.Equal(bundledZhPayload, File.ReadAllBytes(bundledZhPath));
            Assert.True(File.Exists(Path.Combine(dataTransDir, "ko-KR.bytes")));
            Assert.Contains(logs, l => l.Contains("优先保全", StringComparison.Ordinal));
        }
        finally
        {
            CleanupDir(sandbox);
        }
    }

    [Fact]
    public void SponsorAndCommunityAssets_AreEmbeddedInBazaarHub_AndBundledCleanlyBySyncScript()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();

        // 1. 权威赞赏码图片存在、体积正常且为有效 PNG，且通过零泄露/版权门禁
        string sponsorQrPath = Path.Combine(repoRoot, "docs", "assets", "sponsor_qr.png");
        Assert.True(File.Exists(sponsorQrPath), $"未找到赞赏码原图：{sponsorQrPath}");
        byte[] qrBytes = File.ReadAllBytes(sponsorQrPath);
        Assert.True(qrBytes.Length > 10 * 1024, $"赞赏码图片体积异常偏小：{qrBytes.Length}");
        byte[] pngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Assert.Equal(pngMagic, qrBytes.Take(8).ToArray());

        var qrScan = RunPublicSyncScan(sponsorQrPath, checkCopyright: true);
        Assert.True(qrScan.ExitCode == 0, $"docs/assets/sponsor_qr.png 应通过零泄露与版权门禁：\n{qrScan.StdOut}\n{qrScan.StdErr}");

        // 2. sync-github-public.ps1 显式同步 docs\assets\sponsor_qr.png 并在发布包根目录打包「请作者喝杯咖啡_赞助码.png」
        string scriptText = File.ReadAllText(Path.Combine(repoRoot, "tools", "sync-github-public.ps1"), Encoding.UTF8);
        Assert.Contains(@"assets\sponsor_qr.png", scriptText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("请作者喝杯咖啡_赞助码.png", scriptText, StringComparison.Ordinal);

        // 3. BazaarHub.dll 已正确嵌入赞赏码 PNG 资源（零外部文件依赖）
        string hubDll = Path.Combine(Path.GetDirectoryName(_hubFx.HubExePath)!, "BazaarHub.dll");
        Assert.True(File.Exists(hubDll), $"未找到 BazaarHub.dll：{hubDll}");
        Assembly hubAsm = Assembly.LoadFrom(hubDll);
        using Stream? resStream = hubAsm.GetManifestResourceStream("BazaarHub.Resources.sponsor_qr.png");
        Assert.NotNull(resStream);
        byte[] embeddedHeader = new byte[8];
        int readLen = resStream!.Read(embeddedHeader, 0, embeddedHeader.Length);
        Assert.Equal(8, readLen);
        Assert.Equal(pngMagic, embeddedHeader);
        Assert.True(resStream.Length > 10 * 1024, "嵌入的赞赏码资源体积异常偏小");

        // 4. 客户端 README 与公开仓 README 均包含统一自愿喝杯咖啡文案、QQ 群与完整致谢名单，且不含禁词
        const string expectedDonorWall =
            "平福（捐赠九次）、Octp、知命不保、木叶的秋、Mr.WaveYerh、Mbird🈷鳥、花瓣脱离花蕊（捐赠三次 & 阿里云 OSS 赞助）、烟雨风痕、宣。鼎、十八、一条小鼬鼬、idéal noir，以及四位没留名字的好心人（其中一位已捐赠两次）";
        string forbiddenServerCostWord = "\u81ea\u5efa\u670d\u5e26\u5bbd";
        string forbiddenSubsidyWord = "\u8865\u8d34\u81ea\u5efa\u670d";
        string[] readmes =
        {
            Path.Combine(repoRoot, "dist", "client", "README.md"),
            Path.Combine(repoRoot, "dist", "github-public-repo", "README.md")
        };
        foreach (string readmePath in readmes)
        {
            if (!File.Exists(readmePath)) continue;
            string md = File.ReadAllText(readmePath, Encoding.UTF8);
            Assert.Contains("1130986925", md, StringComparison.Ordinal);
            Assert.Contains("https://qm.qq.com/q/fdzbOSoPug", md, StringComparison.Ordinal);
            Assert.Contains("本项目永久开源免费，赞助完全自愿、无任何付费门槛，感谢请作者喝杯咖啡，支持项目长期更新与维护", md, StringComparison.Ordinal);
            Assert.Contains(expectedDonorWall, md, StringComparison.Ordinal);
            Assert.Contains("平福（捐赠九次）", md, StringComparison.Ordinal);
            Assert.Contains("烟雨风痕", md, StringComparison.Ordinal);
            Assert.Contains("宣。鼎", md, StringComparison.Ordinal);
            Assert.Contains("十八", md, StringComparison.Ordinal);
            Assert.Contains("一条小鼬鼬", md, StringComparison.Ordinal);
            Assert.Contains("Octp", md, StringComparison.Ordinal);
            Assert.Contains("知命不保", md, StringComparison.Ordinal);
            Assert.Contains("木叶的秋", md, StringComparison.Ordinal);
            Assert.Contains("Mr.WaveYerh", md, StringComparison.Ordinal);
            Assert.Contains("Mbird🈷鳥", md, StringComparison.Ordinal);
            Assert.Contains("花瓣脱离花蕊（捐赠三次 & 阿里云 OSS 赞助）", md, StringComparison.Ordinal);
            Assert.Contains("idéal noir", md, StringComparison.Ordinal);
            Assert.Contains("四位没留名字的好心人（其中一位已捐赠两次）", md, StringComparison.Ordinal);
            Assert.DoesNotContain("三位没留名字的好心人", md, StringComparison.Ordinal);
            Assert.DoesNotContain("五位没留名字的好心人", md, StringComparison.Ordinal);
            Assert.Contains("排名不分先后，赞助时欢迎备注昵称，将录入下期致谢墙", md, StringComparison.Ordinal);
            Assert.DoesNotContain(forbiddenServerCostWord, md, StringComparison.Ordinal);
            Assert.DoesNotContain(forbiddenSubsidyWord, md, StringComparison.Ordinal);
        }

        // 5. BazaarHub SponsorDialog.cs 致谢墙与 README 保持一致
        string sponsorDialogPath = Path.Combine(repoRoot, "src", "BazaarHub", "UI", "SponsorDialog.cs");
        Assert.True(File.Exists(sponsorDialogPath), $"未找到 SponsorDialog.cs：{sponsorDialogPath}");
        string sponsorDialogSrc = File.ReadAllText(sponsorDialogPath, Encoding.UTF8);
        Assert.Contains(expectedDonorWall, sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("平福（捐赠九次）", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("Octp", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("知命不保", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("木叶的秋", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("Mr.WaveYerh", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("Mbird🈷鳥", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("花瓣脱离花蕊（捐赠三次 & 阿里云 OSS 赞助）", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("烟雨风痕", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("宣。鼎", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("十八", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("一条小鼬鼬", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("idéal noir", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.Contains("四位没留名字的好心人（其中一位已捐赠两次）", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("三位没留名字的好心人", sponsorDialogSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("五位没留名字的好心人", sponsorDialogSrc, StringComparison.Ordinal);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunPublicSyncScan(string targetPath, bool checkCopyright)
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string scriptPath = Path.Combine(repoRoot, "tools", "sync-github-public.ps1");
        Assert.True(File.Exists(scriptPath), $"未找到脚本：{scriptPath}");

        var psi = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("-ScanOnlyTarget");
        psi.ArgumentList.Add(targetPath);
        if (checkCopyright)
        {
            psi.ArgumentList.Add("-CheckCopyright");
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 pwsh 执行零泄露扫描");
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(45000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("sync-github-public.ps1 -ScanOnlyTarget 执行超时");
        }
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }

    private static string CreateSandbox(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
