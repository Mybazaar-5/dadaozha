using System.Text.RegularExpressions;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 5 安卓原生崩溃法医排查（BUG-V3YZ: fault_addr=0x0040000000000008）跨仓防回归源码契约测试：
/// 1. 锁死 UnityEngine.Sprite.Create(4) 必须使用 FindMethodByNameAndParamTypes 精确校验 (Texture2D, Rect, Vector2, Single) 与静态标记，
///    绝不回退盲查 FindMethodByNameAndParams(clsSprite, "Create", 4) 误命中排在前面的 internal Create(Rect, Vector2, Single, Texture2D)；
/// 2. 锁死英雄立绘缓存 g_cachedHeroSprites 使用强 GC 句柄、HeroPortraitSnapshot 使用 ManagedWeakRef 且接入 PruneUnusedModTextures 防底层纹理被 5 分钟 LRU 误销毁；
/// 3. 锁死 ARM64 TBI 兼容指针边界守卫 IsPlausibleUserPtr / IsPlausibleManagedObjPtr 覆盖 SafeInvoke / ReadObjectField / WriteObjectField / IsUnityObjectClass；
/// 4. 锁死全仓触类旁通消歧：BoardUIController.Init(1) 必须用 "Models.Player" 避开 GameSimEventPlayerInitialized，
///    Component.GetComponentsInChildren(2) 必须显式传 "System.Type"，FindMethodByNameAndParams 优先跳过开放泛型定义；
/// 5. 锁死 build_native_hook.py Gate D 静态门禁锚点常驻生效。
/// </summary>
public sealed class Wave5CrashFixContractTests
{
    private static string ResolveMainRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln"))
                && Directory.Exists(Path.Combine(dir.FullName, "src", "BazaarCore")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未能从测试运行目录向上定位 Bazaar.sln 主仓根目录。");
    }

    private static string? TryResolveAndroidRepoRoot()
    {
        string candidate = Path.GetFullPath(Path.Combine(ResolveMainRepoRoot(), "..", "thebazaar-android"));
        return Directory.Exists(Path.Combine(candidate, "native-hook")) ? candidate : null;
    }

    private static string StripSingleLineComments(string source)
    {
        var sb = new System.Text.StringBuilder(source.Length);
        foreach (var line in source.Split('\n'))
        {
            int idx = line.IndexOf("//", StringComparison.Ordinal);
            sb.AppendLine(idx >= 0 ? line[..idx] : line);
        }
        return sb.ToString();
    }

    [Fact]
    public void AndroidNativeBridge_SpriteCreate4_MustUseExact4ParamTypeMatching_PreventBugV3yzSegfault()
    {
        string? androidRoot = TryResolveAndroidRepoRoot();
        if (androidRoot == null) return;

        string bridgeCode = StripSingleLineComments(
            File.ReadAllText(Path.Combine(androidRoot, "native-hook", "bazaar_mod_bridge.cpp")));

        // 绝不允许盲查 4 参 Sprite.Create（会命中 internal static Create(Rect, Vector2, Single, Texture2D) 导致 SIGSEGV 0x0040000000000008）
        Assert.DoesNotMatch(
            new Regex(@"FindMethodByNameAndParams\s*\([^,]+,\s*""Create""\s*,\s*4\s*\)"),
            bridgeCode);

        // 必须通过精确多参签名查找绑定 (Texture2D, Rect, Vector2, Single) 静态重载
        Assert.Contains("FindMethodByNameAndParamTypes(", bridgeCode, StringComparison.Ordinal);
        Assert.Matches(
            new Regex(@"kSpriteCreate4Params\[4\]\s*=\s*\{\s*""Texture2D""\s*,\s*""Rect""\s*,\s*""Vector2""\s*,\s*""Single""\s*\}"),
            bridgeCode);
        Assert.Matches(
            new Regex(@"FindMethodByNameAndParamTypes\s*\(\s*clsSprite\s*,\s*""Create""\s*,\s*kSpriteCreate4Params\s*,\s*4\s*,\s*(?:/\*[^*]*\*/\s*)?1\s*\)"),
            bridgeCode);
    }

    [Fact]
    public void AndroidNativeBridge_HeroPortraitCacheAndPointerGuards_PreventUafAndCorruptPointerDeref()
    {
        string? androidRoot = TryResolveAndroidRepoRoot();
        if (androidRoot == null) return;

        string bridgeCode = StripSingleLineComments(
            File.ReadAllText(Path.Combine(androidRoot, "native-hook", "bazaar_mod_bridge.cpp")));

        // 英雄立绘缓存禁止裸存托管指针，必须使用强/弱 GC 句柄并接入主线程纹理淘汰保护与维护清理
        Assert.DoesNotMatch(
            new Regex(@"unordered_map\s*<\s*std::string\s*,\s*Il2CppObject\s*\*\s*>\s*g_cachedHeroSprites"),
            bridgeCode);
        Assert.DoesNotMatch(
            new Regex(@"struct\s+HeroPortraitSnapshot\s*\{[^}]*Il2CppObject\s*\*"),
            bridgeCode);
        Assert.Contains("struct CachedHeroSprite", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("CollectLiveHeroPortraitShas(liveMatShas)", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("PruneDeadHeroPortraitSnapshots(deadCount)", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("PruneStaleHeroPortraitSprites(", bridgeCode, StringComparison.Ordinal);

        // ARM64 TBI 兼容指针边界守卫必须覆盖核心反射入口且保留顶字节掩码 0x00FFFFFFFFFFFFFFULL
        Assert.Contains("IsPlausibleUserPtr(", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("IsPlausibleManagedObjPtr(", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("0x00FFFFFFFFFFFFFFULL", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("il2cpp_method_is_generic", bridgeCode, StringComparison.Ordinal);
    }

    [Fact]
    public void AndroidNativeHooks_AllAuditedAmbiguousOverloadsAndGateD_AreDisambiguatedAndLocked()
    {
        string? androidRoot = TryResolveAndroidRepoRoot();
        if (androidRoot == null) return;

        string vrCode = StripSingleLineComments(
            File.ReadAllText(Path.Combine(androidRoot, "native-hook", "bazaar_visual_reset.hpp")));
        string perfCode = StripSingleLineComments(
            File.ReadAllText(Path.Combine(androidRoot, "native-hook", "bazaar_mobile_perf.hpp")));
        string buildScript = File.ReadAllText(Path.Combine(androidRoot, "scripts", "build_native_hook.py"));

        // BoardUIController.Init(1) 严禁宽泛匹配 "Player"（会误钩 private Init(GameSimEventPlayerInitialized)）
        Assert.DoesNotMatch(
            new Regex(@"FindMethodByNameAndParams\s*\([^,]+,\s*""Init""\s*,\s*1\s*,\s*""Player""\s*\)"),
            vrCode);
        Assert.Contains("FindMethodByNameAndParams(clsBoardUi, \"Init\", 1, \"Models.Player\")", vrCode, StringComparison.Ordinal);

        // Component.GetComponentsInChildren(2) 必须显式指定 "System.Type" 避开泛型重载
        Assert.DoesNotMatch(
            new Regex(@"FindMethodByNameAndParams\s*\([^,]+,\s*""GetComponentsInChildren""\s*,\s*2\s*\)"),
            perfCode);
        Assert.Contains("FindMethodByNameAndParams(clsComp, \"GetComponentsInChildren\", 2, \"System.Type\")", perfCode, StringComparison.Ordinal);

        // build_native_hook.py Gate D 静态硬门禁必须存在
        Assert.Contains("Gate D (BUG-V3YZ", buildScript, StringComparison.Ordinal);
    }
}
