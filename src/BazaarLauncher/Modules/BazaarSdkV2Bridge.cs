using System;
using System.Reflection;
using BazaarLauncher.Core;
using HarmonyLib;

namespace BazaarLauncher.Modules;

/// <summary>
/// 零 Unity 依赖的 Bazaar.Sdk V2 URL 重定向与用户名请求头纯 .NET 逻辑内核，供单元测试直测。
/// </summary>
public static class BazaarSdkV2UrlCore
{
    public const string DefaultFallbackServerBase = "http://127.0.0.1:8080";

    /// <summary>
    /// 解析供 Bazaar.Sdk 使用的自建服根地址（彻底绕过原版非 loopback 强制 HTTPS 校验）。
    /// </summary>
    public static string ResolveSdkServerAddress(string configuredServerBase)
    {
        if (string.IsNullOrWhiteSpace(configuredServerBase))
            return DefaultFallbackServerBase;

        string trimmed = configuredServerBase.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return trimmed;
        }

        return DefaultFallbackServerBase;
    }

    /// <summary>
    /// 若出站 URL 意外指向官方 playthebazaar.com 域，则保留路径与 Query 并安全重写至自建服基址。
    /// </summary>
    public static bool TryRewritePlayTheBazaarUrl(string originalUrl, string configuredServerBase, out string rewrittenUrl)
    {
        rewrittenUrl = originalUrl;
        if (string.IsNullOrWhiteSpace(originalUrl))
            return false;

        if (!Uri.TryCreate(originalUrl.Trim(), UriKind.Absolute, out var origUri))
            return false;

        string host = origUri.Host ?? string.Empty;
        bool isOfficialHost =
            string.Equals(host, "playthebazaar.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".playthebazaar.com", StringComparison.OrdinalIgnoreCase);
        if (!isOfficialHost)
            return false;

        string targetBase = ResolveSdkServerAddress(configuredServerBase);
        string pathAndQuery = origUri.PathAndQuery ?? "/";
        if (!pathAndQuery.StartsWith("/", StringComparison.Ordinal))
            pathAndQuery = "/" + pathAndQuery;

        rewrittenUrl = targetBase + pathAndQuery;
        return true;
    }

    /// <summary>
    /// 将玩家名编码为双请求头值（ASCII 安全 X-Username + URL 编码 X-Bazaar-Username-Utf8）。
    /// </summary>
    public static bool TryEncodeHeaderUsername(string rawName, out string asciiSafeHeader, out string utf8EncodedHeader)
    {
        asciiSafeHeader = string.Empty;
        utf8EncodedHeader = string.Empty;
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        string clean = rawName.Trim();
        string encoded = Uri.EscapeDataString(clean);
        bool pureAscii = true;
        for (int i = 0; i < clean.Length; i++)
        {
            if (clean[i] > 0x7F || char.IsControl(clean[i]))
            {
                pureAscii = false;
                break;
            }
        }

        asciiSafeHeader = pureAscii ? clean : encoded;
        utf8EncodedHeader = encoded;
        return true;
    }
}

/// <summary>
/// S21 PTR (v1.0.13631+) 新版 Bazaar.Sdk V2 桥接器与跨版本条件补丁工具：
/// 1. 仅在客户端包含 Bazaar.Sdk 程序集时激活：
///    - 劫持 Bazaar.ServerAddresses.For，将全部 SDK 请求及 Config.TournamentURL 无条件重定向至自建服（支持任意 http:// 远程/本地地址）；
///    - Postfix 增强 Bazaar.UnityWebRequestTransport.Build，注入 X-Bazaar-Sdk / X-Username / X-Bazaar-Username-Utf8 头并做官方域 URL 兜底改写；
///    - Postfix 挂接 AccountSessionCoordinator.SyncProfileCache，将 PTR 登录后的 AccessToken / Username 同步给 NameAuth 与 Mod/词典同步链路；
/// 2. 在旧版正式服 (v1.0.13269) 上零侵入静默跳过，同时提供安全的跨版本条件反射与补丁分派接口（100% 经由 SafeHarmonyPatcher 预检与记账）。
/// </summary>
internal static class BazaarSdkV2Bridge
{
    private const BindingFlags AnyDeclaredOrHierarchy =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private static readonly object _sync = new();
    private static bool _applied;
    private static int _sdkV2ProbeState; // 0 = unknown, 1 = present, -1 = absent

