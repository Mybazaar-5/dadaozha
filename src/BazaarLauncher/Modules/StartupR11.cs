using HarmonyLib;
using System;
using System.Threading.Tasks;
using UnityEngine;

namespace BazaarLauncher;

/// <summary>
/// R11 开场跳过：仅识别 Trailer_1080，一次性消费 pending 并复用原生 HandleSkipped 清理路径。
/// 游戏已处理、准备失败或 API 签名变化时自动回退原生播放，不跳过对战/回放/结算。
/// </summary>
public static class StartupR11
{
    // Unity 主线程调用：null => owner instance => consumed marker (typeof(StartupR11))
    private static object pending;

    public static void Install()
    {
        try
        {
            var type = AccessTools.TypeByName("TheBazaar.TrailerComponent");
            var start = AccessTools.Method(type, "StartRunVideo", new[] { typeof(string) });
            var ready = AccessTools.Method(type, "OnVideoPlayerPrepared");
            var cleanup = AccessTools.Method(type, "HandleVideoPlayerCleanup");
            var field = AccessTools.Field(type, "_skipController");
            if (start?.ReturnType != typeof(Task)
                || ready == null
                || cleanup == null
                || field == null
                || AccessTools.Method(field.FieldType, "HandleSkipped", Type.EmptyTypes) == null)
            {
                throw new MissingMethodException("Unsupported trailer API");
            }

            var patch = new Harmony("ddz.179.intro11");
            patch.Patch(cleanup, postfix: new HarmonyMethod(typeof(StartupR11), nameof(Cleaned)));
            patch.Patch(ready, postfix: new HarmonyMethod(typeof(StartupR11), nameof(Ready)));
            patch.Patch(
                start,
                prefix: new HarmonyMethod(typeof(StartupR11), nameof(Arm)),
                postfix: new HarmonyMethod(typeof(StartupR11), nameof(CheckImmediate)));
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Intro11] " + ex);
        }
    }

    public static void Arm(object __instance, string __0)
    {
        if (pending == null && __0 == "Trailer_1080")
        {
            pending = __instance;
            Debug.Log("[Intro11] armed Trailer_1080");
        }
        else if (ReferenceEquals(pending, __instance))
        {
            pending = typeof(StartupR11);
        }
    }

    public static void CheckImmediate(object __instance, Task __result)
    {
        if (ReferenceEquals(pending, __instance) && (__result == null || __result.IsCompleted))
        {
            pending = typeof(StartupR11);
            Debug.Log("[Intro11] already completed by game");
        }
    }

    public static void Ready(object __instance, object ____skipController)
    {
        if (!ReferenceEquals(pending, __instance)) return;
        pending = typeof(StartupR11);
        try
        {
            AccessTools.Method(____skipController.GetType(), "HandleSkipped", Type.EmptyTypes)
                .Invoke(____skipController, null);
            Debug.Log("[Intro11] native HandleSkipped");
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Intro11] original playback retained " + ex);
        }
    }

    public static void Cleaned(object __instance, object ____skipController)
    {
        if (ReferenceEquals(pending, __instance)) pending = typeof(StartupR11);
        try
        {
            var c = ____skipController;
            var canvas = AccessTools.Field(c.GetType(), "_canvas").GetValue(c) as Behaviour;
            var ray = AccessTools.Field(c.GetType(), "_raycaster").GetValue(c) as Behaviour;
            Debug.Log("[Intro11] native cleanup canvas=" + canvas?.enabled + " raycaster=" + ray?.enabled);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Intro11] cleanup probe " + ex.Message);
        }
    }
}
