using System;
using System.Runtime.InteropServices;
using BazaarLauncher.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BazaarLauncher;

/// <summary>
/// 增强型 GPU 分场景稳帧、硬件刷新率帧步调对齐、前台 1ms 高精度系统时钟与后台失焦降频守护（修复 P1-8，协同 PerfOptimizerModule A-1）：
///   1. 唯一持有进程级 WinMM timeBeginPeriod(1) / timeEndPeriod(1)：前台常驻 1ms 时钟粒度根除 Windows 默认 15.6ms 帧眠过冲，
///      切后台失焦或卸载/进程退出时成对释放，杜绝系统时钟句柄泄漏；
///   2. 支持 AlignFramePacingToDisplay 自动对齐显示器实际刷新率与硬件 VSync（根治 60Hz 屏幕配 90 FPS 等非整数倍引发的 3:2 Pulldown 抖动）；
///   3. 失焦降频（默认 20 FPS）前记录原始 QualitySettings.vSyncCount，回前台时完整还原；
///   4. 卸载或停用时完整销毁宿主 GameObject 并注销事件，零残留。
/// </summary>
internal sealed class FrameRateGuard : MonoBehaviour
{
    private static FrameRateGuard _instance;
    private static bool _applied;

    private static int _lastObservedUnityTargetFps = -1;
    private static int _savedVSyncBeforeBg = -1;
    private static bool _hasCapturedInitialFps;
    private static bool _wasBackgroundCapped;

    // 进程级唯一 1ms 高精度系统时钟所有权（Windows winmm.dll）
    private static readonly object _timerSync = new();
    private static bool _highResTimerActive;
    private static bool _processExitHooked;

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint WinMmTimeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint WinMmTimeEndPeriod(uint uMilliseconds);

    internal static bool IsBackgroundCapped => _wasBackgroundCapped;

    internal static void ResetAppliedFlag() => _applied = false;

    /// <summary>
    /// 统一管理进程级 1ms 高精度系统时钟，供 FrameRateGuard 前台/后台切换与 CombatPatch 协作调用。
    /// </summary>
    internal static void EnsureForegroundHighResTimer(bool enable)
    {
        try
        {
            lock (_timerSync)
            {
                if (enable)
                {
                    if (_highResTimerActive) return;
                    if (WinMmTimeBeginPeriod(1) == 0)
                    {
                        _highResTimerActive = true;
                        if (!_processExitHooked)
                        {
                            _processExitHooked = true;
                            AppDomain.CurrentDomain.ProcessExit += OnProcessExitReleaseTimer;
                        }
                    }
                }
                else
                {
                    if (!_highResTimerActive) return;
                    _highResTimerActive = false;
                    WinMmTimeEndPeriod(1);
                }
            }
        }
        catch { }
    }

    private static void OnProcessExitReleaseTimer(object sender, EventArgs e)
    {
        EnsureForegroundHighResTimer(false);
    }

    private static double GetDisplayRefreshRateHz()
    {
        try
        {
            double hz = Screen.currentResolution.refreshRateRatio.value;
            if (!double.IsNaN(hz) && !double.IsInfinity(hz) && hz >= 24.0 && hz <= 500.0)
            {
                return hz;
            }
        }
        catch { }
        return 60.0;
    }

    internal static void EnsureInstalled(SafeHarmonyPatcher patcher)
    {
        if (!_applied && patcher != null)
        {
            _applied = true;
            var postfix = AccessTools.Method(typeof(FrameRateGuard), nameof(AfterNativeFrameRateAppliedPostfix));
            patcher.TryPatch("PlayerPreferences", "Apply", postfix: postfix, optional: true, label: "PlayerPreferences.Apply");
            patcher.TryPatch(
                "TheBazaar.QualityFramework.PerformanceFrameCappingScaler",
                "SetFrameRate",
                new[] { typeof(bool) },
                postfix: postfix,
                optional: true,
                label: "PerformanceFrameCappingScaler.SetFrameRate");
        }

        InstallBehaviour();
    }