    private static WeakReference _lastCoordinatorRef;
    private static PropertyInfo _coordAccessTokenProp;
    private static PropertyInfo _coordPlayerProp;
    private static PropertyInfo _coordAccountIdProp;
    private static PropertyInfo _playerSignedInProp;
    private static PropertyInfo _playerUsernameProp;
    private static PropertyInfo _playerCurrentRunProp;
    private static PropertyInfo _runVictoriesProp;
    private static PropertyInfo _runDefeatsProp;
    private static PropertyInfo _runModeProp;

    private static PropertyInfo _uwrUrlProp;
    private static MethodInfo _uwrSetHeaderMethod;

    private static volatile string _lastSyncedToken;
    private static volatile string _lastSyncedUsername;

    /// <summary>探测当前运行的游戏客户端是否包含 S21 PTR 新版 Bazaar.Sdk。</summary>
    internal static bool IsSdkV2Present
    {
        get
        {
            int state = _sdkV2ProbeState;
            if (state != 0) return state > 0;
            bool found = GameInspector.FindTypeSafe("Bazaar.ServerAddresses") != null
                || GameInspector.FindTypeSafe("TheBazaar.Auth.AccountSessionCoordinator") != null;
            _sdkV2ProbeState = found ? 1 : -1;
            return found;
        }
    }

    internal static void ResetAppliedFlag()
    {
        lock (_sync)
        {
            _applied = false;
            _lastCoordinatorRef = null;
            _lastSyncedToken = null;
            _lastSyncedUsername = null;
        }
    }

    internal static void Apply(SafeHarmonyPatcher patcher)
    {
        if (patcher == null) return;
        lock (_sync)
        {
            if (_applied) return;
            _applied = true;
        }

        if (!IsSdkV2Present)
        {
            return;
        }

        int patched = 0;

        // 1. 重定向 Bazaar.ServerAddresses.For(ServerEnvironment, string) -> 自建服基址（绕过非 loopback HTTPS 限制）
        if (PatchConditionalMethod(
                patcher,
                "Bazaar.ServerAddresses",
                "For",
                parameterTypes: null,
                prefix: AccessTools.Method(typeof(BazaarSdkV2Bridge), nameof(ServerAddressesForPrefix)),
                postfix: null,
                finalizer: null,
                prefixPriority: Priority.First,
                postfixPriority: Priority.Normal,
                label: "SdkV2.ServerAddresses.For"))
        {
            patched++;
        }

        // 2. 拦截 UnityWebRequestTransport.Build(HttpRequest)：注入自建服身份头 + 官方域名安全改写
        var uwrType = GameInspector.FindTypeSafe("UnityEngine.Networking.UnityWebRequest");
        if (uwrType != null)
        {
            _uwrUrlProp = uwrType.GetProperty("url", BindingFlags.Public | BindingFlags.Instance);
            _uwrSetHeaderMethod = uwrType.GetMethod(
                "SetRequestHeader",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { typeof(string), typeof(string) },
                null);
        }

        if (PatchConditionalMethod(
                patcher,
                "Bazaar.UnityWebRequestTransport",
                "Build",
                parameterTypes: null,
                prefix: null,
                postfix: AccessTools.Method(typeof(BazaarSdkV2Bridge), nameof(UnityWebRequestTransportBuildPostfix)),
                finalizer: null,
                prefixPriority: Priority.Normal,
                postfixPriority: Priority.First,
                label: "SdkV2.UnityWebRequestTransport.Build"))
        {
            patched++;
        }

        // 3. 同步 PTR AccountSessionCoordinator 登录态给 NameAuth / Mod 同步 / 自定义玩法
        if (PatchConditionalMethod(
                patcher,
                "TheBazaar.Auth.AccountSessionCoordinator",
                "SyncProfileCache",
                parameterTypes: Type.EmptyTypes,
                prefix: null,
                postfix: AccessTools.Method(typeof(BazaarSdkV2Bridge), nameof(AccountSessionSyncProfileCachePostfix)),
                finalizer: null,
                prefixPriority: Priority.Normal,
                postfixPriority: Priority.Normal,
                label: "SdkV2.AccountSessionCoordinator.SyncProfileCache"))
        {
            patched++;
        }

        BazaarLauncherPlugin.Log?.LogInfo(
            $"[BazaarSdkV2Bridge] 检测到 S21 PTR Bazaar.Sdk V2，已安装 {patched} 个协议重定向与登录桥接补丁 -> {BazaarSdkV2UrlCore.ResolveSdkServerAddress(BazaarLauncherPlugin.ServerBase?.Value)}");
    }

