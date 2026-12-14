using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.RegularExpressions;
using BazaarCore.Tests.TestInfrastructure;

namespace BazaarCore.Tests;

/// <summary>
/// P0 PC 一键直传云端（构建期零泄露元数据注入 + 外置/内嵌/活跃服优先级链 + 发群双预设硬门禁）
/// 与 PC/Android F8 浮窗顶栏 1:1 布局对齐 + 醒目 BUG-XXXX 结果弹窗 + 玩家文案去工程黑话全覆盖回归测试。
/// </summary>
public sealed class PcDiagnosticsAndLayoutParityTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private readonly Wave2CLauncherAssemblyFixture _fx;

    public PcDiagnosticsAndLayoutParityTests(Wave2CLauncherAssemblyFixture fx) => _fx = fx;

    private static string RepoRoot => TestDataLocator.ResolveRepoRoot();

    private static string ReadRepoFile(params string[] segments)
    {
        string path = Path.Combine(new[] { RepoRoot }.Concat(segments).ToArray());
        Assert.True(File.Exists(path), $"预期源码文件不存在：{path}");
        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static string StripComments(string source)
    {
        string noBlock = Regex.Replace(source, @"/\*[\s\S]*?\*/", string.Empty);
        return Regex.Replace(noBlock, @"//[^\r\n]*", string.Empty);
    }

    private static string StripPythonComments(string source)
        => Regex.Replace(source, @"#[^\r\n]*", string.Empty);

    private static string ExtractMethodBody(string source, string methodSignatureAnchor, string nextAnchor)
    {
        int start = source.IndexOf(methodSignatureAnchor, StringComparison.Ordinal);
        Assert.True(start >= 0, $"未找到方法锚点：{methodSignatureAnchor}");
        int end = source.IndexOf(nextAnchor, start + methodSignatureAnchor.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"未找到结束锚点：{nextAnchor}");
        return source.Substring(start, end - start);
    }

    private static Assembly BuildDynamicMetadataAssembly(string? key, string? value)
    {
        var asmName = new AssemblyName($"BazaarDiagMetaTest_{Guid.NewGuid():N}");
        var ab = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
        if (key != null && value != null)
        {
            ConstructorInfo ctor = typeof(AssemblyMetadataAttribute).GetConstructor(new[] { typeof(string), typeof(string) })!;
            ab.SetCustomAttribute(new CustomAttributeBuilder(ctor, new object[] { key, value }));
        }
        return ab;
    }

    [Fact]
    public void ResolveEffectiveRemoteReportUrlCore_PriorityChain_RespectsDisable_AndUsesEmbeddedMetadata()
    {
        Type diagType = _fx.LauncherAssembly.GetType("BazaarLauncher.Core.PcDiagnosticsBundler", throwOnError: true)!;
        MethodInfo coreMethod = diagType.GetMethod(
            "ResolveEffectiveRemoteReportUrlCore",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo readEmbeddedMethod = diagType.GetMethod(
            "ReadEmbeddedDefaultRemoteUrl",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.NotNull(coreMethod);
        Assert.NotNull(readEmbeddedMethod);

        string InvokeCore(
            bool hasExternal,
            bool externalEnabled,
            string? externalUrl,
            string? embeddedUrl,
            string? activeUrl,
            string? hubCustomUrl,
            string? savedProfileUrl)
        {
            return (string)coreMethod.Invoke(null, new object?[]
            {
                hasExternal,
                externalEnabled,
                externalUrl,
                embeddedUrl,
                activeUrl,
                hubCustomUrl,
                savedProfileUrl,
            })!;
        }

        // ① 外置 preset 生效时优先级最高（高于构建期注入与活跃服）
        Assert.Equal(
            "https://ext.example.com",
            InvokeCore(
                hasExternal: true,
                externalEnabled: true,
                externalUrl: "https://ext.example.com/",
                embeddedUrl: "https://embedded.example.com",
                activeUrl: "https://active.example.com",
                hubCustomUrl: "https://hub.example.com",
                savedProfileUrl: "https://saved.example.com"));

        // ② 外置 preset 显式 enabled == false 时严格尊重禁用，绝不回退到构建期注入或活跃服
        Assert.Equal(
            string.Empty,
            InvokeCore(
                hasExternal: true,
                externalEnabled: false,
                externalUrl: "https://ext.example.com",
                embeddedUrl: "https://embedded.example.com",
                activeUrl: "https://active.example.com",
                hubCustomUrl: "https://hub.example.com",
                savedProfileUrl: "https://saved.example.com"));

        // ③ 外置缺失 + 纯单机（127.0.0.1:18080）时，自动命中构建期注入 AssemblyMetadata 非回环地址
        Assert.Equal(
            "https://embedded.example.com:8443",
            InvokeCore(
                hasExternal: false,
                externalEnabled: true,
                externalUrl: string.Empty,
                embeddedUrl: "https://embedded.example.com:8443/",
                activeUrl: "http://127.0.0.1:18080",
                hubCustomUrl: string.Empty,
                savedProfileUrl: string.Empty));

        // ④ 回环地址（127.0.0.1 / localhost / ::1 / 0.0.0.0）与非法协议全部拒收，继续顺延至有效远端源
        Assert.Equal(
            "http://203.0.113.10:8080",
            InvokeCore(
                hasExternal: true,
                externalEnabled: true,
                externalUrl: "http://127.0.0.1:8080",
                embeddedUrl: "http://localhost:8080",
                activeUrl: "http://[::1]:18080",
                hubCustomUrl: "http://0.0.0.0:8080",
                savedProfileUrl: "http://203.0.113.10:8080/"));

        Assert.Equal(
            "https://active.example.org",
            InvokeCore(
                hasExternal: false,
                externalEnabled: true,
                externalUrl: string.Empty,
                embeddedUrl: "ftp://invalid.example.com",
                activeUrl: "https://active.example.org/",
                hubCustomUrl: string.Empty,
                savedProfileUrl: string.Empty));

        // ⑤ 全部缺失或均为回环时返回空串（优雅降级本地落盘）
        Assert.Equal(
            string.Empty,
            InvokeCore(
                hasExternal: false,
                externalEnabled: true,
                externalUrl: string.Empty,
                embeddedUrl: string.Empty,
                activeUrl: "http://127.0.0.1:18080",
                hubCustomUrl: "http://localhost:8080",
                savedProfileUrl: string.Empty));

        // ⑥ 真实 AssemblyMetadata("BazaarDefaultRemoteUrl") 解析验证：非回环放行、回环拒收、公开默认编译为空串
        Assembly validMetaAsm = BuildDynamicMetadataAssembly("BazaarDefaultRemoteUrl", "https://feedback.example.com/");
        Assert.Equal("https://feedback.example.com", (string)readEmbeddedMethod.Invoke(null, new object?[] { validMetaAsm })!);

        Assembly loopbackMetaAsm = BuildDynamicMetadataAssembly("BazaarDefaultRemoteUrl", "http://127.0.0.1:8080");
        Assert.Equal(string.Empty, (string)readEmbeddedMethod.Invoke(null, new object?[] { loopbackMetaAsm })!);

        Assembly emptyMetaAsm = BuildDynamicMetadataAssembly(null, null);
        Assert.Equal(string.Empty, (string)readEmbeddedMethod.Invoke(null, new object?[] { emptyMetaAsm })!);
    }

    [Fact]
    public void BuildTimeMetadataInjection_AndHubFallback_AreZeroLeakAndWired()
    {
        string launcherCsproj = ReadRepoFile("src", "BazaarLauncher", "BazaarLauncher.csproj");
        string hubCsproj = ReadRepoFile("src", "BazaarHub", "BazaarHub.csproj");
        string hubPresetSrc = StripComments(ReadRepoFile("src", "BazaarHub", "Services", "HubPresetLoader.cs"));
        string mainFormSrc = StripComments(ReadRepoFile("src", "BazaarHub", "UI", "MainForm.cs"));

        // 1. 两份 .csproj 均支持可选 -p:BazaarDefaultRemoteUrl，源码默认恒为空串 100% 零泄露
        foreach (string csproj in new[] { launcherCsproj, hubCsproj })
        {
            Assert.Contains("<BazaarDefaultRemoteUrl Condition=\"'$(BazaarDefaultRemoteUrl)' == ''\"></BazaarDefaultRemoteUrl>", csproj, StringComparison.Ordinal);
            Assert.Contains("Condition=\"'$(BazaarDefaultRemoteUrl)' != ''\"", csproj, StringComparison.Ordinal);
            Assert.Contains("System.Reflection.AssemblyMetadataAttribute", csproj, StringComparison.Ordinal);
            Assert.Contains("<_Parameter1>BazaarDefaultRemoteUrl</_Parameter1>", csproj, StringComparison.Ordinal);
            Assert.Contains("<_Parameter2>$(BazaarDefaultRemoteUrl)</_Parameter2>", csproj, StringComparison.Ordinal);
        }

        // 2. HubPresetLoader 与 MainForm 均接入构建期注入与统一优先级链，Hub 上报按钮免外置文件亦可用
        Assert.Contains("ReadEmbeddedDefaultRemoteUrl", hubPresetSrc, StringComparison.Ordinal);
        Assert.Contains("IsPresetExplicitlyDisabled", hubPresetSrc, StringComparison.Ordinal);
        Assert.Contains("ResolveEffectiveRemoteReportUrlCore", hubPresetSrc, StringComparison.Ordinal);
        Assert.Contains("ResolveEffectiveRemoteReportUrl(", hubPresetSrc, StringComparison.Ordinal);
        Assert.Contains("ResolveHubRemoteReportEndpoint()", mainFormSrc, StringComparison.Ordinal);
        Assert.Contains("_diagPage.SetRemoteUploadAvailable(ResolveHubRemoteReportEndpoint() != null)", mainFormSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void PcF8TopBar_MatchesAndroidFiveButtonsInExactOrder_AndIncludesResultDialog()
    {
        string panelsSrc = StripComments(ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.Panels.cs"));
        string extTabsSrc = StripComments(ReadRepoFile("src", "BazaarLauncher", "CustomGameplayUI.ExtendedTabs.cs"));
        string nativeOptSrc = StripComments(ReadRepoFile("src", "BazaarLauncher", "Modules", "NativeOptionsDadaozhaSection.cs"));

        // 1. PC F8 顶栏右侧 5 键顺序严格对齐 Android：[上报] [大厅] [贴边/回球] [设置] [收起]
        string headerBody = ExtractMethodBody(panelsSrc, "private void BuildModalHeader(", "private void OpenNativeGameSettings(");
        int idxUpload = headerBody.IndexOf("\"BtnHeaderUploadDiag\"", StringComparison.Ordinal);
        int idxLobby = headerBody.IndexOf("\"BtnHeaderReturnLobby\"", StringComparison.Ordinal);
        int idxDock = headerBody.IndexOf("\"BtnModalDockToggle\"", StringComparison.Ordinal);
        int idxSettings = headerBody.IndexOf("\"BtnHeaderSettings\"", StringComparison.Ordinal);
        int idxClose = headerBody.IndexOf("\"BtnClose\"", StringComparison.Ordinal);

        Assert.True(idxUpload >= 0, "F8 顶栏缺少 [上报] 按钮 BtnHeaderUploadDiag");
        Assert.True(idxLobby > idxUpload, "F8 顶栏顺序错误：[大厅] 必须在 [上报] 之后");
        Assert.True(idxDock > idxLobby, "F8 顶栏顺序错误：[贴边/回球] 必须在 [大厅] 之后");
        Assert.True(idxSettings > idxDock, "F8 顶栏顺序错误：[设置] 必须在 [贴边/回球] 之后");
        Assert.True(idxClose > idxSettings, "F8 顶栏顺序错误：[收起] 必须在 [设置] 之后");

        Assert.Contains("\"上报\"", headerBody, StringComparison.Ordinal);
        Assert.Contains("\"大厅\"", headerBody, StringComparison.Ordinal);
        Assert.Contains("\"贴边\"", headerBody, StringComparison.Ordinal);
        Assert.Contains("\"设置\"", headerBody, StringComparison.Ordinal);
        Assert.Contains("\"收起\"", headerBody, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnHeaderExportDiag", headerBody, StringComparison.Ordinal);
        Assert.DoesNotContain("BtnHeaderVisualReset", headerBody, StringComparison.Ordinal);

        // 贴边/回球动态切换文案对齐
        string dockRefreshBody = ExtractMethodBody(panelsSrc, "private void RefreshModalDockToggleVisual(", "private void OnHudDockHoverChanged(");
        Assert.Contains("\"回球\"", dockRefreshBody, StringComparison.Ordinal);
        Assert.Contains("\"贴边\"", dockRefreshBody, StringComparison.Ordinal);

        // 2. 第二行 TabBar 不再挤占贴边按钮，保持扁平 4 栏 [模式玩法] [沙盒发卡] [Mod] [社交]
        string tabBarBody = ExtractMethodBody(panelsSrc, "private void BuildModalTabBar(", "private void BuildNormalTabBody(");
        Assert.DoesNotContain("BtnModalDockToggle", tabBarBody, StringComparison.Ordinal);
        int t1 = tabBarBody.IndexOf("\"模式玩法\"", StringComparison.Ordinal);
        int t2 = tabBarBody.IndexOf("\"沙盒发卡\"", StringComparison.Ordinal);
        int t3 = tabBarBody.IndexOf("\"Mod\"", StringComparison.Ordinal);
        int t4 = tabBarBody.IndexOf("\"社交\"", StringComparison.Ordinal);
        Assert.True(t1 >= 0 && t2 > t1 && t3 > t2 && t4 > t3, "F8 第二行 TabBar 必须保持 [模式玩法] [沙盒发卡] [Mod] [社交] 顺序");

        // 3. 醒目 BUG-XXXX 上报结果弹窗（F8 顶栏与原生设置页共用）
        string dialogBody = ExtractMethodBody(panelsSrc, "private void EnsureDiagResultDialogBuilt(", "private void OnModalDockToggleClicked(");
        Assert.Contains("ShowDiagnosticUploadResultDialog", dialogBody, StringComparison.Ordinal);
        Assert.Contains("反馈单号：", dialogBody, StringComparison.Ordinal);
        Assert.Contains("\"复制单号\"", dialogBody, StringComparison.Ordinal);
        Assert.Contains("\"导出本地日志\"", dialogBody, StringComparison.Ordinal);
        Assert.Contains("\"复制日志\"", dialogBody, StringComparison.Ordinal);
        Assert.Contains("\"完成\"", dialogBody, StringComparison.Ordinal);

        Assert.Contains("ShowDiagnosticUploadResultDialog(", extTabsSrc, StringComparison.Ordinal);
        Assert.Contains("ShowDiagnosticUploadResultDialog(", nativeOptSrc, StringComparison.Ordinal);

        // 4. [画面重置] 已优雅收纳至原生设置页与社交快捷条，且严守 Rule D 零回流
        Assert.Contains("BtnNativeVisualReset", nativeOptSrc, StringComparison.Ordinal);
        Assert.Contains("\"画面重置\"", nativeOptSrc, StringComparison.Ordinal);
        Assert.Contains("BtnSocialVisualReset", extTabsSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateCard(", nativeOptSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("ColCardBg", nativeOptSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("SetAsLastSibling()", nativeOptSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void PcDiagnosticsBundler_PlayerFacingMessages_ContainZeroEngineeringJargon()
    {
        string bundlerSrc = StripComments(ReadRepoFile("src", "BazaarLauncher", "Core", "PcDiagnosticsBundler.cs"));

        string exportBody = ExtractMethodBody(bundlerSrc, "internal static void ExportBundleToDiskAsync(", "internal static string ReadEmbeddedDefaultRemoteUrl(");
        string summaryBody = ExtractMethodBody(bundlerSrc, "internal static string GetEffectiveRemoteTargetDisplaySummary(", "private static string ResolveHubSettingsRemoteUrl(");
        string uploadBody = ExtractMethodBody(bundlerSrc, "internal static void UploadBundleReportAsync(Action<DiagnosticUploadResult>", "private static string SaveBundleToConfigDisk(");

        string combinedPlayerFacing = exportBody + "\n" + summaryBody + "\n" + uploadBody;

        string[] forbiddenJargon =
        {
            "hub-presets.json",
            "预设云服",
            "脱敏",
            "飞行环",
            "诊断包",
            "BepInEx",
        };

        foreach (string word in forbiddenJargon)
        {
            Assert.DoesNotContain(word, combinedPlayerFacing, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("上传成功 · 反馈单号：", uploadBody, StringComparison.Ordinal);
        Assert.Contains("暂时无法连接反馈服务器，问题日志已自动保存到本地并复制", uploadBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleasePipeline_DecouplesPublicAndPrivateZip_AndPublishScriptEnforcesDualPresets()
    {
        string bumpPy = ReadRepoFile(".agents", "skills", "bazaar-release-pipeline", "scripts", "bump_and_package.py");
        string publishPy = ReadRepoFile(".agents", "skills", "bazaar-release-pipeline", "scripts", "publish_qq_group_files.py");
        string skillMd = ReadRepoFile(".agents", "skills", "bazaar-release-pipeline", "SKILL.md");
        string publicSyncPs1 = ReadRepoFile("tools", "sync-github-public.ps1");

        // 1. bump_and_package.py 支持构建期注入与独立私域发群包构建
        Assert.Contains("-p:BazaarDefaultRemoteUrl=", bumpPy, StringComparison.Ordinal);
        Assert.Contains("--build-private-release-zip", bumpPy, StringComparison.Ordinal);
        Assert.Contains("def build_private_release_zip(", bumpPy, StringComparison.Ordinal);
        Assert.Contains("BazaarHub/hub-presets.json", bumpPy, StringComparison.Ordinal);
        Assert.Contains("payload/BepInEx/config/hub-presets.json", bumpPy, StringComparison.Ordinal);

        // 2. GitHub 公开脱敏编译流程严禁传入 BazaarDefaultRemoteUrl（100% 零泄露）
        Assert.DoesNotContain("BazaarDefaultRemoteUrl", publicSyncPs1, StringComparison.Ordinal);

        // 3. publish_qq_group_files.py 发群前强制校验双处非回环 hub-presets.json 且非注释代码严禁回退公开包
        string publishPyCode = StripPythonComments(publishPy);
        Assert.Contains("def validate_pc_release_zip_for_qq_group(", publishPyCode, StringComparison.Ordinal);
        Assert.Contains("BazaarHub/hub-presets.json", publishPyCode, StringComparison.Ordinal);
        Assert.Contains("payload/BepInEx/config/hub-presets.json", publishPyCode, StringComparison.Ordinal);
        Assert.Contains("_is_valid_non_loopback_remote_url", publishPyCode, StringComparison.Ordinal);
        Assert.DoesNotContain("github-release", publishPyCode, StringComparison.Ordinal);

        // 4. SKILL.md 废除硬链接公开包，改用 --build-private-release-zip
        Assert.Contains("--build-private-release-zip", skillMd, StringComparison.Ordinal);
        Assert.DoesNotContain("`大盗扎-win版-v<X.Y>.zip` → `dist/github-release/TheBazaar-SelfHosted-Full-v<X.Y>.zip`", skillMd, StringComparison.Ordinal);
    }
}