    internal static void EnsureInstalled(Harmony harmony)
    {
        if (!_applied && harmony != null)
        {
            EnsureInstalled(new SafeHarmonyPatcher("framerate.legacy"));
            return;
        }
        InstallBehaviour();
    }

    internal static void Shutdown()
    {
        EnsureForegroundHighResTimer(false);

        if (_wasBackgroundCapped && _savedVSyncBeforeBg >= 0)
        {
            try { QualitySettings.vSyncCount = _savedVSyncBeforeBg; } catch { }
        }
        _wasBackgroundCapped = false;
        _savedVSyncBeforeBg = -1;

        if (_instance != null)
        {
            var go = _instance.gameObject;
            _instance = null;
            if (go != null) Destroy(go);
        }
    }

    private static void InstallBehaviour()
    {
        if (!_hasCapturedInitialFps)
        {
            _hasCapturedInitialFps = true;
            _lastObservedUnityTargetFps = Application.targetFrameRate;
        }

        if (_instance == null)
        {
            var go = new GameObject("BazaarFrameRateGuard");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<FrameRateGuard>();
        }

        EnforceNow();
    }

    internal static void SetMaxForegroundFps(int fps)
    {
        if (BazaarLauncherPlugin.MaxForegroundFps != null)
        {
            BazaarLauncherPlugin.MaxForegroundFps.Value = fps <= 0 ? 0 : Math.Clamp(fps, 30, 240);
        }
        EnforceNow(focusOverride: null, forceApplyForeground: true);
    }

    internal static int GetConfiguredMaxForegroundFps()
        => BazaarLauncherPlugin.MaxForegroundFps?.Value ?? 0;

    private void Awake()
    {
        _instance = this;
        Application.focusChanged += OnFocusChanged;
        SceneManager.activeSceneChanged += OnSceneChanged;
        EnforceNow();
    }

    private void OnDestroy()
    {
        Application.focusChanged -= OnFocusChanged;
        SceneManager.activeSceneChanged -= OnSceneChanged;
        if (_instance == this)
        {
            _instance = null;
            EnsureForegroundHighResTimer(false);
        }
    }

    private void OnFocusChanged(bool hasFocus) => EnforceNow(focusOverride: hasFocus);

    private void OnSceneChanged(Scene prev, Scene next) => EnforceNow(focusOverride: null, forceApplyForeground: true);

    private static void AfterNativeFrameRateAppliedPostfix()
    {
        try
        {
            _hasCapturedInitialFps = true;
            _lastObservedUnityTargetFps = Application.targetFrameRate;
            EnforceNow();
        }
        catch { }
    }