    // ── 跨版本条件补丁与反射工具（统一经由 SafeHarmonyPatcher 安装与记账）────────────────

    /// <summary>仅在目标类型与方法真实存在时经由 SafeHarmonyPatcher 安装补丁（用于跨大版本独有符号：旧版兼容降级或 PTR V2 新类）。</summary>
    internal static bool PatchConditionalMethod(
        SafeHarmonyPatcher patcher,
        string typeName,
        string methodName,
        Type[] parameterTypes = null,
        MethodInfo prefix = null,
        MethodInfo postfix = null,
        MethodInfo finalizer = null,
        int prefixPriority = Priority.Normal,
        int postfixPriority = Priority.Normal,
        string label = null)
    {
        if (patcher == null || string.IsNullOrWhiteSpace(typeName) || string.IsNullOrWhiteSpace(methodName))
            return false;

        Type targetType = GameInspector.FindTypeSafe(typeName);
        if (targetType == null)
            return false;

        return PatchConditionalMethod(
            patcher,
            targetType,
            methodName,
            parameterTypes,
            prefix,
            postfix,
            finalizer,
            prefixPriority,
            postfixPriority,
            label ?? $"{typeName}.{methodName}");
    }

    internal static bool PatchConditionalMethod(
        SafeHarmonyPatcher patcher,
        Type targetType,
        string methodName,
        Type[] parameterTypes = null,
        MethodInfo prefix = null,
        MethodInfo postfix = null,
        MethodInfo finalizer = null,
        int prefixPriority = Priority.Normal,
        int postfixPriority = Priority.Normal,
        string label = null)
    {
        if (patcher == null || targetType == null || string.IsNullOrWhiteSpace(methodName))
            return false;

        MethodBase method = FindMethodInHierarchySafe(targetType, methodName, parameterTypes);
        if (method == null || method.IsAbstract)
            return false;

        return PatchConditionalMethodBase(
            patcher,
            method,
            prefix,
            postfix,
            finalizer,
            prefixPriority,
            postfixPriority,
            label ?? $"{targetType.FullName}.{methodName}");
    }

    internal static bool PatchConditionalMethodBase(
        SafeHarmonyPatcher patcher,
        MethodBase targetMethod,
        MethodInfo prefix = null,
        MethodInfo postfix = null,
        MethodInfo finalizer = null,
        int prefixPriority = Priority.Normal,
        int postfixPriority = Priority.Normal,
        string label = null)
    {
        if (patcher == null || targetMethod == null || targetMethod.IsAbstract)
            return false;

        return patcher.TryPatchMethod(
            targetMethod,
            prefix: prefix,
            postfix: postfix,
            finalizer: finalizer,
            prefixPriority: prefixPriority,
            postfixPriority: postfixPriority,
            optional: true,
            label: label);
    }

    internal static bool PatchConditionalPropertyGetter(
        SafeHarmonyPatcher patcher,
        string typeName,
        string propertyName,
        MethodInfo prefix = null,
        MethodInfo postfix = null,
        string label = null)
    {
        if (patcher == null || string.IsNullOrWhiteSpace(typeName) || string.IsNullOrWhiteSpace(propertyName))
            return false;

        Type targetType = GameInspector.FindTypeSafe(typeName);
        if (targetType == null)
            return false;

        PropertyInfo prop = FindPropertyInHierarchySafe(targetType, propertyName);
        MethodInfo getter = prop?.GetGetMethod(nonPublic: true);
        if (getter == null || getter.IsAbstract)
            return false;

        return PatchConditionalMethodBase(
            patcher,
            getter,
            prefix: prefix,
            postfix: postfix,
            label: label ?? $"{typeName}.get_{propertyName}");
    }

    /// <summary>安全查找仅存在于特定游戏版本的反射字段（避免缺失字段触发异常）。</summary>
    internal static FieldInfo FindConditionalField(Type targetType, string fieldName, BindingFlags flags = AnyDeclaredOrHierarchy)
    {
        if (targetType == null || string.IsNullOrWhiteSpace(fieldName))
            return null;

        Type cur = targetType;
        while (cur != null && cur != typeof(object))
        {
            FieldInfo fi = cur.GetField(fieldName, flags | BindingFlags.DeclaredOnly);
            if (fi != null) return fi;
            cur = cur.BaseType;
        }
        return null;
    }

