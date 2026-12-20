using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BazaarLauncher.Core;
using BazaarLauncher.Modules;
using HarmonyLib;

namespace BazaarLauncher;

/// <summary>
/// D4-P2-7：零 Unity 依赖的值类型回退实例化内核（防止 Harmony Prefix 返回 null 给值类型返回槽触发拆箱 NRE）。
/// 先尝试 Activator.CreateInstance，若失败再退回 FormatterServices.GetUninitializedObject。
/// </summary>
public static class NoSteamTicketFallbackCore
{
    public static bool TryCreateFallbackValue(Type targetType, out object value)
    {
        value = null;
        if (targetType == null) return false;
        if (!targetType.IsValueType)
            return true;

        try
        {
            value = Activator.CreateInstance(targetType);
            if (value != null) return true;
        }
        catch { }

        try
        {
            value = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(targetType);
            return value != null;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 摘掉 Steam 依赖（支持旧版正式服 v1.0.13269 与 S21 PTR v1.0.13631+ 双版本自适应）：
/// - 根治 S21 PTR「Failed to connect with Steam」：同时旁路 SteamModule.Initialize、SteamModule.InitializePlatform、
///   SteamModule+SteamAuthentication.AuthenticateAsync / ReleaseTicket；
/// - 保留值类型 CSteamID / SteamTicket 拆箱 NRE 防御；
/// - 旧版 SteamDLCService.IsInstalled 走跨版本条件补丁，在 PTR 上 0 死补丁。
/// </summary>
internal static class NoSteam
{
    private static bool _applied;
    private static Type _cachedCSteamIdType;
    private static object _cachedDefaultCSteamId;
    private static Type _cachedSteamTicketType;

    internal static void ResetAppliedFlag()
    {
        _applied = false;
        BazaarSdkV2Bridge.ResetAppliedFlag();
    }

    internal static void Apply(SafeHarmonyPatcher patcher)
    {
        if (_applied || patcher == null) return;
        _applied = true;

        var steamModule = AccessTools.TypeByName("TheBazaar.Steam.SteamModule");
        if (steamModule == null)
        {
            BazaarLauncherPlugin.Log?.LogError("NoSteam: 未找到 TheBazaar.Steam.SteamModule，无法绕过 Steam");
            return;
        }

        _cachedSteamTicketType = AccessTools.TypeByName("TheBazaar.Steam.SteamModule+SteamTicket");
        _cachedCSteamIdType = AccessTools.TypeByName("Steamworks.CSteamID");
        if (_cachedCSteamIdType != null && _cachedCSteamIdType.IsValueType)
        {
            try
            {
                _cachedDefaultCSteamId = Activator.CreateInstance(_cachedCSteamIdType, new object[] { PlayerIdentity.StableSteamId() })
                    ?? Activator.CreateInstance(_cachedCSteamIdType);
            }
            catch
            {
                try { _cachedDefaultCSteamId = Activator.CreateInstance(_cachedCSteamIdType); } catch { }
            }
        }

        // 双版本共通 SteamModule 补丁
        patcher.TryPatch(steamModule, "Initialize", prefix: AccessTools.Method(typeof(NoSteam), nameof(SkipInitialize)));
        patcher.TryPatch(steamModule, "RegisterWithUpdater", prefix: AccessTools.Method(typeof(NoSteam), nameof(NoOpTask)));
        patcher.TryPatch(steamModule, "Shutdown", prefix: AccessTools.Method(typeof(NoSteam), nameof(SkipShutdown)));
        patcher.TryPatch(steamModule, "Tick", prefix: AccessTools.Method(typeof(NoSteam), nameof(NoOpVoid)));
        patcher.TryPatch(steamModule, "GetSteamTicket", prefix: AccessTools.Method(typeof(NoSteam), nameof(FakeTicket)));

        // S21 PTR 新增 SteamModule.InitializePlatform（AppLoader 调 InitializeSteam -> InitializePlatform，不拦截会弹 Failed to connect with Steam）
        BazaarSdkV2Bridge.PatchConditionalMethod(
            patcher,
            steamModule,
            "InitializePlatform",
            Type.EmptyTypes,
            prefix: AccessTools.Method(typeof(NoSteam), nameof(SkipInitializePlatform)),
            label: "NoSteam.SteamModule.InitializePlatform");

        // S21 PTR 新增 SteamModule+SteamAuthentication.AuthenticateAsync / ReleaseTicket
        // 注意：SteamModule.WithTicket<T> 为泛型方法，通过拦截其内部调用的非泛型 SteamAuthentication.AuthenticateAsync + ReleaseTicket
        // 即可让 WithTicket<T> 100% 原生顺畅向 BazaarSdk.SignInWithSteam / SignUpWithSteam 投递伪票据且零崩溃。
        BazaarSdkV2Bridge.PatchConditionalMethod(
            patcher,
            "TheBazaar.Steam.SteamModule+SteamAuthentication",
            "AuthenticateAsync",
            new[] { typeof(CancellationToken) },
            prefix: AccessTools.Method(typeof(NoSteam), nameof(FakeSteamAuthenticationPrefix)),
            label: "NoSteam.SteamAuthentication.AuthenticateAsync");

        BazaarSdkV2Bridge.PatchConditionalMethod(
            patcher,
            "TheBazaar.Steam.SteamModule+SteamAuthentication",
            "ReleaseTicket",
            Type.EmptyTypes,
            prefix: AccessTools.Method(typeof(NoSteam), nameof(SafeReleaseTicketPrefix)),
            label: "NoSteam.SteamAuthentication.ReleaseTicket");

        var dlc = AccessTools.TypeByName("TheBazaar.Steam.SteamDLCService");
        if (dlc != null)
        {
            patcher.TryPatch(dlc, "Initialize", prefix: AccessTools.Method(typeof(NoSteam), nameof(NoOpVoid)), optional: true);
            // 旧版正式服存在 SteamDLCService.IsInstalled，S21 PTR 已移除（改为 CheckForUpdates 轮询）
            BazaarSdkV2Bridge.PatchConditionalMethod(
                patcher,
                dlc,
                "IsInstalled",
                parameterTypes: null,
                prefix: AccessTools.Method(typeof(NoSteam), nameof(ReturnTrue)),
                label: "NoSteam.SteamDLCService.IsInstalled");
        }

        PatchSteamStatics(patcher);

        // 幂等挂接 S21 PTR Bazaar.Sdk V2 协议桥接（旧正式服上静默跳过，零冲突无需改动 BazaarLauncherPlugin.cs）
        BazaarSdkV2Bridge.Apply(patcher);
    }

    internal static void Apply(Harmony harmony)
    {
        if (_applied || harmony == null) return;
        Apply(new SafeHarmonyPatcher("nosteam.legacy"));
    }

    private static void PatchSteamStatics(SafeHarmonyPatcher patcher)
    {
        var utils = AccessTools.TypeByName("Steamworks.SteamUtils");
        if (utils != null)
        {
            foreach (var name in new[] { "IsSteamRunningOnSteamDeck", "IsOverlayEnabled", "IsSteamInBigPictureMode" })
            {
                patcher.TryPatch(utils, name, prefix: AccessTools.Method(typeof(NoSteam), nameof(ReturnFalse)), optional: true);
            }
        }

        var apps = AccessTools.TypeByName("Steamworks.SteamApps");
        if (apps != null)
        {
            foreach (var name in new[] { "BIsDlcInstalled", "BIsSubscribedApp" })
            {
                patcher.TryPatch(apps, name, prefix: AccessTools.Method(typeof(NoSteam), nameof(ReturnTrue)), optional: true);
            }
            patcher.TryPatch(apps, "GetDLCCount", prefix: AccessTools.Method(typeof(NoSteam), nameof(ZeroInt)), optional: true);
        }

        var friends = AccessTools.TypeByName("Steamworks.SteamFriends");
        if (friends != null)
        {
            foreach (var name in new[]
            {
                "ActivateGameOverlay",
                "ActivateGameOverlayToStore",
                "ActivateGameOverlayToWebPage",
                "ActivateGameOverlayToUser",
            })
            {
                patcher.TryPatch(friends, name, prefix: AccessTools.Method(typeof(NoSteam), nameof(NoOpVoid)), optional: true);
            }
        }

        var client = AccessTools.TypeByName("Steamworks.SteamClient");
        if (client != null)
        {
            patcher.TryPatch(client, "SetWarningMessageHook", prefix: AccessTools.Method(typeof(NoSteam), nameof(NoOpVoid)), optional: true);
        }

        // 仅在能够确保产出合法值类型 CSteamID 时才挂载 GetSteamID 补丁，杜绝 P1-6 拆箱 NRE
        var steamUser = AccessTools.TypeByName("Steamworks.SteamUser");
        if (steamUser != null && _cachedDefaultCSteamId != null)
        {
            patcher.TryPatch(steamUser, "GetSteamID", Type.EmptyTypes, prefix: AccessTools.Method(typeof(NoSteam), nameof(FakeSteamId)), optional: true);
        }
    }

    private static bool SkipInitializePlatform(object __instance, ref Task __result)
    {
        try
        {
            SetBacking(__instance.GetType(), __instance, "Initialized", true);
            BazaarLauncherPlugin.Log?.LogInfo("NoSteam: 已完成 S21 PTR SteamModule.InitializePlatform 离线旁路初始化");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogError("NoSteam SkipInitializePlatform 失败: " + ex);
        }
        __result = Task.CompletedTask;
        return false;
    }

    private static bool SkipInitialize(object __instance, ref Task __result)
    {
        try
        {
            SetBacking(__instance.GetType(), __instance, "Initialized", true);
            SetBacking(__instance.GetType(), __instance, "IsAuthenticated", true);
            BazaarLauncherPlugin.Log?.LogInfo("NoSteam: 已完成 Steam 离线旁路初始化");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogError("NoSteam SkipInitialize 失败: " + ex);
        }
        __result = Task.CompletedTask;
        return false;
    }

    private static bool FakeSteamAuthenticationPrefix(object __instance, CancellationToken ct, ref Task<bool> __result)
    {
        if (ct.IsCancellationRequested)
        {
            __result = Task.FromCanceled<bool>(ct);
            return false;
        }

        try
        {
            Type t = __instance.GetType();
            string name = PlayerIdentity.ResolveName();
            string ticket = PlayerIdentity.FakeSteamTicket(name);
            SetBacking(t, __instance, "TicketAsString", ticket);
            SetBacking(t, __instance, "IsTicketReady", true);
            if (_cachedDefaultCSteamId != null)
            {
                SetBacking(t, __instance, "ID", _cachedDefaultCSteamId);
            }
            BazaarLauncherPlugin.Log?.LogInfo($"NoSteam: 已签发离线 Steam 伪票据供 Bazaar.Sdk 登录 -> 玩家「{name}」");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogError("NoSteam FakeSteamAuthenticationPrefix 失败: " + ex);
        }

        __result = Task.FromResult(true);
        return false;
    }

    private static bool SafeReleaseTicketPrefix(object __instance)
    {
        try
        {
            Type t = __instance.GetType();
            SetBacking(t, __instance, "TicketAsString", null);
            SetBacking(t, __instance, "IsTicketReady", false);
        }
        catch { }
        return false;
    }

    private static bool NoOpTask(ref Task __result)
    {
        __result = Task.CompletedTask;
        return false;
    }

    private static bool SkipShutdown(object __instance)
    {
        try
        {
            Type t = __instance.GetType();
            SetBacking(t, __instance, "Initialized", false);
            SetBacking(t, __instance, "IsAuthenticated", false);
        }
        catch { }
        return false;
    }

    private static bool FakeTicket(ref object __result)
    {
        try
        {
            string name = PlayerIdentity.ResolveName();
            string ticket = PlayerIdentity.FakeSteamTicket(name);
            _cachedSteamTicketType ??= AccessTools.TypeByName("TheBazaar.Steam.SteamModule+SteamTicket");
            if (_cachedSteamTicketType != null)
            {
                object created = null;
                try { created = Activator.CreateInstance(_cachedSteamTicketType, new object[] { ticket }); }
                catch { }
                // D4-P1-3 & D4-P2-7：防御结构体类型返回 null 引发拆箱 NullReferenceException，经统一回退内核构造零值结构体
                if (created == null && _cachedSteamTicketType.IsValueType)
                {
                    NoSteamTicketFallbackCore.TryCreateFallbackValue(_cachedSteamTicketType, out created);
                }
                __result = created;
            }
            else
            {
                __result = null;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogError("NoSteam FakeTicket 失败: " + ex);
            if (_cachedSteamTicketType != null && _cachedSteamTicketType.IsValueType &&
                NoSteamTicketFallbackCore.TryCreateFallbackValue(_cachedSteamTicketType, out var fallback))
            {
                __result = fallback;
            }
        }
        return false;
    }

    private static bool FakeSteamId(ref object __result)
    {
        try
        {
            if (_cachedCSteamIdType != null)
            {
                object instance = Activator.CreateInstance(_cachedCSteamIdType, new object[] { PlayerIdentity.StableSteamId() });
                if (instance != null)
                {
                    __result = instance;
                    return false;
                }
            }
        }
        catch { }

        // 绝不将 null 写回值类型 __result，回退到预检缓存的合法值类型实例
        __result = _cachedDefaultCSteamId;
        return false;
    }

    private static bool NoOpVoid() => false;
    private static bool ReturnFalse(ref bool __result) { __result = false; return false; }
    private static bool ReturnTrue(ref bool __result) { __result = true; return false; }
    private static bool ZeroInt(ref int __result) { __result = 0; return false; }

    private static void SetBacking(Type t, object instance, string propName, object value)
    {
        var f = AccessTools.Field(t, "<" + propName + ">k__BackingField");
        if (f != null) { f.SetValue(instance, value); return; }
        var p = AccessTools.Property(t, propName);
        if (p != null && p.CanWrite) p.SetValue(instance, value);
    }
}