    internal static void EnforceNow(bool? focusOverride = null, bool forceApplyForeground = false)
    {
        try
        {
            bool focused = focusOverride ?? Application.isFocused;
            int bgFps = BazaarLauncherPlugin.BackgroundFps?.Value ?? 20;
            int fgMax = BazaarLauncherPlugin.MaxForegroundFps?.Value ?? 0;
            int menuFps = BazaarLauncherPlugin.MenuFpsLimit?.Value ?? 60;
            bool alignToDisplay = BazaarLauncherPlugin.AlignFramePacingToDisplay?.Value ?? true;

            if (!focused && bgFps > 0)
            {
                EnsureForegroundHighResTimer(false);
                int targetBg = Math.Clamp(bgFps, 10, 60);
                if (!_wasBackgroundCapped)
                {
                    _savedVSyncBeforeBg = QualitySettings.vSyncCount;
                }
                if (QualitySettings.vSyncCount != 0)
                {
                    QualitySettings.vSyncCount = 0;
                }
                _wasBackgroundCapped = true;
                if (Application.targetFrameRate != targetBg)
                {
                    Application.targetFrameRate = targetBg;
                }
                return;
            }

            // 仅在前台聚焦期间持有 1ms 系统时钟精度；即便关闭后台限帧（bgFps <= 0），失焦时仍释放 1ms 时钟避免空耗
            EnsureForegroundHighResTimer(focused);

            bool returningFromBg = _wasBackgroundCapped;
            _wasBackgroundCapped = false;

            // P1-8 修复：切回前台时精确恢复失焦前保存的 vSyncCount，杜绝垂直同步永久丢失
            if (returningFromBg && _savedVSyncBeforeBg >= 0)
            {
                QualitySettings.vSyncCount = _savedVSyncBeforeBg;
                _savedVSyncBeforeBg = -1;
            }

            // 分场景稳帧：在主大厅时允许单独限制较省电的帧率（不超过前台总上限）
            int effectiveFg = fgMax;
            string sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            if (GameInspector.IsMainMenuSceneName(sceneName) && menuFps > 0)
            {
                effectiveFg = fgMax > 0 ? Math.Min(fgMax, menuFps) : menuFps;
            }

            if (alignToDisplay)
            {
                ApplyAlignedForegroundFramePacing(effectiveFg, returningFromBg, forceApplyForeground);
                return;
            }

            if (effectiveFg > 0)
            {
                int clampedFg = Math.Clamp(effectiveFg, 30, 240);
                if (returningFromBg
                    || forceApplyForeground
                    || Application.targetFrameRate <= 0
                    || Application.targetFrameRate > clampedFg)
                {
                    if (Application.targetFrameRate != clampedFg)
                    {
                        Application.targetFrameRate = clampedFg;
                    }
                }
            }
            else if (returningFromBg || forceApplyForeground)
            {
                Application.targetFrameRate = _lastObservedUnityTargetFps;
            }
        }
        catch { }
    }

    private static void ApplyAlignedForegroundFramePacing(int effectiveFg, bool returningFromBg, bool forceApplyForeground)
    {
        double refreshHz = GetDisplayRefreshRateHz();
        bool is60HzPanel = refreshHz >= 55.0 && refreshHz <= 65.0;

        // 情况 1：自动模式（0）、接近显示器原生刷新率（±3Hz）、或 60Hz 屏下的非整数倍锁帧（如 90 FPS 导致 3:2 抖动）
        // 统一启用硬件 VSync=1 + targetFrameRate=-1，避免软件节拍器与 DWM/VSync 互相打架
        bool shouldUseHardwareVSync1 =
            effectiveFg <= 0
            || Math.Abs(effectiveFg - refreshHz) <= 3.0
            || (is60HzPanel && effectiveFg > 63 && effectiveFg < 115);

        if (shouldUseHardwareVSync1)
        {
            if (QualitySettings.vSyncCount != 1)
            {
                QualitySettings.vSyncCount = 1;
            }
            if (Application.targetFrameRate != -1)
            {
                Application.targetFrameRate = -1;
            }
            return;
        }

        // 情况 2：高刷屏（如 120Hz/144Hz）恰好请求半刷率（如 60/72 FPS），使用硬件 VSync=2 保持完美偶分频帧步调
        if (refreshHz >= 110.0 && Math.Abs(effectiveFg - refreshHz * 0.5) <= 2.5)
        {
            if (QualitySettings.vSyncCount != 2)
            {
                QualitySettings.vSyncCount = 2;
            }
            if (Application.targetFrameRate != -1)
            {
                Application.targetFrameRate = -1;
            }
            return;
        }

        // 情况 3：其余显式指定帧上限（如超高帧率测试或自定义限帧），关闭 VSync 并由 1ms 精度 targetFrameRate 稳定节拍
        int clampedFg = Math.Clamp(effectiveFg, 30, 240);
        if (QualitySettings.vSyncCount != 0)
        {
            QualitySettings.vSyncCount = 0;
        }
        if (returningFromBg
            || forceApplyForeground
            || Application.targetFrameRate <= 0
            || Application.targetFrameRate != clampedFg)
        {
            Application.targetFrameRate = clampedFg;
        }
    }
}