    private static MethodInfo FindMethodInHierarchySafe(Type targetType, string methodName, Type[] parameterTypes)
    {
        Type cur = targetType;
        while (cur != null && cur != typeof(object))
        {
            foreach (var m in cur.GetMethods(AnyDeclaredOrHierarchy | BindingFlags.DeclaredOnly))
            {
                if (m.Name != methodName || m.IsGenericMethodDefinition) continue;
                if (parameterTypes != null)
                {
                    var ps = m.GetParameters();
                    if (ps.Length != parameterTypes.Length) continue;
                    bool ok = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (ps[i].ParameterType != parameterTypes[i])
                        {
                            ok = false;
                            break;
                        }
                    }
                    if (!ok) continue;
                }
                return m;
            }
            cur = cur.BaseType;
        }
        return null;
    }

    private static PropertyInfo FindPropertyInHierarchySafe(Type targetType, string propertyName)
    {
        Type cur = targetType;
        while (cur != null && cur != typeof(object))
        {
            PropertyInfo prop = cur.GetProperty(propertyName, AnyDeclaredOrHierarchy | BindingFlags.DeclaredOnly);
            if (prop != null) return prop;
            cur = cur.BaseType;
        }
        return null;
    }

    // ── 读取当前 PTR AccountSessionCoordinator 会话信息（供 NameAuth 双向兼容）──────────────

    internal static bool TryReadCurrentSession(out string accessToken, out string username, out string numericAccountId)
    {
        accessToken = null;
        username = null;
        numericAccountId = null;

        if (!IsSdkV2Present) return false;

        try
        {
            object coordinator = _lastCoordinatorRef?.Target;
            if (coordinator == null)
            {
                coordinator = TryResolveCoordinatorFromServices();
                if (coordinator != null)
                {
                    _lastCoordinatorRef = new WeakReference(coordinator);
                }
            }
            if (coordinator == null) return false;

            EnsureCoordinatorMemberCache(coordinator.GetType());

            accessToken = _coordAccessTokenProp?.GetValue(coordinator) as string;
            object accIdObj = _coordAccountIdProp?.GetValue(coordinator);
            if (accIdObj != null)
                numericAccountId = accIdObj.ToString();

            object player = _coordPlayerProp?.GetValue(coordinator);
            if (player != null)
            {
                bool signedIn = _playerSignedInProp?.GetValue(player) is bool b && b;
                if (signedIn)
                {
                    username = _playerUsernameProp?.GetValue(player) as string;
                }
            }

            return !string.IsNullOrWhiteSpace(accessToken) || !string.IsNullOrWhiteSpace(username);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 21.1 读取 <c>AccountSessionCoordinator.Player.CurrentRun</c> 的权威续局胜负与模式，
    /// 防止空 <c>ClientCache.RunConfig</c> 把主菜单续局胜负覆写成 <c>0-0</c> 或隐藏续局条。
    /// </summary>
    internal static bool TryReadCurrentRunSummary(out int victories, out int defeats, out string modeName)
    {
        victories = 0;
        defeats = 0;
        modeName = string.Empty;

        if (!IsSdkV2Present) return false;

        try
        {
            object coordinator = _lastCoordinatorRef?.Target;
            if (coordinator == null)
            {
                coordinator = TryResolveCoordinatorFromServices();
                if (coordinator != null)
                {
                    _lastCoordinatorRef = new WeakReference(coordinator);
                }
            }
            if (coordinator == null) return false;

            EnsureCoordinatorMemberCache(coordinator.GetType());
            object player = _coordPlayerProp?.GetValue(coordinator);
            if (player == null) return false;

            object currentRun = _playerCurrentRunProp?.GetValue(player);
            if (currentRun == null) return false;

            var runType = currentRun.GetType();
            const BindingFlags inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _runVictoriesProp ??= runType.GetProperty("Victories", inst);
            _runDefeatsProp ??= runType.GetProperty("Defeats", inst);
            _runModeProp ??= runType.GetProperty("Mode", inst);

            object vicObj = _runVictoriesProp?.GetValue(currentRun);
            object defObj = _runDefeatsProp?.GetValue(currentRun);
            object modeObj = _runModeProp?.GetValue(currentRun);

            victories = vicObj != null ? Math.Max(0, Convert.ToInt32(vicObj)) : 0;
            defeats = defObj != null ? Math.Max(0, Convert.ToInt32(defObj)) : 0;
            modeName = modeObj?.ToString() ?? string.Empty;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static object TryResolveCoordinatorFromServices()
    {
        try
        {
            Type servicesType = GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services");
            Type coordType = GameInspector.FindTypeSafe("TheBazaar.Auth.AccountSessionCoordinator");
            if (servicesType == null || coordType == null) return null;

            foreach (var m in servicesType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (m.Name != "TryGet" || !m.IsGenericMethodDefinition) continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].IsOut)
                {
                    var closed = m.MakeGenericMethod(coordType);
                    object[] args = new object[1];
                    object ret = closed.Invoke(null, args);
                    return args[0] ?? ret;
                }
            }
        }
        catch { }
        return null;
    }

    private static void EnsureCoordinatorMemberCache(Type coordType)
    {
        if (coordType == null || _coordAccessTokenProp != null) return;
        const BindingFlags inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        _coordAccessTokenProp = coordType.GetProperty("AccessToken", inst);
        _coordPlayerProp = coordType.GetProperty("Player", inst);
        _coordAccountIdProp = coordType.GetProperty("AccountId", inst);
        Type playerType = _coordPlayerProp?.PropertyType;
        if (playerType != null)
        {
            _playerSignedInProp = playerType.GetProperty("SignedIn", inst);
            _playerUsernameProp = playerType.GetProperty("Username", inst);
            _playerCurrentRunProp = playerType.GetProperty("CurrentRun", inst);
        }
    }

    // ── Harmony 补丁回调 ──────────────────────────────────────────────────────────────────

    private static bool ServerAddressesForPrefix(ref string __result)
    {
        try
        {
            __result = BazaarSdkV2UrlCore.ResolveSdkServerAddress(BazaarLauncherPlugin.ServerBase?.Value);
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[BazaarSdkV2Bridge] ServerAddressesForPrefix 异常: " + ex.Message);
            return true;
        }
    }

    private static void UnityWebRequestTransportBuildPostfix(object __result)
    {
        if (__result == null) return;
        try
        {
            if (_uwrUrlProp != null && _uwrUrlProp.CanRead && _uwrUrlProp.CanWrite)
            {
                string currentUrl = _uwrUrlProp.GetValue(__result) as string;
                if (BazaarSdkV2UrlCore.TryRewritePlayTheBazaarUrl(
                        currentUrl,
                        BazaarLauncherPlugin.ServerBase?.Value,
                        out string rewritten))
                {
                    _uwrUrlProp.SetValue(__result, rewritten);
                }
            }

            if (_uwrSetHeaderMethod != null)
            {
                _uwrSetHeaderMethod.Invoke(__result, new object[] { "X-Bazaar-Sdk", "v2" });
                string playerName = PlayerIdentity.ResolveName();
                if (BazaarSdkV2UrlCore.TryEncodeHeaderUsername(playerName, out string asciiHeader, out string utf8Header))
                {
                    _uwrSetHeaderMethod.Invoke(__result, new object[] { "X-Username", asciiHeader });
                    _uwrSetHeaderMethod.Invoke(__result, new object[] { NameAuth.UsernameUtf8Header, utf8Header });
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarSdkV2Bridge.TransportBuild", ex);
        }
    }

    private static void AccountSessionSyncProfileCachePostfix(object __instance)
    {
        if (__instance == null) return;
        try
        {
            _lastCoordinatorRef = new WeakReference(__instance);
            EnsureCoordinatorMemberCache(__instance.GetType());

            object player = _coordPlayerProp?.GetValue(__instance);
            bool signedIn = player != null && _playerSignedInProp?.GetValue(player) is bool b && b;
            if (!signedIn) return;

            string token = _coordAccessTokenProp?.GetValue(__instance) as string;
            string username = _playerUsernameProp?.GetValue(player) as string;
            if (string.IsNullOrWhiteSpace(token)) return;

            if (string.Equals(token, _lastSyncedToken, StringComparison.Ordinal)
                && string.Equals(username, _lastSyncedUsername, StringComparison.Ordinal))
            {
                return;
            }

            _lastSyncedToken = token;
            _lastSyncedUsername = username;
            NameAuth.SyncFromSdkV2(token, username);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("BazaarSdkV2Bridge.SyncProfileCache", ex);
        }
    }
}
