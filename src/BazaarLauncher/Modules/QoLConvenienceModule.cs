using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarLauncher.Core;
using BazaarModSdk;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

/// <summary>
/// 平台无关的体验与性能纯决策核心（零 Win32 / 零 Mono 专有依赖，便于未来安卓 IL2CPP 客户端插件直接复用）。
/// </summary>
internal static class QoLDecisionCore
{
    internal const string TinyWorldBoardId = "3b249f86c639545b784d8c699cc6edd1";

    internal static int SanitizeRememberCombatSpeed(int raw)
    {
        return raw is 1 or 2 or 3 or 5 ? raw : 0;
    }

    internal static int SanitizeOutOfCombatSpeed(int raw)
    {
        return raw is 2 or 4 or 6 ? raw : 1;
    }

    /// <summary>
    /// 局外时间倍率唯一裁决函数：交互底座恒 1x；仅在非战斗、非网络同步、非拖拽/弹窗/Picker 等待输入且存在短期过场演出时借用倍率。
    /// </summary>
    internal static float EvaluateOutOfCombatTimeScale(
        int configuredMultiplier,
        bool inGameplayScene,
        bool isSceneTransitioning,
        bool isGamePaused,
        bool inCombatOrReplay,
        bool netGuardActive,
        bool isDraggingCard,
        bool isTooltipVisible,
        bool isPickerWaitingInput,
        bool isModalOrSettingsOpen,
        bool hasShortVisualTransition)
    {
        int mult = SanitizeOutOfCombatSpeed(configuredMultiplier);
        if (mult <= 1) return 1f;
        if (!inGameplayScene || isSceneTransitioning || isGamePaused) return 1f;
        if (inCombatOrReplay || netGuardActive) return 1f;
        if (isDraggingCard || isTooltipVisible || isPickerWaitingInput || isModalOrSettingsOpen) return 1f;
        return hasShortVisualTransition ? (float)mult : 1f;
    }

    /// <summary>
    /// 计算补偿后的局部动画速率（抵消全局 Time.timeScale，防止局部加速与全局加速相乘造成平方级失控）。
    /// </summary>
    internal static float ComputeCompensatedLocalSpeed(float desiredTotalSpeed, float currentTimeScale, float originalLocalSpeed)
    {
        float safeTs = currentTimeScale > 0.05f ? currentTimeScale : 1f;
        float safeOrig = originalLocalSpeed > 0.05f ? originalLocalSpeed : 1f;
        if (safeTs <= 1.05f) return safeOrig;

        // 若局部自身原速 > 1（例如原版内置 2x/3x 加速），按全局倍率反比例抵消，使总速度上限平滑落在 desiredTotalSpeed 内
        float effectiveTarget = Math.Max(desiredTotalSpeed, safeOrig);
        float maxAllowedLocal = Math.Max(0.25f, effectiveTarget / safeTs);
        return Math.Min(safeOrig, maxAllowedLocal);
    }

    /// <summary>
    /// 判断是否为十天票微缩世界跃迁白闪转场（精确匹配 TinyWorld，绝不误伤丛林神庙或其他必要转场）。
    /// </summary>
    internal static bool IsTinyWorldPresentationId(string presentationId)
    {
        if (string.IsNullOrWhiteSpace(presentationId)) return false;
        return presentationId.IndexOf("TinyWorld", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal static bool ShouldSkipTinyWorldTransition(bool featureEnabled, string boardId, string presentationId)
    {
        if (!featureEnabled) return false;
        if (IsTinyWorldPresentationId(presentationId)) return true;
        if (!string.IsNullOrWhiteSpace(boardId)
            && string.Equals(boardId.Trim(), TinyWorldBoardId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(presentationId))
        {
            return true;
        }
        return false;
    }

    internal static bool ShouldAutoSkipPveReplay(
        bool featureEnabled,
        bool isPvpCombat,
        bool cancelledByUser,
        bool isReplaying,
        bool isRecapOpen,
        bool isReplayReady,
        bool isSpawningCombatCards,
        bool isClientBusy,
        bool hasCardsPendingRemoval,
        string runStateName,
        float elapsedSeconds)
    {
        if (!featureEnabled || isPvpCombat || cancelledByUser) return false;
        if (isReplaying || isRecapOpen || !isReplayReady) return false;
        if (isSpawningCombatCards || isClientBusy || hasCardsPendingRemoval) return false;
        if (elapsedSeconds < 0.28f) return false;
        if (string.Equals(runStateName, "EndRunVictory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(runStateName, "EndRunDefeat", StringComparison.OrdinalIgnoreCase)
            || string.Equals(runStateName, "Shutdown", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    internal static int ScaleChestDelayMs(int originalMs, bool fastEnabled, int minSafeMs = 15)
    {
        if (!fastEnabled || originalMs <= minSafeMs) return originalMs;
        int scaled = (int)Math.Round(originalMs * 0.18);
        return Math.Max(minSafeMs, Math.Min(originalMs, scaled));
    }

    internal static float ScaleChestDurationSec(float originalSec, bool fastEnabled, float minSafeSec = 0.12f)
    {
        if (!fastEnabled || originalSec <= minSafeSec) return originalSec;
        float scaled = originalSec * 0.20f;
        return Math.Max(minSafeSec, Math.Min(originalSec, scaled));
    }

    /// <summary>
    /// 从候选英雄池中过滤被排除的英雄；若全部英雄都被排除，则自动忽略排除回退全量池，绝不出现空池死锁。
    /// </summary>
    internal static List<int> FilterAllowedRandomHeroIndices(IReadOnlyList<string> candidateHeroIds, IReadOnlyCollection<string> excludedHeroIds)
    {
        var result = new List<int>(candidateHeroIds?.Count ?? 0);
        if (candidateHeroIds == null || candidateHeroIds.Count == 0) return result;

        HashSet<string> excluded = null;
        if (excludedHeroIds != null && excludedHeroIds.Count > 0)
        {
            excluded = new HashSet<string>(excludedHeroIds, StringComparer.OrdinalIgnoreCase);
        }

        for (int i = 0; i < candidateHeroIds.Count; i++)
        {
            string h = candidateHeroIds[i];
            if (excluded == null || !excluded.Contains(h))
            {
                result.Add(i);
            }
        }

        if (result.Count == 0)
        {
            for (int i = 0; i < candidateHeroIds.Count; i++)
            {
                result.Add(i);
            }
        }
        return result;
    }
}

/// <summary>
/// 统一时间倍率协调器（战斗内倍速与局外精细过场加速的唯一仲裁者）：
///   - 交互底座恒 1x：商店、选事件、Tooltip、Picker 等待、拖拽、F8/设置弹窗、暂停期间强制 1x；
///   - 玩家权威指令（Cmd）与权威同步（GameSim / GameStateSync）期间压入嵌套 1x 保护锁（带 4 秒安全超时防永久锁死）；
///   - 战斗期间彻底让权给 CombatPatch，战斗退出后安全归位；
///   - 抵消全局 Time.timeScale 防止 BoardStatePresentation 有限 PlayableDirector / 非循环 Animator 平方加速；
///   - Encounter Picker 残留超过 2 秒自动安全复位自愈。
/// </summary>
internal static class TimeScaleScopeManager
{
    private const float NetGuardSafetyTimeoutSec = 4.0f;
    private const float VisualScopeSafetyTimeoutSec = 6.0f;
    private const float PickerStuckResetThresholdSec = 2.0f;

    private static readonly object _guardLock = new();
    private static readonly Dictionary<int, float> _activeNetGuards = new();
    private static readonly List<int> _expiredGuardScratch = new(4);
    private static volatile int _activeNetGuardCount;
    private static int _nextGuardToken;
    private static volatile float _netGuardGraceUntil;

    private static readonly Dictionary<int, float> _activeVisualScopes = new();
    private static readonly List<int> _expiredVisualScratch = new(4);
    private static volatile int _activeVisualScopeCount;
    private static int _nextVisualToken;
    private static float _nextPickerSelfHealTime;

    private static volatile bool _inCombatScope;
    private static volatile bool _inNewDayTransition;
    private static volatile bool _appliedOutOfCombatBoost;
    private static float _currentOutOfCombatScale = 1f;
    private static float _baseFixedDeltaTime = -1f;

    // 防止平方加速：追踪被补偿缩放过的有限 PlayableDirector（Component）与非循环 Animator
    private static readonly Dictionary<int, (Component Director, double OriginalSpeed)> _compensatedDirectors = new();
    private static readonly Dictionary<int, (Animator Anim, float OriginalSpeed)> _compensatedAnimators = new();
    private static readonly List<int> _staleCompensationKeys = new(16);

    // 轻量 PlayableDirector 反射封装（避免 BazaarLauncher.csproj 强依赖 UnityEngine.DirectorModule.dll）
    private static bool _pdInitialized;
    internal static Type PlayableDirectorType { get; private set; }
    private static PropertyInfo _pdStateProp;
    private static PropertyInfo _pdExtrapolationProp;
    private static PropertyInfo _pdTimeUpdateModeProp;
    private static PropertyInfo _pdPlayableGraphProp;
    private static MethodInfo _pdStopMethod;

    internal static void EnsurePlayableDirectorReflect()
    {
        if (_pdInitialized) return;
        _pdInitialized = true;
        PlayableDirectorType = GameInspector.FindTypeSafe("UnityEngine.Playables.PlayableDirector");
        if (PlayableDirectorType == null) return;
        const BindingFlags pubInst = BindingFlags.Public | BindingFlags.Instance;
        _pdStateProp = PlayableDirectorType.GetProperty("state", pubInst);
        _pdExtrapolationProp = PlayableDirectorType.GetProperty("extrapolationMode", pubInst);
        _pdTimeUpdateModeProp = PlayableDirectorType.GetProperty("timeUpdateMode", pubInst);
        _pdPlayableGraphProp = PlayableDirectorType.GetProperty("playableGraph", pubInst);
        _pdStopMethod = PlayableDirectorType.GetMethod("Stop", pubInst, null, Type.EmptyTypes, null);
    }

    internal static bool TryGetPlayableGraph(Component director, out PlayableGraph graph)
    {
        EnsurePlayableDirectorReflect();
        if (director != null && _pdPlayableGraphProp != null && _pdPlayableGraphProp.GetValue(director) is PlayableGraph g)
        {
            graph = g;
            return true;
        }
        graph = default;
        return false;
    }

    internal static PlayState GetDirectorPlayState(Component director)
    {
        EnsurePlayableDirectorReflect();
        return director != null && _pdStateProp?.GetValue(director) is PlayState st ? st : PlayState.Paused;
    }

    internal static DirectorWrapMode GetDirectorWrapMode(Component director)
    {
        EnsurePlayableDirectorReflect();
        return director != null && _pdExtrapolationProp?.GetValue(director) is DirectorWrapMode wm ? wm : DirectorWrapMode.None;
    }

    internal static DirectorUpdateMode GetDirectorUpdateMode(Component director)
    {
        EnsurePlayableDirectorReflect();
        return director != null && _pdTimeUpdateModeProp?.GetValue(director) is DirectorUpdateMode um ? um : DirectorUpdateMode.GameTime;
    }

    internal static void StopDirectorSafe(Component director)
    {
        EnsurePlayableDirectorReflect();
        if (director != null)
        {
            try { _pdStopMethod?.Invoke(director, null); } catch { }
        }
    }

    // EncounterPicker 自愈计时
    private static float _pickerStuckSince = -1f;
    private static WeakReference<object> _lastPickerInstanceRef;

    internal static bool IsInCombatScope => _inCombatScope;
    internal static bool IsOutOfCombatBoostActive => _appliedOutOfCombatBoost && _currentOutOfCombatScale > 1.05f;
    internal static float CurrentOutOfCombatScale => _currentOutOfCombatScale;

    internal static int GetConfiguredOutOfCombatSpeed()
    {
        return QoLDecisionCore.SanitizeOutOfCombatSpeed(BazaarLauncherPlugin.OutOfCombatSpeedMultiplier?.Value ?? 1);
    }

    internal static void EnterCombatScope()
    {
        _inCombatScope = true;
        RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: false);
    }

    internal static void ExitCombatScope()
    {
        _inCombatScope = false;
        RestoreCompensatedPlayables();
    }

    internal static void NotifyCombatSpeedChanged(float combatSpeed)
    {
        // 战斗中由 CombatPatch 管理倍速与 fixedDeltaTime；若局外加速残留，立即归位
        if (_inCombatScope && _appliedOutOfCombatBoost)
        {
            RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: false);
        }
    }

    internal static void SetNewDayTransitionActive(bool active)
    {
        _inNewDayTransition = active;
    }

    internal static void TrackEncounterPickerInstance(object picker)
    {
        if (picker != null)
        {
            _lastPickerInstanceRef = new WeakReference<object>(picker);
        }
    }

    /// <summary>压入嵌套 1x 权威网络保护锁（返回令牌；即使调用方漏弹也会在 4 秒后安全超时自愈）。</summary>
    internal static int PushNetGuard(string source)
    {
        int token = Interlocked.Increment(ref _nextGuardToken);
        float expiresAt = Time.realtimeSinceStartup + NetGuardSafetyTimeoutSec;
        lock (_guardLock)
        {
            _activeNetGuards[token] = expiresAt;
            _activeNetGuardCount = _activeNetGuards.Count;
        }
        if (_appliedOutOfCombatBoost)
        {
            MainThreadDispatcher.Enqueue(() => RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: true));
        }
        return token;
    }

    internal static void PopNetGuard(int token, float graceSeconds = 0.12f)
    {
        if (token <= 0) return;
        float now = Time.realtimeSinceStartup;
        lock (_guardLock)
        {
            _activeNetGuards.Remove(token);
            _activeNetGuardCount = _activeNetGuards.Count;
            if (graceSeconds > 0f)
            {
                float until = now + graceSeconds;
                if (until > _netGuardGraceUntil) _netGuardGraceUntil = until;
            }
        }
    }

    internal static bool HasActiveNetGuard(float nowRealtime)
    {
        // 无活跃保护锁且宽限期已过时无锁秒退，消除每帧锁竞争
        if (_activeNetGuardCount == 0 && nowRealtime >= _netGuardGraceUntil)
        {
            return false;
        }
        lock (_guardLock)
        {
            if (_activeNetGuards.Count > 0)
            {
                _expiredGuardScratch.Clear();
                foreach (var kv in _activeNetGuards)
                {
                    if (nowRealtime >= kv.Value)
                    {
                        _expiredGuardScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < _expiredGuardScratch.Count; i++)
                {
                    _activeNetGuards.Remove(_expiredGuardScratch[i]);
                }
                _activeNetGuardCount = _activeNetGuards.Count;
            }
            if (_activeNetGuards.Count > 0) return true;
            return nowRealtime < _netGuardGraceUntil;
        }
    }

    internal static int PushShortVisualScope(float maxDurationSec = VisualScopeSafetyTimeoutSec)
    {
        int token = Interlocked.Increment(ref _nextVisualToken);
        float expiresAt = Time.realtimeSinceStartup + Mathf.Clamp(maxDurationSec, 0.5f, 12f);
        lock (_guardLock)
        {
            _activeVisualScopes[token] = expiresAt;
            _activeVisualScopeCount = _activeVisualScopes.Count;
        }
        return token;
    }

    internal static void PopShortVisualScope(int token)
    {
        if (token <= 0) return;
        lock (_guardLock)
        {
            _activeVisualScopes.Remove(token);
            _activeVisualScopeCount = _activeVisualScopes.Count;
        }
    }

    internal static bool HasActiveVisualScope(float nowRealtime)
    {
        if (_activeVisualScopeCount == 0) return false;
        lock (_guardLock)
        {
            if (_activeVisualScopes.Count == 0)
            {
                _activeVisualScopeCount = 0;
                return false;
            }
            _expiredVisualScratch.Clear();
            foreach (var kv in _activeVisualScopes)
            {
                if (nowRealtime >= kv.Value)
                {
                    _expiredVisualScratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < _expiredVisualScratch.Count; i++)
            {
                _activeVisualScopes.Remove(_expiredVisualScratch[i]);
            }
            _activeVisualScopeCount = _activeVisualScopes.Count;
            return _activeVisualScopes.Count > 0;
        }
    }

    /// <summary>
    /// 供主线程 Ticker 每帧（轻量短路）调用：协调局外过场加速、防平方补偿与 Encounter Picker 2 秒自愈。
    /// </summary>
    internal static void TickOnMainThread(QoLConvenienceModule owner)
    {
        float now = Time.realtimeSinceStartup;

        // 1. Encounter Picker 残留超过 2 秒自动安全复位自愈（独立于倍速值，降频至 0.15s 消除每帧反射与字符串探测）
        if (now >= _nextPickerSelfHealTime)
        {
            _nextPickerSelfHealTime = now + 0.15f;
            owner?.TickEncounterPickerSelfHeal(now, ref _pickerStuckSince, _lastPickerInstanceRef, PickerStuckResetThresholdSec);
        }

        // 2. 战斗中完全交由 CombatPatch 控制，绝不干预 Time.timeScale
        if (_inCombatScope)
        {
            if (_appliedOutOfCombatBoost)
            {
                RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: false);
            }
            return;
        }

        int cfgMult = GetConfiguredOutOfCombatSpeed();
        if (cfgMult <= 1)
        {
            if (_appliedOutOfCombatBoost)
            {
                RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: true);
            }
            return;
        }

        string sceneName = GameInspector.GetActiveSceneName();
        bool inGameplayScene = !GameInspector.IsMainMenuSceneName(sceneName) && !string.IsNullOrEmpty(sceneName);
        if (!inGameplayScene)
        {
            if (_appliedOutOfCombatBoost)
            {
                RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: true);
            }
            return;
        }

        string appStateName = GameInspector.GetAppStateName();
        bool inCombatOrReplay = appStateName is "CombatState" or "PVPCombatState" or "ReplayState";
        bool isPaused = owner != null && owner.IsGamePausedCached();
        bool isSceneTransitioning = owner != null && owner.IsSceneLoaderTransitioning();
        bool isWaitingServer = owner != null && owner.IsWaitingForServerOrSimProcessing();
        bool netGuard = isWaitingServer || HasActiveNetGuard(now);
        bool isDragging = owner != null && owner.IsAnyCardDragging();
        bool isTooltipVisible = owner != null && owner.IsAnyTooltipVisible();
        bool isPickerWaiting = owner != null && owner.IsEncounterPickerWaitingForInput();
        bool isModalOpen = (CustomGameplayUI.Instance != null && CustomGameplayUI.Instance.IsModalPanelOpen)
            || (owner != null && owner.IsFightMenuDialogOpen());

        bool hasShortTransition = false;
        if (!inCombatOrReplay && !isPaused && !isSceneTransitioning && !netGuard
            && !isDragging && !isTooltipVisible && !isPickerWaiting && !isModalOpen)
        {
            hasShortTransition = _inNewDayTransition
                || HasActiveVisualScope(now)
                || (owner != null && owner.HasActiveNonCombatVisualTransition());
        }

        float desiredScale = QoLDecisionCore.EvaluateOutOfCombatTimeScale(
            cfgMult,
            inGameplayScene,
            isSceneTransitioning,
            isPaused,
            inCombatOrReplay,
            netGuard,
            isDragging,
            isTooltipVisible,
            isPickerWaiting,
            isModalOpen,
            hasShortTransition);

        if (desiredScale > 1.05f)
        {
            ApplyOutOfCombatTimeScale(desiredScale, owner);
        }
        else if (_appliedOutOfCombatBoost)
        {
            RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: true);
        }
    }

    private static void ApplyOutOfCombatTimeScale(float targetScale, QoLConvenienceModule owner)
    {
        if (_baseFixedDeltaTime <= 0f)
        {
            float cur = Time.fixedDeltaTime;
            _baseFixedDeltaTime = (cur > 0.001f && cur < 0.1f) ? cur : 0.02f;
        }

        _appliedOutOfCombatBoost = true;
        _currentOutOfCombatScale = targetScale;

        if (Mathf.Abs(Time.timeScale - targetScale) > 0.02f)
        {
            Time.timeScale = targetScale;
        }
        float desiredFixed = _baseFixedDeltaTime * Mathf.Clamp(targetScale, 1f, 6f);
        if (Mathf.Abs(Time.fixedDeltaTime - desiredFixed) > 0.0005f)
        {
            Time.fixedDeltaTime = desiredFixed;
        }

        // 抵消全局 Time.timeScale：确保 BoardStatePresentation 下的有限 PlayableDirector 与非循环 Animator 不发生平方级超速
        owner?.ApplyAntiSquaredSpeedCompensation(targetScale, _compensatedDirectors, _compensatedAnimators, _staleCompensationKeys);
    }

    internal static void RestoreOutOfCombatTimeScaleNow(bool restoreFixedDelta)
    {
        bool wasBoosted = _appliedOutOfCombatBoost;
        _appliedOutOfCombatBoost = false;
        _currentOutOfCombatScale = 1f;

        RestoreCompensatedPlayables();

        if (!wasBoosted) return;

        try
        {
            // 仅在我们确实把 Time.timeScale 推高过 (> 1.02f) 且未处于暂停状态 (timeScale == 0) 时归位到 1f
            if (Time.timeScale > 1.02f)
            {
                Time.timeScale = 1f;
            }
            if (restoreFixedDelta && _baseFixedDeltaTime > 0.001f && Mathf.Abs(Time.fixedDeltaTime - _baseFixedDeltaTime) > 0.0005f)
            {
                Time.fixedDeltaTime = _baseFixedDeltaTime;
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("TimeScaleScopeManager.Restore", diagEx); }
    }

    private static void RestoreCompensatedPlayables()
    {
        if (_compensatedDirectors.Count > 0)
        {
            foreach (var kv in _compensatedDirectors)
            {
                var dir = kv.Value.Director;
                if (dir != null && TryGetPlayableGraph(dir, out var g) && g.IsValid() && g.GetRootPlayableCount() > 0)
                {
                    try { g.GetRootPlayable(0).SetSpeed(kv.Value.OriginalSpeed); }
                    catch { }
                }
            }
            _compensatedDirectors.Clear();
        }

        if (_compensatedAnimators.Count > 0)
        {
            foreach (var kv in _compensatedAnimators)
            {
                var anim = kv.Value.Anim;
                if (anim != null)
                {
                    try { anim.speed = kv.Value.OriginalSpeed; }
                    catch { }
                }
            }
            _compensatedAnimators.Clear();
        }
    }

    internal static void ResetForUnload()
    {
        _inCombatScope = false;
        _inNewDayTransition = false;
        _pickerStuckSince = -1f;
        _nextPickerSelfHealTime = 0f;
        _lastPickerInstanceRef = null;
        lock (_guardLock)
        {
            _activeNetGuards.Clear();
            _activeNetGuardCount = 0;
            _activeVisualScopes.Clear();
            _activeVisualScopeCount = 0;
            _netGuardGraceUntil = 0f;
        }
        RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: true);
    }
}

/// <summary>
/// PC 客户端智能加速与 8 项自定义「视听减负」套件沙箱模块：
///   - 实现 IBuiltInPatchModule，拥有独立 SafeHarmonyPatcher + ModuleHost 崩溃熔断保护 + 热卸载零僵尸补丁；
///   - 统一驱动 TimeScaleScopeManager（局外非战斗精细过场加速 + 交互恒 1x + 嵌套 1x 保护锁 + Picker 2s 自愈）；
///   - 8 项实时热生效视听减负开关：
///       1. AutoSkipPvePostCombat（PvE 战后自动跳过，主动点回放/战后详情立刻取消当次跳过）
///       2. MuteIdleVoice（STFU：精准拦截 TheBazaar.VOIdleHandler.StartIdleTimer / IdleTimer）
///       3. SkipTinyWorldFlash（十天票去白闪：仅匹配微缩世界 presentationId）
///       4. SkipPvpVsIntro（跳过 PvP VS 过场并保证 PvpCombatReady 状态机正常就绪）
///       5. SkipBoardRevealEffect（移除棋盘发牌与揭幕冗余特效，卡牌立即可见无残留遮罩）
///       6. FastChestOpening（安全缩放 ChestSceneController 延迟与杠杆等待，奖励零异常）
///       7. QuickSurrenderButton（局内快捷投降，带二次确认防误触并走官方 RunManager.EndRun）
///       8. HeroRandomExclude（主大厅 HeroSelectButtonsView 右键/角标排除随机英雄并同步 ExcludedRandomHeroes）
/// </summary>
internal sealed class QoLConvenienceModule : IBuiltInPatchModule
{
    internal static QoLConvenienceModule Instance { get; private set; }

    public ModManifest Manifest { get; } = new()
    {
        Id = "bazaar.qol.convenience",
        Name = "智能加速与视听减负套件",
        Version = "1.0.0",
        Author = "BazaarModKit",
        Description = "统一时间倍率协调器（战斗倍速记忆 + 局外非战斗精细加速，交互底座恒 1x）与 8 项可自定义热开关视听减负功能。",
        IsBuiltIn = true,
        DefaultEnabled = true,
        Category = "QoL",
        SupportsHotReload = true,
    };

    public SafeHarmonyPatcher Patcher { get; private set; }

    private IModContext _ctx;
    private GameObject _tickerGo;
    private IDisposable _escSurrenderBtnReg;

    // ── 实时实例弱引用追踪（零全场景 FindObjectsOfType 扫描，支持热切换与零泄漏卸载）──
    private readonly List<WeakReference<MonoBehaviour>> _trackedVoIdleHandlers = new();
    private readonly List<WeakReference<object>> _trackedHeroSelectViews = new();
    private readonly List<WeakReference<GameObject>> _spawnedHeroExcludeBadges = new();
    private readonly Dictionary<int, ChestOriginalTimings> _chestOriginalTimings = new();
    private readonly List<WeakReference<object>> _trackedChestControllers = new();

    // ── PvE 战后自动跳过状态 ─────────────────────────────────────────────────
    private static volatile bool _pveReplayReady;
    private static volatile bool _pveReplayIsPvp;
    private static volatile bool _pveReplayUserCancelled;
    private static volatile bool _pveReplayAutoSkipTriggered;
    private static float _pveReplayEnteredAt;

    // ── 快捷投降低调暗金角落按钮运行时引用 ───────────────────────────────────
    private GameObject _quickSurrenderCanvasGo;
    private GameObject _quickSurrenderBtnGo;
    private Image _quickSurrenderBtnBg;
    private TextMeshProUGUI _quickSurrenderBtnText;
    private bool _quickSurrenderConfirmArmed;
    private float _quickSurrenderConfirmUntil;
    private float _nextQuickSurrenderRefreshAt;

    // ── 精准反射句柄（全部对照 docs/recon/src_runtime/ 逐一核验）─────────────
    private static Type _gameServiceManagerType;
    private static PropertyInfo _gsmInstanceProp;
    private static PropertyInfo _gsmGamePausedProp;
    private static Type _sceneLoaderType;
    private static PropertyInfo _sceneLoaderIsTransitioningProp;
    private static Type _appStateType;
    private static PropertyInfo _appWaitingServerProp;
    private static PropertyInfo _appSimProcessingProp;
    private static Type _cardControllerType;
    private static PropertyInfo _cardAnyDraggingProp;
    private static Type _dataType;
    private static PropertyInfo _dataTooltipParentProp;
    private static PropertyInfo _dataNewDayTransitionProp;
    private static PropertyInfo _dataSequenceProcessorProp;
    private static PropertyInfo _seqNodeModelsProp;
    private static PropertyInfo _nodeIsSpawnedProp;
    private static PropertyInfo _nodeSpawnedComponentProp;
    private static Type _boardManagerType;
    private static PropertyInfo _bmAllowInteractionProp;
    private static PropertyInfo _bmStorageMovingProp;
    private static PropertyInfo _bmIsCarpetUnrollingProp;
    private static PropertyInfo _bmIsRecapViewOpenProp;
    private static PropertyInfo _bmBoardStatePresentationProp;
    private static PropertyInfo _bmSocketConnectionLostProp;
    private static MethodInfo _bmHasCardsToRevealMethod;
    private static MethodInfo _bmIsBoardPresentationReadyMethod;
    private static MethodInfo _bmOnContinueClickedMethod;
    private static Type _bspType;
    private static PropertyInfo _bspIsUpdatingProp;
    private static Type _newDayControllerType;
    private static PropertyInfo _newDayIsActiveProp;
    private static Type _pickerMapType;
    private static PropertyInfo _pickerAnimCompleteProp;
    private static PropertyInfo _pickerIsExitingProp;
    private static PropertyInfo _pickerIsHiddenProp;
    private static FieldInfo _pickerVfxRootField;
    private static FieldInfo _pickerPlayableField;
    private static MethodInfo _pickerOnPlayableCompleteMethod;
    private static Type _fightMenuDialogType;
    private static MethodInfo _fightMenuIsInOptionMethod;
    private static WeakReference<object> _lastFightMenuRef;

    // ── 热路径零装箱编译委托 + 复用缓冲（避免每帧 GetValue 装箱与数组分配）──
    private static Func<object> _getGsmInstance;
    private static Func<object, bool> _getGsmGamePaused;
    private static Func<bool> _getSceneLoaderIsTransitioning;
    private static Func<bool> _getAppWaitingServer;
    private static Func<bool> _getAppSimProcessing;
    private static Func<bool> _getCardAnyDragging;
    private static Func<object> _getDataTooltipParent;
    private static Func<object> _getDataNewDayTransition;
    private static Func<object, bool> _getBmAllowInteraction;
    private static Func<object, bool> _getBmStorageMoving;
    private static Func<object, bool> _getBmIsCarpetUnrolling;
    private static Func<object, object> _getBmBoardStatePresentation;
    private static Func<object, bool> _getBspIsUpdating;
    private static Func<object, bool> _getNewDayIsActive;
    private static Func<bool> _getPickerAnimComplete;
    private static Func<bool> _getPickerIsExiting;

    private readonly List<Animator> _animatorScanScratch = new(16);
    private Component[] _cachedDirectors = Array.Empty<Component>();
    private int _cachedDirectorsBspId;
    private float _nextDirectorsScanTime;

    // VOIdleHandler
    private static Type _voIdleHandlerType;
    private static FieldInfo _voIdleCoroutineField;
    private static FieldInfo _voIsCoroutineRunningField;
    private static MethodInfo _voStartIdleTimerMethod;

    // SearchOpponentTransition
    private static Type _searchOpponentType;
    private static FieldInfo _sotVfxTimelineField;
    private static FieldInfo _sotExitRequestedField;
    private static MethodInfo _sotSetLoopedOnceMethod;
    private static MethodInfo _sotHideScreenImmediateMethod;
    private static MethodInfo _sotOnVfxCompleteMethod;

    // ReplayState
    private static Type _replayStateType;
    private static FieldInfo _replayWasPvpField;
    private static PropertyInfo _replayIsReplayingProp;
    private static MethodInfo _replayExitMethod;

    // Board Reveal
    private static Type _baseCardAnimType;
    private static FieldInfo _baseCardsForRevealField;
    private static Type _itemBoardAnimType;
    private static Type _skillBoardAnimType;
    private static Type _itemControllerType;
    private static Type _skillControllerType;
    private static MethodInfo _cardShowMethod;
    private static MethodInfo _cardSetDestroyPosMethod;
    private static PropertyInfo _cardAnimatorProp;
    private static PropertyInfo _itemCardDataProp;
    private static PropertyInfo _itemVfxCtrlProp;
    private static MethodInfo _vfxUpdateHeatedMethod;
    private static MethodInfo _vfxUpdateChilledMethod;
    private static MethodInfo _skillResetPosMethod;
    private static MethodInfo _skillResetRigMethod;
    private static MethodInfo _skillShowVfxMethod;
    private static int _cardFaceUpHash = Animator.StringToHash("CardFaceUp");
    private static bool _cardFaceUpHashResolved;

    // ChestSceneController
    private static Type _chestSceneControllerType;
    private static readonly string[] ChestIntDelayFieldNames =
    {
        "animationDelayMicro",
        "animationDelayMidSmall",
        "animationDelaySmall",
        "animationDelayMedium",
        "animationDelayLarge",
        "animationDelayMajor",
        "animationDelayReturn",
        "animationMultiReturn",
        "chestLeverReturnDelay",
    };
    private static readonly string[] ChestFloatDurationFieldNames =
    {
        "chestDropDuration",
        "nextChestDropDuration",
        "blendChestDropTweenAndAnimDuration",
    };
    private static readonly string[] ChestTimelinePropNames =
    {
        "TransitionSelectStart",
        "TransitionMultiOpenToOpen",
        "TransitionMultiOpenToSelect",
        "TransitionOpenToMultiOpen",
        "TransitionOpenToSelect",
        "TransitionSelectToMultiOpen",
        "TransitionSelectToOpen",
        "TransitionOpenToOpen",
        "FallingChestTimeline",
        "FallingNextChestTimeline",
        "OpenChestTimeline",
        "OpenMultiChestStartTimeline",
        "OpenMultiChestCompleteTimeline",
        "MultiChestRemoveTimeline",
    };
    private static FieldInfo[] _chestIntDelayFields;
    private static FieldInfo[] _chestFloatDurationFields;
    private static PropertyInfo[] _chestTimelineProps;
    private static PropertyInfo _chestStateMachineProp;

    // RunManager / Services（快捷投降官方链路）
    private static Type _servicesType;
    private static Type _runManagerType;
    private static MethodInfo _servicesGetRunManagerMethod;
    private static MethodInfo _runManagerEndRunMethod;
    private static Type _tourneySpecType;
    private static MethodInfo _servicesTryGetSpecMethod;
    private static PropertyInfo _specIsSpectatingProp;

    // HeroSelectButtonsView / HeroItemView
    private static Type _heroSelectButtonsViewType;
    private static FieldInfo _hsvHeroItemViewsField;
    private static FieldInfo _hsvUnlockedHeroesField;
    private static FieldInfo _hsvIsProgrammaticField;
    private static Type _heroItemViewType;
    private static PropertyInfo _hivHeroProp;
    private static MethodInfo _hivOnItemSelectedMethod;

    private sealed class ChestOriginalTimings
    {
        public readonly int[] IntDelays = new int[ChestIntDelayFieldNames.Length];
        public readonly float[] FloatDurations = new float[ChestFloatDurationFieldNames.Length];
    }

    private sealed class QoLRuntimeTicker : MonoBehaviour
    {
        internal QoLConvenienceModule Owner;
        private ModuleHost _boundHost;
        private QoLConvenienceModule _boundOwner;
        private ModuleHost.GuardedInvoker _tickInvoker;

        private void Update()
        {
            var owner = Owner;
            if (owner == null) return;
            var host = BazaarLauncherPlugin.Host;
            if (host != null)
            {
                if (_tickInvoker == null || !ReferenceEquals(_boundHost, host) || !ReferenceEquals(_boundOwner, owner))
                {
                    _boundHost = host;
                    _boundOwner = owner;
                    _tickInvoker = host.CreateGuardedInvoker(owner.Manifest.Id, "Tick", owner.OnMainThreadTick);
                }
                _tickInvoker.Invoke();
            }
            else
            {
                try { owner.OnMainThreadTick(); }
                catch (Exception ex) { DiagLog.SwallowOnce("QoLRuntimeTicker.Update", ex); }
            }
        }
    }

    /// <summary>
    /// 挂载于主大厅每个 HeroItemView 上的右键排除监听（不影响原版左键正常选英雄）。
    /// </summary>
    private sealed class HeroExcludeRightClickHandler : MonoBehaviour, IPointerClickHandler
    {
        internal string HeroId;

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData == null || eventData.button != PointerEventData.InputButton.Right) return;
            if (BazaarLauncherPlugin.HeroRandomExclude?.Value != true) return;
            if (string.IsNullOrWhiteSpace(HeroId)) return;

            CustomGameplayUI.Instance?.ToggleHeroExcludedFromRandom(HeroId);
            eventData.Use();
        }
    }

    public void OnLoad(IModContext context)
    {
        _ctx = context;
        Instance = this;
        ResolveReflectionHandles();
    }

    public void OnEnable()
    {
        Patcher = new SafeHarmonyPatcher(Manifest.Id);
        ResolveReflectionHandles();
        InstallAllPatches(Patcher);

        SceneManager.activeSceneChanged += OnActiveSceneChanged;

        // 注册 ESC 菜单中的快捷投降入口（仅当开启 QuickSurrenderButton 且当前处于可投降状态时显现，点击带二次确认）
        _escSurrenderBtnReg?.Dispose();
        _escSurrenderBtnReg = NativeMenuEmbedModule.Instance?.RegisterEscapeMenuButton(new NativeMenuButtonDescriptor
        {
            Id = "esc.quick_surrender",
            Label = "快捷投降",
            Order = 35,
            IsVisible = () => BazaarLauncherPlugin.QuickSurrenderButton?.Value == true && CanQuickSurrenderNow(),
            OnClick = ArmQuickSurrenderFromEscMenu,
        });

        MainThreadDispatcher.Enqueue(() =>
        {
            EnsureTickerInstalled();
            ApplyHotSettingsOnMainThread();
        });

        BazaarLauncherPlugin.Log?.LogInfo(
            $"[QoLConvenience] 智能加速与 8 项视听减负模块已启用 (补丁成功={Patcher.SucceededCount}/{Patcher.AttemptedCount})");
    }

    public void OnDisable()
    {
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;
        _escSurrenderBtnReg?.Dispose();
        _escSurrenderBtnReg = null;

        Patcher?.UnpatchAll();
        TimeScaleScopeManager.ResetForUnload();

        MainThreadDispatcher.Enqueue(() =>
        {
            DestroyTickerAndUi();
            RestoreAllTrackedChestsToOriginal();
            CleanupHeroExcludeBadges();
        });
    }

    public void OnUnload()
    {
        OnDisable();
        if (Instance == this) Instance = null;
    }

    private void OnActiveSceneChanged(Scene prev, Scene next)
    {
        TimeScaleScopeManager.SetNewDayTransitionActive(false);
        TimeScaleScopeManager.RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: true);
        _cachedDirectors = Array.Empty<Component>();
        _cachedDirectorsBspId = 0;
        _nextDirectorsScanTime = 0f;
        _quickSurrenderConfirmArmed = false;
        _pveReplayReady = false;
        _pveReplayUserCancelled = false;
        _pveReplayAutoSkipTriggered = false;
    }

    /// <summary>
    /// 设置页热切换任一加速或视听减负开关后立即调用，保证全部功能实时热生效。
    /// </summary>
    internal void ApplyHotSettingsOnMainThread()
    {
        MainThreadDispatcher.Enqueue(() =>
        {
            if (TimeScaleScopeManager.GetConfiguredOutOfCombatSpeed() <= 1)
            {
                TimeScaleScopeManager.RestoreOutOfCombatTimeScaleNow(restoreFixedDelta: true);
            }
            ApplyMuteIdleVoiceHotState();
            ApplyFastChestHotState();
            RefreshHeroExcludeVisuals();
            UpdateQuickSurrenderButtonUi(force: true);
        });
    }

    private void EnsureTickerInstalled()
    {
        if (_tickerGo != null) return;
        _tickerGo = new GameObject("BazaarQoLConvenienceTicker");
        UnityEngine.Object.DontDestroyOnLoad(_tickerGo);
        var ticker = _tickerGo.AddComponent<QoLRuntimeTicker>();
        ticker.Owner = this;
    }

    private void DestroyTickerAndUi()
    {
        if (_tickerGo != null)
        {
            UnityEngine.Object.Destroy(_tickerGo);
            _tickerGo = null;
        }
        if (_quickSurrenderCanvasGo != null)
        {
            UnityEngine.Object.Destroy(_quickSurrenderCanvasGo);
            _quickSurrenderCanvasGo = null;
            _quickSurrenderBtnGo = null;
            _quickSurrenderBtnBg = null;
            _quickSurrenderBtnText = null;
        }
    }

    // ── 主线程轻量化心跳 ─────────────────────────────────────────────────────

    private void OnMainThreadTick()
    {
        TimeScaleScopeManager.TickOnMainThread(this);
        TickPveAutoSkip();
        TickQuickSurrenderUi();
    }

    // ── 反射成员一次性解析（严格对齐 docs/recon/src_runtime/）────────────────

    private static void ResolveReflectionHandles()
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        _gameServiceManagerType ??= GameInspector.FindTypeSafe("GameServiceManager");
        if (_gameServiceManagerType != null)
        {
            _gsmInstanceProp ??= _gameServiceManagerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            _gsmGamePausedProp ??= _gameServiceManagerType.GetProperty("GamePaused", anyInst);
            _getGsmInstance ??= CompileStaticObjGetter(_gsmInstanceProp);
            _getGsmGamePaused ??= CompileInstBoolGetter(_gameServiceManagerType, _gsmGamePausedProp);
        }

        _sceneLoaderType ??= GameInspector.FindTypeSafe("SceneLoader");
        if (_sceneLoaderType != null)
        {
            _sceneLoaderIsTransitioningProp ??= _sceneLoaderType.GetProperty("IsTransitioning", anyStatic);
            _getSceneLoaderIsTransitioning ??= CompileStaticBoolGetter(_sceneLoaderIsTransitioningProp);
        }

        _appStateType ??= GameInspector.FindTypeSafe("TheBazaar.AppState");
        if (_appStateType != null)
        {
            _appWaitingServerProp ??= _appStateType.GetProperty("IsWaitingForServerResponse", anyStatic);
            _appSimProcessingProp ??= _appStateType.GetProperty("SimHandlersProcessing", anyStatic);
            _getAppWaitingServer ??= CompileStaticBoolGetter(_appWaitingServerProp);
            _getAppSimProcessing ??= CompileStaticBoolGetter(_appSimProcessingProp);
        }

        _cardControllerType ??= GameInspector.FindTypeSafe("CardController");
        if (_cardControllerType != null)
        {
            _cardAnyDraggingProp ??= _cardControllerType.GetProperty("IsAnyCardDragging", anyStatic);
            _getCardAnyDragging ??= CompileStaticBoolGetter(_cardAnyDraggingProp);
            _cardShowMethod ??= _cardControllerType.GetMethod("ShowCard", anyInst, null, new[] { typeof(bool) }, null);
            _cardSetDestroyPosMethod ??= _cardControllerType.GetMethod("SetCardDestroyPosition", anyInst, null, Type.EmptyTypes, null);
            _cardAnimatorProp ??= _cardControllerType.GetProperty("Animator", anyInst);
        }

        _dataType ??= GameInspector.FindTypeSafe("TheBazaar.Data");
        if (_dataType != null)
        {
            _dataTooltipParentProp ??= _dataType.GetProperty("TooltipParentComponent", anyStatic);
            _dataNewDayTransitionProp ??= _dataType.GetProperty("NewDayTransitionController", anyStatic);
            _dataSequenceProcessorProp ??= _dataType.GetProperty("SequenceProcessor", anyStatic);
            _getDataTooltipParent ??= CompileStaticObjGetter(_dataTooltipParentProp);
            _getDataNewDayTransition ??= CompileStaticObjGetter(_dataNewDayTransitionProp);
        }

        var seqProcType = GameInspector.FindTypeSafe("TheBazaar.SequenceFramework.SequenceProcessor");
        if (seqProcType != null)
        {
            _seqNodeModelsProp ??= seqProcType.GetProperty("NodeSequenceDataModels", anyInst);
        }

        var nodeModelType = GameInspector.FindTypeSafe("TheBazaar.SequenceFramework.NodeSequenceDataModel");
        if (nodeModelType != null)
        {
            _nodeIsSpawnedProp ??= nodeModelType.GetProperty("IsSpawned", anyInst);
            _nodeSpawnedComponentProp ??= nodeModelType.GetProperty("SpawnedNodeSequenceComponent", anyInst);
        }

        _boardManagerType ??= GameInspector.FindTypeSafe("BoardManager");
        if (_boardManagerType != null)
        {
            _bmAllowInteractionProp ??= _boardManagerType.GetProperty("AllowInteraction", anyInst);
            _bmStorageMovingProp ??= _boardManagerType.GetProperty("StorageMoving", anyInst);
            _bmIsCarpetUnrollingProp ??= _boardManagerType.GetProperty("IsCarpetUnrolling", anyInst);
            _bmIsRecapViewOpenProp ??= _boardManagerType.GetProperty("IsRecapViewOpen", anyInst);
            _bmBoardStatePresentationProp ??= _boardManagerType.GetProperty("BoardStatePresentation", anyInst);
            _bmSocketConnectionLostProp ??= _boardManagerType.GetProperty("SocketConnectionLost", anyInst);
            _bmHasCardsToRevealMethod ??= _boardManagerType.GetMethod("HasCardsToReveal", anyInst, null, Type.EmptyTypes, null);
            _bmIsBoardPresentationReadyMethod ??= _boardManagerType.GetMethod("IsBoardPresentationReady", anyInst, null, Type.EmptyTypes, null);
            _bmOnContinueClickedMethod ??= _boardManagerType.GetMethod("OnBoardRecapReplayButtonsContinueClicked", anyInst, null, Type.EmptyTypes, null);

            _getBmAllowInteraction ??= CompileInstBoolGetter(_boardManagerType, _bmAllowInteractionProp);
            _getBmStorageMoving ??= CompileInstBoolGetter(_boardManagerType, _bmStorageMovingProp);
            _getBmIsCarpetUnrolling ??= CompileInstBoolGetter(_boardManagerType, _bmIsCarpetUnrollingProp);
            _getBmBoardStatePresentation ??= CompileInstObjGetter(_boardManagerType, _bmBoardStatePresentationProp);
        }

        _bspType ??= GameInspector.FindTypeSafe("TheBazaar.BoardStatePresentation");
        if (_bspType != null)
        {
            _bspIsUpdatingProp ??= _bspType.GetProperty("IsUpdatingPresentation", anyInst);
            _getBspIsUpdating ??= CompileInstBoolGetter(_bspType, _bspIsUpdatingProp);
        }

        _newDayControllerType ??= GameInspector.FindTypeSafe("NewDayTransitionController");
        if (_newDayControllerType != null)
        {
            _newDayIsActiveProp ??= _newDayControllerType.GetProperty("IsActive", anyInst);
            _getNewDayIsActive ??= CompileInstBoolGetter(_newDayControllerType, _newDayIsActiveProp);
        }

        TimeScaleScopeManager.EnsurePlayableDirectorReflect();
        Type pdType = TimeScaleScopeManager.PlayableDirectorType;

        _pickerMapType ??= GameInspector.FindTypeSafe("TheBazaar.UI.EncounterPicker.EncounterPickerMapController");
        if (_pickerMapType != null)
        {
            _pickerAnimCompleteProp ??= _pickerMapType.GetProperty("PickerAnimationComplete", anyStatic);
            _pickerIsExitingProp ??= _pickerMapType.GetProperty("IsExiting", anyStatic);
            _getPickerAnimComplete ??= CompileStaticBoolGetter(_pickerAnimCompleteProp);
            _getPickerIsExiting ??= CompileStaticBoolGetter(_pickerIsExitingProp);
            _pickerIsHiddenProp ??= _pickerMapType.GetProperty("IsHidden", anyInst);
            _pickerVfxRootField ??= _pickerMapType.GetField("vfxRoot", anyInst);
            _pickerPlayableField ??= _pickerMapType.GetField("playable", anyInst);
            _pickerOnPlayableCompleteMethod ??= pdType != null
                ? _pickerMapType.GetMethod("OnPlayableComplete", anyInst, null, new[] { pdType }, null)
                : _pickerMapType.GetMethod("OnPlayableComplete", anyInst);
        }

        _fightMenuDialogType ??= GameInspector.FindTypeSafe("FightMenuDialog");
        if (_fightMenuDialogType != null)
        {
            _fightMenuIsInOptionMethod ??= _fightMenuDialogType.GetMethod("IsInOption", anyInst, null, Type.EmptyTypes, null);
        }

        _voIdleHandlerType ??= GameInspector.FindTypeSafe("TheBazaar.VOIdleHandler");
        if (_voIdleHandlerType != null)
        {
            _voIdleCoroutineField ??= _voIdleHandlerType.GetField("idleTimerCoroutine", anyInst);
            _voIsCoroutineRunningField ??= _voIdleHandlerType.GetField("IsCoroutineRunning", anyInst);
            _voStartIdleTimerMethod ??= _voIdleHandlerType.GetMethod("StartIdleTimer", anyInst, null, Type.EmptyTypes, null);
        }

        _searchOpponentType ??= GameInspector.FindTypeSafe("SearchOpponentTransition");
        if (_searchOpponentType != null)
        {
            _sotVfxTimelineField ??= _searchOpponentType.GetField("_vfxTimeline", anyInst);
            _sotExitRequestedField ??= _searchOpponentType.GetField("_exitRequested", anyInst);
            _sotSetLoopedOnceMethod ??= _searchOpponentType.GetMethod("SetLoopedOnce", anyInst, null, Type.EmptyTypes, null);
            _sotHideScreenImmediateMethod ??= _searchOpponentType.GetMethod("HideScreenImmediate", anyInst, null, Type.EmptyTypes, null);
            _sotOnVfxCompleteMethod ??= pdType != null
                ? _searchOpponentType.GetMethod("OnVfxComplete", anyInst, null, new[] { pdType }, null)
                : _searchOpponentType.GetMethod("OnVfxComplete", anyInst);
        }

        _replayStateType ??= GameInspector.FindTypeSafe("TheBazaar.ReplayState");
        if (_replayStateType != null)
        {
            _replayWasPvpField ??= _replayStateType.GetField("_wasPVPCombat", anyInst);
            _replayIsReplayingProp ??= _replayStateType.GetProperty("IsReplaying", anyInst);
            _replayExitMethod ??= _replayStateType.GetMethod("Exit", anyInst, null, Type.EmptyTypes, null);
        }

        _baseCardAnimType ??= GameInspector.FindTypeSafe("TheBazaar.BaseCardBoardAnimationController");
        if (_baseCardAnimType != null)
        {
            _baseCardsForRevealField ??= _baseCardAnimType.GetField("_cardsForReveal", anyInst);
        }
        _itemBoardAnimType ??= GameInspector.FindTypeSafe("TheBazaar.ItemBoardAnimationController");
        _skillBoardAnimType ??= GameInspector.FindTypeSafe("TheBazaar.SkillBoardAnimationController");

        _itemControllerType ??= GameInspector.FindTypeSafe("ItemController");
        if (_itemControllerType != null)
        {
            _itemCardDataProp ??= _itemControllerType.GetProperty("CardData", anyInst);
            _itemVfxCtrlProp ??= _itemControllerType.GetProperty("CardVFXController", anyInst);
            if (_itemVfxCtrlProp != null)
            {
                var vfxType = _itemVfxCtrlProp.PropertyType;
                _vfxUpdateHeatedMethod ??= vfxType.GetMethod("UpdateHeatedVFX", anyInst, null, new[] { typeof(int) }, null);
                _vfxUpdateChilledMethod ??= vfxType.GetMethod("UpdateChilledVFX", anyInst, null, new[] { typeof(int) }, null);
            }
        }

        _skillControllerType ??= GameInspector.FindTypeSafe("SkillController");
        if (_skillControllerType != null)
        {
            _skillResetPosMethod ??= _skillControllerType.GetMethod("ResetPosition", anyInst, null, new[] { typeof(bool) }, null);
            _skillResetRigMethod ??= _skillControllerType.GetMethod("ResetRig", anyInst, null, Type.EmptyTypes, null);
            _skillShowVfxMethod ??= _skillControllerType.GetMethod("ShowVFX", anyInst, null, Type.EmptyTypes, null);
        }

        if (!_cardFaceUpHashResolved)
        {
            _cardFaceUpHashResolved = true;
            try
            {
                var animDefType = GameInspector.FindTypeSafe("AnimationParameterDefinitions", "TheBazaar.AnimationParameterDefinitions");
                var faceUpFld = animDefType?.GetField("CardFaceUpParam", anyStatic);
                if (faceUpFld != null)
                {
                    object val = faceUpFld.GetValue(null);
                    if (val is int iVal) _cardFaceUpHash = iVal;
                    else if (val is string sVal && !string.IsNullOrEmpty(sVal)) _cardFaceUpHash = Animator.StringToHash(sVal);
                }
            }
            catch { }
        }

        _chestSceneControllerType ??= GameInspector.FindTypeSafe("TheBazaar.Feature.Chest.Scene.ChestSceneController");
        if (_chestSceneControllerType != null && _chestIntDelayFields == null)
        {
            _chestIntDelayFields = new FieldInfo[ChestIntDelayFieldNames.Length];
            for (int i = 0; i < ChestIntDelayFieldNames.Length; i++)
            {
                _chestIntDelayFields[i] = _chestSceneControllerType.GetField(ChestIntDelayFieldNames[i], anyInst);
            }
            _chestFloatDurationFields = new FieldInfo[ChestFloatDurationFieldNames.Length];
            for (int i = 0; i < ChestFloatDurationFieldNames.Length; i++)
            {
                _chestFloatDurationFields[i] = _chestSceneControllerType.GetField(ChestFloatDurationFieldNames[i], anyInst);
            }
            _chestTimelineProps = new PropertyInfo[ChestTimelinePropNames.Length];
            for (int i = 0; i < ChestTimelinePropNames.Length; i++)
            {
                _chestTimelineProps[i] = _chestSceneControllerType.GetProperty(ChestTimelinePropNames[i], anyInst);
            }
        }

        var chestStateBaseType = GameInspector.FindTypeSafe("TheBazaar.Feature.Chest.Scene.States.ChestSceneState");
        if (chestStateBaseType != null)
        {
            _chestStateMachineProp ??= chestStateBaseType.GetProperty("_stateMachine", anyInst);
        }

        _servicesType ??= GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services");
        _runManagerType ??= GameInspector.FindTypeSafe("RunManager");
        if (_servicesType != null && _runManagerType != null)
        {
            if (_servicesGetRunManagerMethod == null)
            {
                var genGet = _servicesType.GetMethod("Get", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (genGet != null && genGet.IsGenericMethodDefinition)
                {
                    _servicesGetRunManagerMethod = genGet.MakeGenericMethod(_runManagerType);
                }
            }
            _runManagerEndRunMethod ??= _runManagerType.GetMethod("EndRun", anyInst, null, Type.EmptyTypes, null);
        }

        _tourneySpecType ??= GameInspector.FindTypeSafe("TheBazaar.TournamentSpectatorService");
        if (_servicesType != null && _tourneySpecType != null)
        {
            if (_servicesTryGetSpecMethod == null)
            {
                foreach (var m in _servicesType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "TryGet" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                    {
                        _servicesTryGetSpecMethod = m.MakeGenericMethod(_tourneySpecType);
                        break;
                    }
                }
            }
            _specIsSpectatingProp ??= _tourneySpecType.GetProperty("IsSpectating", anyInst);
        }

        _heroSelectButtonsViewType ??= GameInspector.FindTypeSafe("TheBazaar.UI.HeroSelectButtonsView");
        if (_heroSelectButtonsViewType != null)
        {
            _hsvHeroItemViewsField ??= _heroSelectButtonsViewType.GetField("HeroItemViews", anyInst);
            _hsvUnlockedHeroesField ??= _heroSelectButtonsViewType.GetField("_unlockedHeroes", anyInst);
            _hsvIsProgrammaticField ??= _heroSelectButtonsViewType.GetField("_isProgrammaticSelection", anyInst);
        }

        _heroItemViewType ??= GameInspector.FindTypeSafe("HeroItemView");
        if (_heroItemViewType != null)
        {
            _hivHeroProp ??= _heroItemViewType.GetProperty("Hero", anyInst);
            _hivOnItemSelectedMethod ??= _heroItemViewType.GetMethod("OnItemSelected", anyInst, null, new[] { typeof(bool) }, null);
        }
    }

    // ── 安装全部 Harmony 补丁（均使用精确签名并受 SafeHarmonyPatcher 隔离保护）──

    private static void InstallAllPatches(SafeHarmonyPatcher patcher)
    {
        // 1. 嵌套 1x 网络/权威同步保护锁：Cmd.ExecuteAndProcess + GameSimHandler.HandleMessage + AppState.OnGameStateSyncMessageReceived
        var cmdType = AccessTools.TypeByName("TheBazaar.Cmd");
        if (cmdType != null)
        {
            var execM = AccessTools.Method(cmdType, "ExecuteAndProcess");
            if (execM != null)
            {
                patcher.TryPatchMethod(
                    execM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NetGuardTaskPrefix)),
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NetGuardTaskPostfix)),
                    optional: true,
                    label: "QoL.Cmd.ExecuteAndProcess");
            }
        }

        var gameSimType = AccessTools.TypeByName("TheBazaar.GameSimHandler");
        if (gameSimType != null)
        {
            var handleM = AccessTools.Method(gameSimType, "HandleMessage");
            if (handleM != null)
            {
                patcher.TryPatchMethod(
                    handleM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NetGuardTaskPrefix)),
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NetGuardTaskPostfix)),
                    optional: true,
                    label: "QoL.GameSimHandler.HandleMessage");
            }
        }

        var appStateType = AccessTools.TypeByName("TheBazaar.AppState");
        if (appStateType != null)
        {
            var syncM = AccessTools.Method(appStateType, "OnGameStateSyncMessageReceived");
            if (syncM != null)
            {
                patcher.TryPatchMethod(
                    syncM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NetGuardSyncVoidPrefix)),
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NetGuardSyncVoidPostfix)),
                    optional: true,
                    label: "QoL.AppState.OnGameStateSyncMessageReceived");
            }
        }

        // 2. 局外过场作用域追踪：NewDayTransitionController + BoardStatePresentation + EncounterPickerMapController + FightMenuDialog
        var newDayType = AccessTools.TypeByName("NewDayTransitionController");
        if (newDayType != null)
        {
            var playNewDay = AccessTools.Method(newDayType, "PlayNewDay", new[] { typeof(int) });
            if (playNewDay != null)
            {
                patcher.TryPatchMethod(
                    playNewDay,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NewDayPlayPostfix)),
                    optional: true,
                    label: "QoL.NewDayTransitionController.PlayNewDay");
            }
            var closeM = AccessTools.Method(newDayType, "Close", Type.EmptyTypes);
            if (closeM != null)
            {
                patcher.TryPatchMethod(
                    closeM,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(NewDayClosePostfix)),
                    optional: true,
                    label: "QoL.NewDayTransitionController.Close");
            }
        }

        var bspType = AccessTools.TypeByName("TheBazaar.BoardStatePresentation");
        if (bspType != null)
        {
            var visPre = AccessTools.Method(typeof(QoLConvenienceModule), nameof(ShortVisualTaskPrefix));
            var visPost = AccessTools.Method(typeof(QoLConvenienceModule), nameof(ShortVisualTaskPostfix));
            foreach (var mName in new[] { "PresentItems", "PresentEncounters", "PresentRewards", "PresentSkills", "StartBoardTransition", "CleanUp" })
            {
                var m = AccessTools.Method(bspType, mName, Type.EmptyTypes);
                if (m != null)
                {
                    patcher.TryPatchMethod(m, prefix: visPre, postfix: visPost, optional: true, label: "QoL.BoardStatePresentation." + mName);
                }
            }
        }

        var pickerType = AccessTools.TypeByName("TheBazaar.UI.EncounterPicker.EncounterPickerMapController");
        if (pickerType != null)
        {
            var showM = AccessTools.Method(pickerType, "Show", Type.EmptyTypes);
            if (showM != null)
            {
                patcher.TryPatchMethod(
                    showM,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(EncounterPickerShowOrHidePostfix)),
                    optional: true,
                    label: "QoL.EncounterPickerMapController.Show");
            }
            var hideM = AccessTools.Method(pickerType, "Hide", Type.EmptyTypes);
            if (hideM != null)
            {
                patcher.TryPatchMethod(
                    hideM,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(EncounterPickerShowOrHidePostfix)),
                    optional: true,
                    label: "QoL.EncounterPickerMapController.Hide");
            }
        }

        var fightMenuType = AccessTools.TypeByName("FightMenuDialog");
        if (fightMenuType != null)
        {
            var showDialogs = AccessTools.Method(fightMenuType, "ShowDialogs", Type.EmptyTypes);
            if (showDialogs != null)
            {
                patcher.TryPatchMethod(
                    showDialogs,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(FightMenuShowPostfix)),
                    optional: true,
                    label: "QoL.FightMenuDialog.ShowDialogs");
            }
        }

        // 3. [减负 1] AutoSkipPvePostCombat
        var replayType = AccessTools.TypeByName("TheBazaar.ReplayState");
        if (replayType != null)
        {
            var onEnter = AccessTools.Method(replayType, "OnEnter", Type.EmptyTypes);
            if (onEnter != null)
            {
                patcher.TryPatchMethod(
                    onEnter,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(ReplayStateOnEnterPostfix)),
                    optional: true,
                    label: "QoL.ReplayState.OnEnter");
            }
            var updVic = AccessTools.Method(replayType, "UpdateVictoriesAndPrestige", Type.EmptyTypes);
            if (updVic != null)
            {
                patcher.TryPatchMethod(
                    updVic,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(ReplayStateReadyPostfix)),
                    optional: true,
                    label: "QoL.ReplayState.UpdateVictoriesAndPrestige");
            }
            var replayM = AccessTools.Method(replayType, "Replay", Type.EmptyTypes);
            if (replayM != null)
            {
                patcher.TryPatchMethod(
                    replayM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(CancelCurrentPveAutoSkipPrefix)),
                    optional: true,
                    label: "QoL.ReplayState.Replay");
            }
            var recapM = AccessTools.Method(replayType, "Recap", Type.EmptyTypes);
            if (recapM != null)
            {
                patcher.TryPatchMethod(
                    recapM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(CancelCurrentPveAutoSkipPrefix)),
                    optional: true,
                    label: "QoL.ReplayState.Recap");
            }
        }

        var bmType = AccessTools.TypeByName("BoardManager");
        if (bmType != null)
        {
            var onReplayBtn = AccessTools.Method(bmType, "OnBoardRecapReplayButtonsReplayClicked", Type.EmptyTypes);
            if (onReplayBtn != null)
            {
                patcher.TryPatchMethod(
                    onReplayBtn,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(CancelCurrentPveAutoSkipPrefix)),
                    optional: true,
                    label: "QoL.BoardManager.OnBoardRecapReplayButtonsReplayClicked");
            }
            var onRecapBtn = AccessTools.Method(bmType, "OnBoardRecapReplayButtonsOnRecapClicked", Type.EmptyTypes);
            if (onRecapBtn != null)
            {
                patcher.TryPatchMethod(
                    onRecapBtn,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(CancelCurrentPveAutoSkipPrefix)),
                    optional: true,
                    label: "QoL.BoardManager.OnBoardRecapReplayButtonsOnRecapClicked");
            }
        }

        // 4. [减负 2] MuteIdleVoice（STFU）
        var voType = AccessTools.TypeByName("TheBazaar.VOIdleHandler");
        if (voType != null)
        {
            var startTimer = AccessTools.Method(voType, "StartIdleTimer", Type.EmptyTypes);
            if (startTimer != null)
            {
                patcher.TryPatchMethod(
                    startTimer,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(VoStartIdleTimerPrefix)),
                    optional: true,
                    label: "QoL.VOIdleHandler.StartIdleTimer");
            }
            var stopTimer = AccessTools.Method(voType, "StopIdleTimer", Type.EmptyTypes);
            if (stopTimer != null)
            {
                patcher.TryPatchMethod(
                    stopTimer,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(VoStopIdleTimerPrefix)),
                    optional: true,
                    label: "QoL.VOIdleHandler.StopIdleTimer");
            }
            var resetTimer = AccessTools.Method(voType, "ResetIdleTimer", Type.EmptyTypes);
            if (resetTimer != null)
            {
                patcher.TryPatchMethod(
                    resetTimer,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(VoResetIdleTimerPrefix)),
                    optional: true,
                    label: "QoL.VOIdleHandler.ResetIdleTimer");
            }
            var idleTimer = AccessTools.Method(voType, "IdleTimer", Type.EmptyTypes);
            if (idleTimer != null)
            {
                patcher.TryPatchMethod(
                    idleTimer,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(VoIdleTimerPrefix)),
                    optional: true,
                    label: "QoL.VOIdleHandler.IdleTimer");
            }
        }

        // 5. [减负 3] SkipTinyWorldFlash（十天票微缩世界跃迁去白闪）
        var btcType = AccessTools.TypeByName("TheBazaar.BoardTransitionController");
        if (btcType != null)
        {
            var transTo = AccessTools.Method(btcType, "TransitionTo", new[] { typeof(string), typeof(string) });
            if (transTo != null)
            {
                patcher.TryPatchMethod(
                    transTo,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(BoardTransitionToPrefix)),
                    optional: true,
                    label: "QoL.BoardTransitionController.TransitionTo");
            }
            var transToPlayer = AccessTools.Method(btcType, "TransitionToPlayerBoard", new[] { typeof(string) });
            if (transToPlayer != null)
            {
                patcher.TryPatchMethod(
                    transToPlayer,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(BoardTransitionToPlayerPrefix)),
                    optional: true,
                    label: "QoL.BoardTransitionController.TransitionToPlayerBoard");
            }
        }

        // 6. [减负 4] SkipPvpVsIntro（跳过 PvP VS 过场）
        var sotType = AccessTools.TypeByName("SearchOpponentTransition");
        if (sotType != null)
        {
            var vsEnter = AccessTools.Method(sotType, "VersusScreenEnter", Type.EmptyTypes);
            if (vsEnter != null)
            {
                patcher.TryPatchMethod(
                    vsEnter,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(SearchOpponentEnterPrefix)),
                    optional: true,
                    label: "QoL.SearchOpponentTransition.VersusScreenEnter");
            }
            var vsExit = AccessTools.Method(sotType, "VersusScreenExit", Type.EmptyTypes);
            if (vsExit != null)
            {
                patcher.TryPatchMethod(
                    vsExit,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(SearchOpponentExitPrefix)),
                    optional: true,
                    label: "QoL.SearchOpponentTransition.VersusScreenExit");
            }
        }

        // 7. [减负 5] SkipBoardRevealEffect（移除棋盘发牌/揭幕冗余特效）
        var baseAnimType = AccessTools.TypeByName("TheBazaar.BaseCardBoardAnimationController");
        if (baseAnimType != null && _cardControllerType != null)
        {
            var skipDeal = AccessTools.Method(baseAnimType, "SkipCardDealVFX", new[] { _cardControllerType });
            if (skipDeal != null)
            {
                patcher.TryPatchMethod(
                    skipDeal,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(SkipCardDealVfxPostfix)),
                    optional: true,
                    label: "QoL.BaseCardBoardAnimationController.SkipCardDealVFX");
            }
        }

        var itemAnimType = AccessTools.TypeByName("TheBazaar.ItemBoardAnimationController");
        if (itemAnimType != null)
        {
            var playItemRev = AccessTools.Method(itemAnimType, "PlayRevealSequence", Type.EmptyTypes);
            if (playItemRev != null)
            {
                patcher.TryPatchMethod(
                    playItemRev,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(ItemBoardPlayRevealPrefix)),
                    optional: true,
                    label: "QoL.ItemBoardAnimationController.PlayRevealSequence");
            }
        }

        var skillAnimType = AccessTools.TypeByName("TheBazaar.SkillBoardAnimationController");
        if (skillAnimType != null)
        {
            var playSkillRev = AccessTools.Method(skillAnimType, "PlayRevealSequence", Type.EmptyTypes);
            if (playSkillRev != null)
            {
                patcher.TryPatchMethod(
                    playSkillRev,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(SkillBoardPlayRevealPrefix)),
                    optional: true,
                    label: "QoL.SkillBoardAnimationController.PlayRevealSequence");
            }
        }

        // 8. [减负 6] FastChestOpening（快速开箱）
        var chestType = AccessTools.TypeByName("TheBazaar.Feature.Chest.Scene.ChestSceneController");
        if (chestType != null)
        {
            var chestStart = AccessTools.Method(chestType, "Start", Type.EmptyTypes);
            if (chestStart != null)
            {
                patcher.TryPatchMethod(
                    chestStart,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(ChestSceneStartPostfix)),
                    optional: true,
                    label: "QoL.ChestSceneController.Start");
            }
        }

        var stateOpenType = AccessTools.TypeByName("TheBazaar.Feature.Chest.Scene.States.StateOpen");
        if (stateOpenType != null)
        {
            var enterM = AccessTools.Method(stateOpenType, "Enter", Type.EmptyTypes);
            if (enterM != null)
            {
                patcher.TryPatchMethod(
                    enterM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(ChestStateEnterPrefix)),
                    optional: true,
                    label: "QoL.StateOpen.Enter");
            }
        }

        var stateMultiOpenType = AccessTools.TypeByName("TheBazaar.Feature.Chest.Scene.States.StateMultiOpen");
        if (stateMultiOpenType != null)
        {
            var enterM = AccessTools.Method(stateMultiOpenType, "Enter", Type.EmptyTypes);
            if (enterM != null)
            {
                patcher.TryPatchMethod(
                    enterM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(ChestStateEnterPrefix)),
                    optional: true,
                    label: "QoL.StateMultiOpen.Enter");
            }
        }

        // 9. [减负 8] HeroRandomExclude（主大厅随机英雄排除）
        var hsvType = AccessTools.TypeByName("TheBazaar.UI.HeroSelectButtonsView");
        if (hsvType != null)
        {
            var awakeM = AccessTools.Method(hsvType, "Awake", Type.EmptyTypes);
            if (awakeM != null)
            {
                patcher.TryPatchMethod(
                    awakeM,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(HeroSelectViewMountPostfix)),
                    optional: true,
                    label: "QoL.HeroSelectButtonsView.Awake");
            }
            var refreshM = AccessTools.Method(hsvType, "RefreshButtons", Type.EmptyTypes);
            if (refreshM != null)
            {
                patcher.TryPatchMethod(
                    refreshM,
                    postfix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(HeroSelectViewMountPostfix)),
                    optional: true,
                    label: "QoL.HeroSelectButtonsView.RefreshButtons");
            }
            var randomM = AccessTools.Method(hsvType, "SelectRandomHeroImmediate", Type.EmptyTypes);
            if (randomM != null)
            {
                patcher.TryPatchMethod(
                    randomM,
                    prefix: AccessTools.Method(typeof(QoLConvenienceModule), nameof(HeroSelectRandomImmediatePrefix)),
                    optional: true,
                    label: "QoL.HeroSelectButtonsView.SelectRandomHeroImmediate");
            }
        }
    }

    // ── Harmony 补丁回调：1. 嵌套 1x 保护锁与过场作用域 ──────────────────────

    private static void NetGuardTaskPrefix(out int __state)
    {
        __state = TimeScaleScopeManager.PushNetGuard("AsyncNetOp");
    }

    private static void NetGuardTaskPostfix(int __state, ref Task __result)
    {
        if (__state <= 0) return;
        if (__result == null || __result.IsCompleted)
        {
            TimeScaleScopeManager.PopNetGuard(__state);
            return;
        }
        __result = WrapNetGuardTask(__result, __state);
    }

    private static async Task WrapNetGuardTask(Task inner, int token)
    {
        try
        {
            await inner;
        }
        finally
        {
            TimeScaleScopeManager.PopNetGuard(token);
        }
    }

    private static void NetGuardSyncVoidPrefix(out int __state)
    {
        __state = TimeScaleScopeManager.PushNetGuard("GameStateSync");
    }

    private static void NetGuardSyncVoidPostfix(int __state)
    {
        TimeScaleScopeManager.PopNetGuard(__state, graceSeconds: 0.16f);
    }

    private static void NewDayPlayPostfix()
    {
        TimeScaleScopeManager.SetNewDayTransitionActive(true);
    }

    private static void NewDayClosePostfix()
    {
        TimeScaleScopeManager.SetNewDayTransitionActive(false);
    }

    private static void ShortVisualTaskPrefix(out int __state)
    {
        __state = TimeScaleScopeManager.PushShortVisualScope();
    }

    private static void ShortVisualTaskPostfix(int __state, ref Task __result)
    {
        if (__state <= 0) return;
        if (__result == null || __result.IsCompleted)
        {
            TimeScaleScopeManager.PopShortVisualScope(__state);
            return;
        }
        __result = WrapVisualScopeTask(__result, __state);
    }

    private static async Task WrapVisualScopeTask(Task inner, int token)
    {
        try
        {
            await inner;
        }
        finally
        {
            TimeScaleScopeManager.PopShortVisualScope(token);
        }
    }

    private static void EncounterPickerShowOrHidePostfix(object __instance)
    {
        TimeScaleScopeManager.TrackEncounterPickerInstance(__instance);
    }

    private static void FightMenuShowPostfix(object __instance)
    {
        if (__instance != null)
        {
            _lastFightMenuRef = new WeakReference<object>(__instance);
        }
    }

    // ── TimeScaleScopeManager 状态探针（由主线程 Ticker 调用，优先零装箱编译委托）──

    private static Func<object> CompileStaticObjGetter(PropertyInfo prop)
    {
        if (prop == null || prop.GetMethod == null) return null;
        try { return Expression.Lambda<Func<object>>(Expression.Convert(Expression.Property(null, prop), typeof(object))).Compile(); }
        catch { return null; }
    }

    private static Func<bool> CompileStaticBoolGetter(PropertyInfo prop)
    {
        if (prop == null || prop.GetMethod == null || prop.PropertyType != typeof(bool)) return null;
        try { return Expression.Lambda<Func<bool>>(Expression.Property(null, prop)).Compile(); }
        catch { return null; }
    }

    private static Func<object, bool> CompileInstBoolGetter(Type declaringType, PropertyInfo prop)
    {
        if (declaringType == null || prop == null || prop.GetMethod == null || prop.PropertyType != typeof(bool)) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            return Expression.Lambda<Func<object, bool>>(Expression.Property(Expression.Convert(p, declaringType), prop), p).Compile();
        }
        catch { return null; }
    }

    private static Func<object, object> CompileInstObjGetter(Type declaringType, PropertyInfo prop)
    {
        if (declaringType == null || prop == null || prop.GetMethod == null) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            return Expression.Lambda<Func<object, object>>(Expression.Convert(Expression.Property(Expression.Convert(p, declaringType), prop), typeof(object)), p).Compile();
        }
        catch { return null; }
    }

    internal bool IsGamePausedCached()
    {
        try
        {
            var inst = _getGsmInstance != null ? _getGsmInstance() : _gsmInstanceProp?.GetValue(null);
            if (inst == null || (inst is UnityEngine.Object uo && uo == null)) return false;
            if (_getGsmGamePaused != null) return _getGsmGamePaused(inst);
            return _gsmGamePausedProp?.GetValue(inst) is bool b && b;
        }
        catch { return false; }
    }

    internal bool IsSceneLoaderTransitioning()
    {
        try
        {
            if (_getSceneLoaderIsTransitioning != null) return _getSceneLoaderIsTransitioning();
            return _sceneLoaderIsTransitioningProp?.GetValue(null) is bool b && b;
        }
        catch { return false; }
    }

    internal bool IsWaitingForServerOrSimProcessing()
    {
        try
        {
            if (_getAppWaitingServer != null ? _getAppWaitingServer() : (_appWaitingServerProp?.GetValue(null) is bool w && w)) return true;
            if (_getAppSimProcessing != null ? _getAppSimProcessing() : (_appSimProcessingProp?.GetValue(null) is bool s && s)) return true;
        }
        catch { }
        return false;
    }

    internal bool IsAnyCardDragging()
    {
        try
        {
            if (_getCardAnyDragging != null) return _getCardAnyDragging();
            return _cardAnyDraggingProp?.GetValue(null) is bool b && b;
        }
        catch { return false; }
    }

    internal bool IsAnyTooltipVisible()
    {
        try
        {
            var parentObj = _getDataTooltipParent != null ? _getDataTooltipParent() : _dataTooltipParentProp?.GetValue(null);
            if (parentObj is Component comp && comp != null && comp.gameObject != null && comp.gameObject.activeInHierarchy)
            {
                Transform t = comp.transform;
                for (int i = 0; i < t.childCount; i++)
                {
                    var child = t.GetChild(i);
                    if (child != null && child.gameObject.activeInHierarchy) return true;
                }
            }
        }
        catch { }
        return false;
    }

    internal bool IsFightMenuDialogOpen()
    {
        try
        {
            if (_lastFightMenuRef != null && _lastFightMenuRef.TryGetTarget(out var fm)
                && fm != null && !(fm is UnityEngine.Object uo && uo == null)
                && _fightMenuIsInOptionMethod != null)
            {
                return _fightMenuIsInOptionMethod.Invoke(fm, null) is bool b && b;
            }
        }
        catch { }
        return false;
    }

    internal bool IsEncounterPickerWaitingForInput()
    {
        try
        {
            bool complete = _getPickerAnimComplete != null
                ? _getPickerAnimComplete()
                : (_pickerAnimCompleteProp?.GetValue(null) is bool c ? c : true);
            bool exiting = _getPickerIsExiting != null
                ? _getPickerIsExiting()
                : (_pickerIsExitingProp?.GetValue(null) is bool e && e);
            // 若 Picker 正在打开且未退出，视为等待玩家交互，锁定 1x
            if (!complete && !exiting) return true;
        }
        catch { }
        return false;
    }

    internal bool HasActiveNonCombatVisualTransition()
    {
        try
        {
            var nd = _getDataNewDayTransition != null ? _getDataNewDayTransition() : _dataNewDayTransitionProp?.GetValue(null);
            if (nd != null && !(nd is UnityEngine.Object ndUo && ndUo == null)
                && (_getNewDayIsActive != null ? _getNewDayIsActive(nd) : (_newDayIsActiveProp?.GetValue(nd) is bool ndActive && ndActive)))
            {
                return true;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (bm != null && !(bm is UnityEngine.Object bmUo && bmUo == null))
            {
                if (_getBmStorageMoving != null ? _getBmStorageMoving(bm) : (_bmStorageMovingProp?.GetValue(bm) is bool sm && sm)) return true;
                if (_getBmIsCarpetUnrolling != null ? _getBmIsCarpetUnrolling(bm) : (_bmIsCarpetUnrollingProp?.GetValue(bm) is bool cu && cu)) return true;
                if (_bmHasCardsToRevealMethod?.Invoke(bm, null) is bool rev && rev) return true;
                if (GameInspector.HasCardsPendingRemoval()) return true;

                var bsp = _getBmBoardStatePresentation != null ? _getBmBoardStatePresentation(bm) : _bmBoardStatePresentationProp?.GetValue(bm);
                if (bsp != null && !(bsp is UnityEngine.Object bspUo && bspUo == null)
                    && (_getBspIsUpdating != null ? _getBspIsUpdating(bsp) : (_bspIsUpdatingProp?.GetValue(bsp) is bool upd && upd)))
                {
                    return true;
                }

                // 若棋盘不允许交互且 Presentation 尚未就绪，属于短期过场窗口
                bool allowInteraction = _getBmAllowInteraction != null
                    ? _getBmAllowInteraction(bm)
                    : (_bmAllowInteractionProp?.GetValue(bm) is bool ai && ai);
                bool presReady = _bmIsBoardPresentationReadyMethod?.Invoke(bm, null) is bool pr ? pr : true;
                if (!allowInteraction && !presReady) return true;
            }

            // 检查 SequenceProcessor 中是否存在已 Spawn 的短期非交互视觉节点
            if (HasActiveShortSequenceNode())
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    private bool HasActiveShortSequenceNode()
    {
        try
        {
            var seqProc = _dataSequenceProcessorProp?.GetValue(null);
            if (seqProc == null || _seqNodeModelsProp == null) return false;
            if (_seqNodeModelsProp.GetValue(seqProc) is not IEnumerable models) return false;

            foreach (var model in models)
            {
                if (model == null) continue;
                bool spawned = _nodeIsSpawnedProp?.GetValue(model) is bool sp && sp;
                if (!spawned) continue;

                var comp = _nodeSpawnedComponentProp?.GetValue(model) as Component;
                if (comp == null || !comp.gameObject.activeInHierarchy) continue;

                // 排除交互确认弹窗/Picker/ResultComponent，仅对短期视觉过渡节点返回 true
                string goName = comp.gameObject.name ?? string.Empty;
                if (goName.IndexOf("Result", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Prompt", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Picker", StringComparison.OrdinalIgnoreCase) >= 0
                    || goName.IndexOf("Dialog", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 抵消全局 Time.timeScale：仅扫描当前 BoardStatePresentation 下的有限 PlayableDirector 与非循环 Animator，防止平方加速。
    /// </summary>
    internal void ApplyAntiSquaredSpeedCompensation(
        float targetScale,
        Dictionary<int, (Component Director, double OriginalSpeed)> trackedDirectors,
        Dictionary<int, (Animator Anim, float OriginalSpeed)> trackedAnimators,
        List<int> staleKeys)
    {
        try
        {
            var bm = GameInspector.GetBoardManagerCached();
            if (bm == null || (bm is UnityEngine.Object bmUo && bmUo == null)) return;
            var bsp = (_getBmBoardStatePresentation != null ? _getBmBoardStatePresentation(bm) : _bmBoardStatePresentationProp?.GetValue(bm)) as Component;
            if (bsp == null || bsp.gameObject == null) return;

            TimeScaleScopeManager.EnsurePlayableDirectorReflect();
            Type pdType = TimeScaleScopeManager.PlayableDirectorType;
            if (pdType != null)
            {
                int bspId = bsp.GetInstanceID();
                float now = Time.realtimeSinceStartup;
                if (bspId != _cachedDirectorsBspId || now >= _nextDirectorsScanTime)
                {
                    _cachedDirectorsBspId = bspId;
                    _nextDirectorsScanTime = now + 0.12f;
                    _cachedDirectors = bsp.GetComponentsInChildren(pdType, includeInactive: false) ?? Array.Empty<Component>();
                }
                var directors = _cachedDirectors;
                for (int i = 0; i < directors.Length; i++)
                {
                    var dir = directors[i];
                    if (dir == null || TimeScaleScopeManager.GetDirectorPlayState(dir) != PlayState.Playing) continue;
                    // 仅处理有限（非循环）PlayableDirector
                    if (TimeScaleScopeManager.GetDirectorWrapMode(dir) == DirectorWrapMode.Loop) continue;
                    if (!TimeScaleScopeManager.TryGetPlayableGraph(dir, out var graph) || !graph.IsValid() || graph.GetRootPlayableCount() <= 0) continue;

                    var rootPlayable = graph.GetRootPlayable(0);
                    int id = dir.GetInstanceID();
                    if (!trackedDirectors.TryGetValue(id, out var rec))
                    {
                        double orig = rootPlayable.GetSpeed();
                        if (orig <= 0.05) orig = 1.0;
                        rec = (dir, orig);
                        trackedDirectors[id] = rec;
                    }

                    var updateMode = TimeScaleScopeManager.GetDirectorUpdateMode(dir);
                    if (updateMode == DirectorUpdateMode.GameTime)
                    {
                        // GameTime 模式已经受 Time.timeScale 驱动；仅在原本局部速度 > 1 时抵消防平方
                        float compSpeed = QoLDecisionCore.ComputeCompensatedLocalSpeed(targetScale, Time.timeScale, (float)rec.OriginalSpeed);
                        if (Math.Abs(rootPlayable.GetSpeed() - compSpeed) > 0.02)
                        {
                            rootPlayable.SetSpeed(compSpeed);
                        }
                    }
                    else if (updateMode == DirectorUpdateMode.UnscaledGameTime)
                    {
                        double desired = Math.Max(rec.OriginalSpeed, targetScale);
                        if (Math.Abs(rootPlayable.GetSpeed() - desired) > 0.02)
                        {
                            rootPlayable.SetSpeed(desired);
                        }
                    }
                }
            }

            _animatorScanScratch.Clear();
            bsp.GetComponentsInChildren(includeInactive: false, _animatorScanScratch);
            for (int i = 0; i < _animatorScanScratch.Count; i++)
            {
                var anim = _animatorScanScratch[i];
                if (anim == null || !anim.isActiveAndEnabled || !anim.isInitialized) continue;
                if (anim.layerCount <= 0) continue;
                var st = anim.GetCurrentAnimatorStateInfo(0);
                // 跳过循环动画（常驻待机/背景装饰）
                if (st.loop) continue;

                int id = anim.GetInstanceID();
                if (!trackedAnimators.TryGetValue(id, out var rec))
                {
                    float orig = anim.speed > 0.05f ? anim.speed : 1f;
                    rec = (anim, orig);
                    trackedAnimators[id] = rec;
                }

                if (anim.updateMode == AnimatorUpdateMode.Normal)
                {
                    float compSpeed = QoLDecisionCore.ComputeCompensatedLocalSpeed(targetScale, Time.timeScale, rec.OriginalSpeed);
                    if (Mathf.Abs(anim.speed - compSpeed) > 0.02f)
                    {
                        anim.speed = compSpeed;
                    }
                }
                else if (anim.updateMode == AnimatorUpdateMode.UnscaledTime)
                {
                    float desired = Mathf.Max(rec.OriginalSpeed, targetScale);
                    if (Mathf.Abs(anim.speed - desired) > 0.02f)
                    {
                        anim.speed = desired;
                    }
                }
            }

            // 清理已销毁的缓存项
            if (trackedDirectors.Count > 24)
            {
                staleKeys.Clear();
                foreach (var kv in trackedDirectors)
                {
                    if (kv.Value.Director == null) staleKeys.Add(kv.Key);
                }
                for (int i = 0; i < staleKeys.Count; i++) trackedDirectors.Remove(staleKeys[i]);
            }
            if (trackedAnimators.Count > 48)
            {
                staleKeys.Clear();
                foreach (var kv in trackedAnimators)
                {
                    if (kv.Value.Anim == null) staleKeys.Add(kv.Key);
                }
                for (int i = 0; i < staleKeys.Count; i++) trackedAnimators.Remove(staleKeys[i]);
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.AntiSquaredCompensation", diagEx); }
    }

    /// <summary>
    /// Encounter Picker 残留超过 2 秒自动安全复位自愈。
    /// </summary>
    internal void TickEncounterPickerSelfHeal(
        float nowRealtime,
        ref float stuckSince,
        WeakReference<object> pickerRef,
        float thresholdSec)
    {
        try
        {
            if (_pickerMapType == null) return;
            bool complete = _getPickerAnimComplete != null
                ? _getPickerAnimComplete()
                : (_pickerAnimCompleteProp?.GetValue(null) is bool c ? c : true);
            bool exiting = _getPickerIsExiting != null
                ? _getPickerIsExiting()
                : (_pickerIsExitingProp?.GetValue(null) is bool e && e);

            // 快速路径：Picker 未处于退出态且动画已完成，无需查询 AppState
            if (complete && !exiting)
            {
                stuckSince = -1f;
                return;
            }

            string appState = GameInspector.GetAppStateName();
            bool notInChoiceState = !string.IsNullOrEmpty(appState)
                && !string.Equals(appState, "ChoiceState", StringComparison.Ordinal)
                && !string.Equals(appState, "StartRunAppState", StringComparison.Ordinal);

            bool suspectStuck = exiting || (!complete && notInChoiceState);
            if (!suspectStuck)
            {
                stuckSince = -1f;
                return;
            }

            if (stuckSince < 0f)
            {
                stuckSince = nowRealtime;
                return;
            }

            if (nowRealtime - stuckSince < thresholdSec) return;

            // 超过 2 秒仍未收尾：执行安全自愈复位
            stuckSince = -1f;
            if (pickerRef != null && pickerRef.TryGetTarget(out var inst)
                && inst != null && !(inst is UnityEngine.Object uo && uo == null))
            {
                var playable = _pickerPlayableField?.GetValue(inst) as Component;
                if (playable != null && _pickerOnPlayableCompleteMethod != null)
                {
                    TimeScaleScopeManager.StopDirectorSafe(playable);
                    _pickerOnPlayableCompleteMethod.Invoke(inst, new object[] { playable });
                }
                var vfxRoot = _pickerVfxRootField?.GetValue(inst) as GameObject;
                if (vfxRoot != null && vfxRoot.activeSelf)
                {
                    vfxRoot.SetActive(false);
                }
            }

            _pickerAnimCompleteProp?.GetSetMethod(nonPublic: true)?.Invoke(null, new object[] { true });
            _pickerIsExitingProp?.GetSetMethod(nonPublic: true)?.Invoke(null, new object[] { false });
            BazaarLauncherPlugin.Log?.LogWarning("[QoLConvenience] 检测到 EncounterPicker 残留超过 2 秒，已自动安全复位自愈。");
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.PickerSelfHeal", diagEx); }
    }

    // ── [减负 1] AutoSkipPvePostCombat ───────────────────────────────────────

    private static void ReplayStateOnEnterPostfix(object __instance)
    {
        try
        {
            _pveReplayReady = false;
            _pveReplayUserCancelled = false;
            _pveReplayAutoSkipTriggered = false;
            _pveReplayEnteredAt = Time.realtimeSinceStartup;
            _pveReplayIsPvp = __instance != null && _replayWasPvpField?.GetValue(__instance) is bool pvp && pvp;
        }
        catch { }
    }

    private static void ReplayStateReadyPostfix()
    {
        _pveReplayReady = true;
    }

    private static void CancelCurrentPveAutoSkipPrefix()
    {
        _pveReplayUserCancelled = true;
    }

    private void TickPveAutoSkip()
    {
        if (!_pveReplayReady || _pveReplayAutoSkipTriggered) return;
        if (BazaarLauncherPlugin.AutoSkipPvePostCombat?.Value != true) return;

        var curState = GameInspector.GetCurrentAppState();
        if (curState == null || !string.Equals(curState.GetType().Name, "ReplayState", StringComparison.Ordinal))
        {
            _pveReplayReady = false;
            return;
        }

        bool isReplaying = _replayIsReplayingProp?.GetValue(curState) is bool rep && rep;
        var bm = GameInspector.GetBoardManagerCached();
        bool isRecapOpen = bm != null && !(bm is UnityEngine.Object bmUo && bmUo == null)
            && _bmIsRecapViewOpenProp?.GetValue(bm) is bool recap && recap;

        if (isReplaying || isRecapOpen)
        {
            _pveReplayUserCancelled = true;
            return;
        }

        var dataState = GameInspector.GetDataCurrentState();
        string runStateName = GameInspector.GetMember(dataState, "StateName")?.ToString() ?? string.Empty;
        float elapsed = Time.realtimeSinceStartup - _pveReplayEnteredAt;

        bool canSkip = QoLDecisionCore.ShouldAutoSkipPveReplay(
            featureEnabled: true,
            isPvpCombat: _pveReplayIsPvp,
            cancelledByUser: _pveReplayUserCancelled,
            isReplaying: isReplaying,
            isRecapOpen: isRecapOpen,
            isReplayReady: _pveReplayReady,
            isSpawningCombatCards: CombatPatch.IsReplaySpawningCombatCards,
            isClientBusy: GameInspector.IsClientBusy(out _),
            hasCardsPendingRemoval: GameInspector.HasCardsPendingRemoval(),
            runStateName: runStateName,
            elapsedSeconds: elapsed);

        if (!canSkip) return;

        _pveReplayAutoSkipTriggered = true;
        _pveReplayReady = false;
        try
        {
            if (bm != null && !(bm is UnityEngine.Object bmo && bmo == null) && _bmOnContinueClickedMethod != null)
            {
                _bmOnContinueClickedMethod.Invoke(bm, null);
                return;
            }
            _replayExitMethod?.Invoke(curState, null);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("QoL.TickPveAutoSkip", ex);
        }
    }

    // ── [减负 2] MuteIdleVoice（STFU） ───────────────────────────────────────

    private static bool VoStartIdleTimerPrefix(MonoBehaviour __instance)
    {
        if (__instance != null)
        {
            Instance?.TrackVoIdleHandler(__instance);
        }
        if (BazaarLauncherPlugin.MuteIdleVoice?.Value != true) return true;

        try
        {
            StopVoIdleHandlerCoroutine(__instance);
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.VoStartIdleTimerPrefix", diagEx); }
        return false;
    }

    private static bool VoStopIdleTimerPrefix(MonoBehaviour __instance)
    {
        if (__instance == null) return false;
        try
        {
            if (_voIdleCoroutineField?.GetValue(__instance) == null)
            {
                _voIsCoroutineRunningField?.SetValue(__instance, false);
                return false;
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.VoStopIdleTimerPrefix", diagEx); }
        return true;
    }

    private static bool VoResetIdleTimerPrefix(MonoBehaviour __instance)
    {
        if (__instance == null) return false;
        if (BazaarLauncherPlugin.MuteIdleVoice?.Value == true)
        {
            try { StopVoIdleHandlerCoroutine(__instance); }
            catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.VoResetIdleTimerPrefix", diagEx); }
            return false;
        }
        if (VanillaRuntimeHotpathPatches.IsVoIdleTimerManaged)
        {
            return true;
        }
        try
        {
            if (_voIdleCoroutineField?.GetValue(__instance) == null)
            {
                _voIsCoroutineRunningField?.SetValue(__instance, false);
                _voStartIdleTimerMethod?.Invoke(__instance, null);
                return false;
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.VoResetIdleTimerPrefix", diagEx); }
        return true;
    }

    private static bool VoIdleTimerPrefix(ref IEnumerator __result)
    {
        if (BazaarLauncherPlugin.MuteIdleVoice?.Value != true) return true;
        __result = EmptyCoroutine();
        return false;
    }

    private static IEnumerator EmptyCoroutine()
    {
        yield break;
    }

    private void TrackVoIdleHandler(MonoBehaviour handler)
    {
        if (handler == null) return;
        for (int i = _trackedVoIdleHandlers.Count - 1; i >= 0; i--)
        {
            if (!_trackedVoIdleHandlers[i].TryGetTarget(out var target) || target == null)
            {
                _trackedVoIdleHandlers.RemoveAt(i);
            }
            else if (ReferenceEquals(target, handler))
            {
                return;
            }
        }
        _trackedVoIdleHandlers.Add(new WeakReference<MonoBehaviour>(handler));
    }

    private static void StopVoIdleHandlerCoroutine(MonoBehaviour handler)
    {
        if (handler == null) return;
        if (_voIdleCoroutineField?.GetValue(handler) is Coroutine co && co != null)
        {
            handler.StopCoroutine(co);
            _voIdleCoroutineField.SetValue(handler, null);
        }
        _voIsCoroutineRunningField?.SetValue(handler, false);
    }

    private void ApplyMuteIdleVoiceHotState()
    {
        bool mute = BazaarLauncherPlugin.MuteIdleVoice?.Value == true;
        for (int i = _trackedVoIdleHandlers.Count - 1; i >= 0; i--)
        {
            if (!_trackedVoIdleHandlers[i].TryGetTarget(out var h) || h == null)
            {
                _trackedVoIdleHandlers.RemoveAt(i);
                continue;
            }
            try
            {
                if (mute)
                {
                    StopVoIdleHandlerCoroutine(h);
                }
                else if (h.isActiveAndEnabled)
                {
                    _voStartIdleTimerMethod?.Invoke(h, null);
                }
            }
            catch { }
        }
    }

    // ── [减负 3] SkipTinyWorldFlash（十天票微缩世界跃迁去白闪） ──────────────

    private static void BoardTransitionToPrefix(string boardId, ref string presentationId)
    {
        if (QoLDecisionCore.ShouldSkipTinyWorldTransition(
            BazaarLauncherPlugin.SkipTinyWorldFlash?.Value == true,
            boardId,
            presentationId))
        {
            presentationId = null;
        }
    }

    private static void BoardTransitionToPlayerPrefix(ref string presentationId)
    {
        if (BazaarLauncherPlugin.SkipTinyWorldFlash?.Value == true
            && QoLDecisionCore.IsTinyWorldPresentationId(presentationId))
        {
            presentationId = null;
        }
    }

    // ── [减负 4] SkipPvpVsIntro（跳过 PvP VS 过场） ──────────────────────────

    private static bool SearchOpponentEnterPrefix(object __instance)
    {
        if (BazaarLauncherPlugin.SkipPvpVsIntro?.Value != true) return true;
        if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return true;

        try
        {
            _sotHideScreenImmediateMethod?.Invoke(__instance, null);
            _sotSetLoopedOnceMethod?.Invoke(__instance, null);
            return false;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("QoL.SearchOpponentEnterPrefix", ex);
            return true;
        }
    }

    private static bool SearchOpponentExitPrefix(object __instance)
    {
        if (BazaarLauncherPlugin.SkipPvpVsIntro?.Value != true) return true;
        if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return true;

        try
        {
            if (_sotExitRequestedField?.GetValue(__instance) is bool alreadyExiting && alreadyExiting)
            {
                return false;
            }
            var timeline = _sotVfxTimelineField?.GetValue(__instance) as Component;
            if (timeline == null || _sotOnVfxCompleteMethod == null)
            {
                return true;
            }

            _sotExitRequestedField?.SetValue(__instance, true);
            _sotHideScreenImmediateMethod?.Invoke(__instance, null);
            // 直接触发官方 OnVfxComplete 完成 PvpTransitionEnded / PvpReadyToDealCombatCards / PvpCombatReady 全部回调并复位状态机
            _sotOnVfxCompleteMethod.Invoke(__instance, new object[] { timeline });
            return false;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("QoL.SearchOpponentExitPrefix", ex);
            return true;
        }
    }

    // ── [减负 5] SkipBoardRevealEffect（移除棋盘发牌与揭幕冗余特效） ─────────

    private static void SkipCardDealVfxPostfix(ref bool __result)
    {
        if (BazaarLauncherPlugin.SkipBoardRevealEffect?.Value == true)
        {
            __result = true;
        }
    }

    private static bool ItemBoardPlayRevealPrefix(object __instance, ref Task __result)
    {
        if (BazaarLauncherPlugin.SkipBoardRevealEffect?.Value != true) return true;
        if (__instance == null || _baseCardsForRevealField == null) return true;

        try
        {
            if (_baseCardsForRevealField.GetValue(__instance) is not IList cards)
            {
                return true;
            }
            __result = FastRevealItemsAsync(cards);
            return false;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("QoL.ItemBoardPlayRevealPrefix", ex);
            return true;
        }
    }

    private static async Task FastRevealItemsAsync(IList cards)
    {
        try
        {
            // 等待地毯展开（最多 1.5s 安全上限）后立即正面翻开全部卡牌，确保零遮罩残留、全部物品可见
            float deadline = Time.realtimeSinceStartup + 1.5f;
            while (Time.realtimeSinceStartup < deadline)
            {
                var bm = GameInspector.GetBoardManagerCached();
                if (bm == null || (bm is UnityEngine.Object bmUo && bmUo == null)) break;
                if (_bmIsCarpetUnrollingProp?.GetValue(bm) is not bool unrolling || !unrolling) break;
                await Task.Yield();
            }

            for (int i = 0; i < cards.Count; i++)
            {
                var cardCtrl = cards[i];
                if (cardCtrl == null || (cardCtrl is UnityEngine.Object cuo && cuo == null)) continue;

                try
                {
                    if (_cardAnimatorProp?.GetValue(cardCtrl) is Animator anim && anim != null && anim.isInitialized)
                    {
                        anim.SetBool(_cardFaceUpHash, true);
                    }
                }
                catch { }
                try { _cardShowMethod?.Invoke(cardCtrl, new object[] { true }); } catch { }
                try { _cardSetDestroyPosMethod?.Invoke(cardCtrl, null); } catch { }

                if (_itemControllerType != null && _itemControllerType.IsInstanceOfType(cardCtrl))
                {
                    try
                    {
                        var cardData = _itemCardDataProp?.GetValue(cardCtrl);
                        var vfxCtrl = _itemVfxCtrlProp?.GetValue(cardCtrl);
                        if (cardData != null && vfxCtrl != null && GameInspector.GetMember(cardData, "Attributes") is IDictionary attrs)
                        {
                            int heated = attrs.Contains(ECardAttributeType.Heated) && attrs[ECardAttributeType.Heated] is int h ? h : 0;
                            int chilled = attrs.Contains(ECardAttributeType.Chilled) && attrs[ECardAttributeType.Chilled] is int ch ? ch : 0;
                            _vfxUpdateHeatedMethod?.Invoke(vfxCtrl, new object[] { heated });
                            _vfxUpdateChilledMethod?.Invoke(vfxCtrl, new object[] { chilled });
                        }
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("QoL.FastRevealItemsAsync", ex);
        }
    }

    private static bool SkillBoardPlayRevealPrefix(object __instance, ref Task __result)
    {
        if (BazaarLauncherPlugin.SkipBoardRevealEffect?.Value != true) return true;
        if (__instance == null || _baseCardsForRevealField == null) return true;

        try
        {
            if (_baseCardsForRevealField.GetValue(__instance) is not IList cards)
            {
                return true;
            }
            for (int i = 0; i < cards.Count; i++)
            {
                var skillCtrl = cards[i];
                if (skillCtrl == null || (skillCtrl is UnityEngine.Object suo && suo == null)) continue;
                if (_skillControllerType != null && _skillControllerType.IsInstanceOfType(skillCtrl))
                {
                    try { _skillResetPosMethod?.Invoke(skillCtrl, new object[] { false }); } catch { }
                    try { _skillResetRigMethod?.Invoke(skillCtrl, null); } catch { }
                    try { _cardShowMethod?.Invoke(skillCtrl, new object[] { true }); } catch { }
                    try { _skillShowVfxMethod?.Invoke(skillCtrl, null); } catch { }
                }
                else
                {
                    try { _cardShowMethod?.Invoke(skillCtrl, new object[] { true }); } catch { }
                }
            }
            __result = Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("QoL.SkillBoardPlayRevealPrefix", ex);
            return true;
        }
    }

    // ── [减负 6] FastChestOpening（快速开箱） ────────────────────────────────

    private static void ChestSceneStartPostfix(object __instance)
    {
        if (__instance == null) return;
        Instance?.TrackAndApplyChestTimings(__instance);
    }

    private static void ChestStateEnterPrefix(object __instance)
    {
        if (__instance == null) return;
        try
        {
            var smProp = _chestStateMachineProp
                ?? __instance.GetType().GetProperty("_stateMachine", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
            var sm = smProp?.GetValue(__instance);
            if (sm != null)
            {
                Instance?.TrackAndApplyChestTimings(sm);
            }
        }
        catch { }
    }

    private void TrackAndApplyChestTimings(object chestCtrl)
    {
        if (chestCtrl == null || (chestCtrl is UnityEngine.Object uo && uo == null)) return;
        if (_chestIntDelayFields == null || _chestFloatDurationFields == null) return;

        int key = chestCtrl is UnityEngine.Object obj ? obj.GetInstanceID() : chestCtrl.GetHashCode();
        if (!_chestOriginalTimings.TryGetValue(key, out var orig))
        {
            orig = new ChestOriginalTimings();
            for (int i = 0; i < _chestIntDelayFields.Length; i++)
            {
                if (_chestIntDelayFields[i]?.GetValue(chestCtrl) is int v) orig.IntDelays[i] = v;
            }
            for (int i = 0; i < _chestFloatDurationFields.Length; i++)
            {
                if (_chestFloatDurationFields[i]?.GetValue(chestCtrl) is float fv) orig.FloatDurations[i] = fv;
            }
            _chestOriginalTimings[key] = orig;

            bool exists = false;
            for (int i = _trackedChestControllers.Count - 1; i >= 0; i--)
            {
                if (!_trackedChestControllers[i].TryGetTarget(out var t) || t == null || (t is UnityEngine.Object tuo && tuo == null))
                {
                    _trackedChestControllers.RemoveAt(i);
                }
                else if (ReferenceEquals(t, chestCtrl))
                {
                    exists = true;
                }
            }
            if (!exists) _trackedChestControllers.Add(new WeakReference<object>(chestCtrl));
        }

        ApplyChestTimingsToInstance(chestCtrl, orig, BazaarLauncherPlugin.FastChestOpening?.Value == true);
    }

    private void ApplyChestTimingsToInstance(object chestCtrl, ChestOriginalTimings orig, bool fast)
    {
        try
        {
            for (int i = 0; i < _chestIntDelayFields.Length; i++)
            {
                var f = _chestIntDelayFields[i];
                if (f == null) continue;
                int val = QoLDecisionCore.ScaleChestDelayMs(orig.IntDelays[i], fast, minSafeMs: i == 0 ? 10 : 25);
                f.SetValue(chestCtrl, val);
            }
            for (int i = 0; i < _chestFloatDurationFields.Length; i++)
            {
                var f = _chestFloatDurationFields[i];
                if (f == null) continue;
                float val = QoLDecisionCore.ScaleChestDurationSec(orig.FloatDurations[i], fast, minSafeSec: i == 2 ? 0.03f : 0.14f);
                f.SetValue(chestCtrl, val);
            }

            if (_chestTimelineProps != null)
            {
                double timelineSpeed = fast ? 4.0 : 1.0;
                for (int i = 0; i < _chestTimelineProps.Length; i++)
                {
                    if (_chestTimelineProps[i]?.GetValue(chestCtrl) is Component dir
                        && dir != null
                        && TimeScaleScopeManager.TryGetPlayableGraph(dir, out var g)
                        && g.IsValid()
                        && g.GetRootPlayableCount() > 0)
                    {
                        g.GetRootPlayable(0).SetSpeed(timelineSpeed);
                    }
                }
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.ApplyChestTimings", diagEx); }
    }

    private void ApplyFastChestHotState()
    {
        bool fast = BazaarLauncherPlugin.FastChestOpening?.Value == true;
        for (int i = _trackedChestControllers.Count - 1; i >= 0; i--)
        {
            if (!_trackedChestControllers[i].TryGetTarget(out var inst) || inst == null || (inst is UnityEngine.Object uo && uo == null))
            {
                _trackedChestControllers.RemoveAt(i);
                continue;
            }
            int key = inst is UnityEngine.Object obj ? obj.GetInstanceID() : inst.GetHashCode();
            if (_chestOriginalTimings.TryGetValue(key, out var orig))
            {
                ApplyChestTimingsToInstance(inst, orig, fast);
            }
        }
    }

    private void RestoreAllTrackedChestsToOriginal()
    {
        for (int i = _trackedChestControllers.Count - 1; i >= 0; i--)
        {
            if (_trackedChestControllers[i].TryGetTarget(out var inst) && inst != null && !(inst is UnityEngine.Object uo && uo == null))
            {
                int key = inst is UnityEngine.Object obj ? obj.GetInstanceID() : inst.GetHashCode();
                if (_chestOriginalTimings.TryGetValue(key, out var orig))
                {
                    ApplyChestTimingsToInstance(inst, orig, fast: false);
                }
            }
        }
        _trackedChestControllers.Clear();
        _chestOriginalTimings.Clear();
    }

    // ── [减负 7] QuickSurrenderButton（局内快捷投降，带二次确认防误触） ───────

    internal static bool CanQuickSurrenderNow()
    {
        try
        {
            string scene = GameInspector.GetActiveSceneName();
            if (GameInspector.IsMainMenuSceneName(scene)) return false;
            string appState = GameInspector.GetAppStateName();
            if (!GameInspector.IsActiveInRunState(scene, appState)) return false;

            if (appState is "CombatState" or "PVPCombatState" or "ReplayState" or "EndRunVictoryState" or "EndRunDefeatState")
            {
                return false;
            }

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState rs
                && rs is ERunState.Combat or ERunState.PVPCombat or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
            {
                return false;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (bm != null && !(bm is UnityEngine.Object bmUo && bmUo == null)
                && _bmSocketConnectionLostProp?.GetValue(bm) is bool lost && lost)
            {
                return false;
            }

            if (IsTournamentSpectating()) return false;
            return true;
        }
        catch { return false; }
    }

    private static bool IsTournamentSpectating()
    {
        try
        {
            if (_servicesTryGetSpecMethod == null || _specIsSpectatingProp == null) return false;
            object[] args = { null };
            _servicesTryGetSpecMethod.Invoke(null, args);
            if (args[0] == null || (args[0] is UnityEngine.Object uo && uo == null)) return false;
            return _specIsSpectatingProp.GetValue(args[0]) is bool sp && sp;
        }
        catch { return false; }
    }

    private void ArmQuickSurrenderFromEscMenu()
    {
        MainThreadDispatcher.Enqueue(() =>
        {
            if (!CanQuickSurrenderNow())
            {
                CustomGameplayUI.Instance?.ShowToastBanner("当前状态不可放弃对局（战斗/回放/结算中不可投降）", isError: true, seconds: 2.5f);
                return;
            }
            EnsureQuickSurrenderCornerButtonBuilt();
            _quickSurrenderConfirmArmed = true;
            _quickSurrenderConfirmUntil = Time.unscaledTime + 5.0f;
            UpdateQuickSurrenderButtonUi(force: true);
            CustomGameplayUI.Instance?.ShowToastBanner("已进入投降确认态：5 秒内再次点击右下角「确认投降?」将安全放弃本局", isError: true, seconds: 3.5f);
        });
    }

    private void TickQuickSurrenderUi()
    {
        float now = Time.unscaledTime;
        if (_quickSurrenderConfirmArmed && now >= _quickSurrenderConfirmUntil)
        {
            _quickSurrenderConfirmArmed = false;
            UpdateQuickSurrenderButtonUi(force: true);
        }
        if (now >= _nextQuickSurrenderRefreshAt)
        {
            _nextQuickSurrenderRefreshAt = now + 0.35f;
            UpdateQuickSurrenderButtonUi(force: false);
        }
    }

    private void UpdateQuickSurrenderButtonUi(bool force)
    {
        bool enabled = BazaarLauncherPlugin.QuickSurrenderButton?.Value == true;
        bool visible = enabled && CanQuickSurrenderNow()
            && !(CustomGameplayUI.Instance != null && CustomGameplayUI.Instance.IsModalPanelOpen);

        if (!visible)
        {
            if (_quickSurrenderBtnGo != null && _quickSurrenderBtnGo.activeSelf)
            {
                _quickSurrenderBtnGo.SetActive(false);
            }
            if (!enabled) _quickSurrenderConfirmArmed = false;
            return;
        }

        EnsureQuickSurrenderCornerButtonBuilt();
        if (_quickSurrenderBtnGo == null) return;
        if (!_quickSurrenderBtnGo.activeSelf) _quickSurrenderBtnGo.SetActive(true);

        if (_quickSurrenderConfirmArmed)
        {
            int rem = Mathf.Max(1, Mathf.CeilToInt(_quickSurrenderConfirmUntil - Time.unscaledTime));
            _quickSurrenderBtnBg.color = new Color(0.56f, 0.12f, 0.14f, 0.96f);
            _quickSurrenderBtnText.color = NativeUguiFactory.ColGold;
            _quickSurrenderBtnText.text = $"确认投降? ({rem}s)";
            var rt = _quickSurrenderBtnGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(126f, 28f);
        }
        else if (force || _quickSurrenderBtnText.text != "快捷投降")
        {
            _quickSurrenderBtnBg.color = new Color(0.12f, 0.10f, 0.15f, 0.84f);
            _quickSurrenderBtnText.color = new Color(0.90f, 0.78f, 0.56f, 0.95f);
            _quickSurrenderBtnText.text = "快捷投降";
            var rt = _quickSurrenderBtnGo.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(82f, 26f);
        }
    }

    private void EnsureQuickSurrenderCornerButtonBuilt()
    {
        if (_quickSurrenderCanvasGo != null) return;

        _quickSurrenderCanvasGo = new GameObject("BazaarQuickSurrenderCanvas", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        UnityEngine.Object.DontDestroyOnLoad(_quickSurrenderCanvasGo);

        var canvas = _quickSurrenderCanvasGo.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 460;

        var scaler = _quickSurrenderCanvasGo.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        _quickSurrenderBtnGo = new GameObject("QuickSurrenderCornerBtn", typeof(RectTransform), typeof(Image), typeof(Button));
        _quickSurrenderBtnGo.transform.SetParent(_quickSurrenderCanvasGo.transform, false);

        var rt = _quickSurrenderBtnGo.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(1f, 0f);
        rt.anchorMax = new Vector2(1f, 0f);
        rt.pivot = new Vector2(1f, 0f);
        rt.anchoredPosition = new Vector2(-14f, 12f);
        rt.sizeDelta = new Vector2(82f, 26f);

        _quickSurrenderBtnBg = _quickSurrenderBtnGo.GetComponent<Image>();
        _quickSurrenderBtnBg.sprite = CardBadgeArtLibrary.GetPlaqueSprite(ready: false);
        _quickSurrenderBtnBg.type = Image.Type.Sliced;
        _quickSurrenderBtnBg.color = new Color(0.12f, 0.10f, 0.15f, 0.84f);

        var outline = _quickSurrenderBtnGo.AddComponent<Outline>();
        outline.effectColor = NativeUguiFactory.ColGoldDim;
        outline.effectDistance = new Vector2(1f, -1f);

        var txtGo = new GameObject("Label", typeof(RectTransform));
        txtGo.transform.SetParent(_quickSurrenderBtnGo.transform, false);
        var trt = txtGo.GetComponent<RectTransform>();
        trt.anchorMin = Vector2.zero;
        trt.anchorMax = Vector2.one;
        trt.offsetMin = new Vector2(4f, 1f);
        trt.offsetMax = new Vector2(-4f, -1f);

        _quickSurrenderBtnText = txtGo.AddComponent<TextMeshProUGUI>();
        var font = CustomGameplayUI.Instance?.GetActiveUiFont() ?? TMP_Settings.defaultFontAsset;
        if (font != null) _quickSurrenderBtnText.font = font;
        _quickSurrenderBtnText.fontSize = 12.5f;
        _quickSurrenderBtnText.fontStyle = FontStyles.Bold;
        _quickSurrenderBtnText.alignment = TextAlignmentOptions.Center;
        _quickSurrenderBtnText.textWrappingMode = TextWrappingModes.NoWrap;
        _quickSurrenderBtnText.raycastTarget = false;
        _quickSurrenderBtnText.text = "快捷投降";

        var btn = _quickSurrenderBtnGo.GetComponent<Button>();
        btn.onClick.AddListener(OnQuickSurrenderCornerButtonClicked);
        _quickSurrenderBtnGo.SetActive(false);
    }

    private void OnQuickSurrenderCornerButtonClicked()
    {
        if (!CanQuickSurrenderNow())
        {
            _quickSurrenderConfirmArmed = false;
            UpdateQuickSurrenderButtonUi(force: true);
            return;
        }

        if (!_quickSurrenderConfirmArmed)
        {
            _quickSurrenderConfirmArmed = true;
            _quickSurrenderConfirmUntil = Time.unscaledTime + 3.5f;
            UpdateQuickSurrenderButtonUi(force: true);
            return;
        }

        _quickSurrenderConfirmArmed = false;
        UpdateQuickSurrenderButtonUi(force: true);
        ExecuteOfficialEndRun();
    }

    private static void ExecuteOfficialEndRun()
    {
        try
        {
            if (!CanQuickSurrenderNow()) return;
            var rm = _servicesGetRunManagerMethod?.Invoke(null, null);
            if (rm == null || (rm is UnityEngine.Object uo && uo == null) || _runManagerEndRunMethod == null)
            {
                CustomGameplayUI.Instance?.ShowToastBanner("未能定位官方 RunManager，请通过 ESC 菜单放弃对局", isError: true);
                return;
            }
            _runManagerEndRunMethod.Invoke(rm, null);
            CustomGameplayUI.Instance?.ShowToastBanner("已确认快捷投降，正在结束当前对局...", isError: false, seconds: 2.5f);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[QoLConvenience] ExecuteOfficialEndRun 失败: " + ex.Message);
        }
    }

    // ── [减负 8] HeroRandomExclude（主大厅随机英雄右键/角标排除 + 抽取过滤） ──

    private static void HeroSelectViewMountPostfix(object __instance)
    {
        if (__instance == null) return;
        Instance?.TrackAndMountHeroExcludeOverlays(__instance);
    }

    private static bool HeroSelectRandomImmediatePrefix(object __instance)
    {
        if (BazaarLauncherPlugin.HeroRandomExclude?.Value != true) return true;
        if (__instance == null || _hsvUnlockedHeroesField == null || _hivHeroProp == null || _hivOnItemSelectedMethod == null) return true;

        try
        {
            var excluded = CustomGameplayUI.Instance?.GetExcludedRandomHeroesSnapshot();
            if (excluded == null || excluded.Count == 0) return true;

            if (_hsvUnlockedHeroesField.GetValue(__instance) is not IList unlocked || unlocked.Count == 0)
            {
                return true;
            }

            var candidateNames = new List<string>(unlocked.Count);
            for (int i = 0; i < unlocked.Count; i++)
            {
                var item = unlocked[i];
                string hName = item != null ? (_hivHeroProp.GetValue(item)?.ToString() ?? string.Empty) : string.Empty;
                candidateNames.Add(hName);
            }

            var allowedIndices = QoLDecisionCore.FilterAllowedRandomHeroIndices(candidateNames, excluded);
            if (allowedIndices.Count == 0) return true;

            int chosenIdx = allowedIndices[UnityEngine.Random.Range(0, allowedIndices.Count)];
            object chosenHeroView = unlocked[chosenIdx];
            if (chosenHeroView == null) return true;

            _hsvIsProgrammaticField?.SetValue(__instance, true);
            try
            {
                _hivOnItemSelectedMethod.Invoke(chosenHeroView, new object[] { false });
            }
            finally
            {
                _hsvIsProgrammaticField?.SetValue(__instance, false);
            }
            return false;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("QoL.HeroSelectRandomImmediatePrefix", ex);
            return true;
        }
    }

    private void TrackAndMountHeroExcludeOverlays(object heroSelectView)
    {
        bool already = false;
        for (int i = _trackedHeroSelectViews.Count - 1; i >= 0; i--)
        {
            if (!_trackedHeroSelectViews[i].TryGetTarget(out var t) || t == null || (t is UnityEngine.Object uo && uo == null))
            {
                _trackedHeroSelectViews.RemoveAt(i);
            }
            else if (ReferenceEquals(t, heroSelectView))
            {
                already = true;
            }
        }
        if (!already) _trackedHeroSelectViews.Add(new WeakReference<object>(heroSelectView));

        MainThreadDispatcher.Enqueue(() => MountHeroExcludeOverlaysOnView(heroSelectView));
    }

    internal void RefreshHeroExcludeVisuals()
    {
        SyncExcludedHeroesToPlayerPreferences();
        for (int i = _trackedHeroSelectViews.Count - 1; i >= 0; i--)
        {
            if (!_trackedHeroSelectViews[i].TryGetTarget(out var view) || view == null || (view is UnityEngine.Object uo && uo == null))
            {
                _trackedHeroSelectViews.RemoveAt(i);
                continue;
            }
            MountHeroExcludeOverlaysOnView(view);
        }
    }

    /// <summary>同步排除名单到原版 PlayerPreferences.Data.HeroesExcludedFromRandom，使 HeroManager.SetRandomHero() 也天然一致。</summary>
    private static void SyncExcludedHeroesToPlayerPreferences()
    {
        try
        {
            var prefsType = GameInspector.FindTypeSafe("PlayerPreferences");
            var dataObj = prefsType?.GetProperty("Data", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (dataObj == null) return;
            var dictObj = dataObj.GetType().GetProperty("HeroesExcludedFromRandom", BindingFlags.Public | BindingFlags.Instance)?.GetValue(dataObj) as IDictionary;
            if (dictObj == null) return;

            bool enabled = BazaarLauncherPlugin.HeroRandomExclude?.Value == true;
            var excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (enabled)
            {
                var snap = CustomGameplayUI.Instance?.GetExcludedRandomHeroesSnapshot();
                if (snap != null)
                {
                    for (int i = 0; i < snap.Count; i++) excludedSet.Add(snap[i]);
                }
            }

            // 更新已有键并补齐新排除英雄；若全部英雄被排除则清空排除防止官方抽签空池
            var keys = new List<string>();
            foreach (DictionaryEntry kv in dictObj)
            {
                if (kv.Key is string k && !string.IsNullOrEmpty(k)) keys.Add(k);
            }
            foreach (var ex in excludedSet)
            {
                if (!keys.Exists(k => string.Equals(k, ex, StringComparison.OrdinalIgnoreCase)))
                {
                    keys.Add(ex);
                }
            }

            int allowedCount = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                if (!excludedSet.Contains(keys[i])) allowedCount++;
            }
            bool fallbackClearAll = keys.Count > 0 && allowedCount == 0;

            for (int i = 0; i < keys.Count; i++)
            {
                string k = keys[i];
                dictObj[k] = !fallbackClearAll && excludedSet.Contains(k);
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.SyncExcludedHeroesToPlayerPreferences", diagEx); }
    }

    private void MountHeroExcludeOverlaysOnView(object heroSelectView)
    {
        if (heroSelectView == null || _hsvHeroItemViewsField == null || _hivHeroProp == null) return;
        try
        {
            if (_hsvHeroItemViewsField.GetValue(heroSelectView) is not IList heroViews) return;
            bool featureEnabled = BazaarLauncherPlugin.HeroRandomExclude?.Value == true;
            var font = CustomGameplayUI.Instance?.GetActiveUiFont() ?? TMP_Settings.defaultFontAsset;

            for (int i = 0; i < heroViews.Count; i++)
            {
                if (heroViews[i] is not Component itemComp || itemComp == null) continue;
                string heroId = _hivHeroProp.GetValue(itemComp)?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(heroId) || string.Equals(heroId, "Common", StringComparison.OrdinalIgnoreCase)) continue;

                // 挂载右键监听（不影响左键选择英雄）
                var rightClick = itemComp.GetComponent<HeroExcludeRightClickHandler>() ?? itemComp.gameObject.AddComponent<HeroExcludeRightClickHandler>();
                rightClick.HeroId = heroId;

                const string badgeName = "BazaarHeroRandomExcludeBadge";
                Transform existing = itemComp.transform.Find(badgeName);
                bool isExcluded = CustomGameplayUI.Instance?.IsHeroExcludedFromRandom(heroId) == true;

                if (!featureEnabled)
                {
                    if (existing != null) existing.gameObject.SetActive(false);
                    continue;
                }

                GameObject badgeGo;
                if (existing == null)
                {
                    badgeGo = new GameObject(badgeName, typeof(RectTransform), typeof(Image), typeof(Button));
                    badgeGo.transform.SetParent(itemComp.transform, worldPositionStays: false);
                    badgeGo.layer = itemComp.gameObject.layer;

                    var brt = badgeGo.GetComponent<RectTransform>();
                    brt.anchorMin = new Vector2(1f, 1f);
                    brt.anchorMax = new Vector2(1f, 1f);
                    brt.pivot = new Vector2(1f, 1f);
                    brt.anchoredPosition = new Vector2(-4f, -4f);
                    brt.sizeDelta = new Vector2(36f, 20f);

                    var lblGo = new GameObject("Label", typeof(RectTransform));
                    lblGo.transform.SetParent(badgeGo.transform, false);
                    lblGo.layer = badgeGo.layer;
                    var lrt = lblGo.GetComponent<RectTransform>();
                    lrt.anchorMin = Vector2.zero;
                    lrt.anchorMax = Vector2.one;
                    lrt.offsetMin = Vector2.zero;
                    lrt.offsetMax = Vector2.zero;

                    var tmp = lblGo.AddComponent<TextMeshProUGUI>();
                    if (font != null) tmp.font = font;
                    tmp.fontSize = 11f;
                    tmp.fontStyle = FontStyles.Bold;
                    tmp.alignment = TextAlignmentOptions.Center;
                    tmp.textWrappingMode = TextWrappingModes.NoWrap;
                    tmp.raycastTarget = false;

                    string capturedHero = heroId;
                    badgeGo.GetComponent<Button>().onClick.AddListener(() =>
                    {
                        CustomGameplayUI.Instance?.ToggleHeroExcludedFromRandom(capturedHero);
                    });
                    _spawnedHeroExcludeBadges.Add(new WeakReference<GameObject>(badgeGo));
                }
                else
                {
                    badgeGo = existing.gameObject;
                    badgeGo.SetActive(true);
                }

                var bg = badgeGo.GetComponent<Image>();
                var text = badgeGo.GetComponentInChildren<TextMeshProUGUI>(true);
                if (bg != null)
                {
                    bg.color = isExcluded
                        ? new Color(0.60f, 0.14f, 0.16f, 0.94f)
                        : new Color(0.08f, 0.08f, 0.12f, 0.56f);
                }
                if (text != null)
                {
                    if (font != null && text.font != font) text.font = font;
                    text.text = isExcluded ? "排除" : "随机";
                    text.color = isExcluded ? NativeUguiFactory.ColGold : new Color(0.84f, 0.80f, 0.72f, 0.78f);
                }
            }
        }
        catch (Exception diagEx) { DiagLog.SwallowOnce("QoL.MountHeroExcludeOverlays", diagEx); }
    }

    private void CleanupHeroExcludeBadges()
    {
        for (int i = _spawnedHeroExcludeBadges.Count - 1; i >= 0; i--)
        {
            if (_spawnedHeroExcludeBadges[i].TryGetTarget(out var go) && go != null)
            {
                UnityEngine.Object.Destroy(go);
            }
        }
        _spawnedHeroExcludeBadges.Clear();

        for (int i = _trackedHeroSelectViews.Count - 1; i >= 0; i--)
        {
            if (_trackedHeroSelectViews[i].TryGetTarget(out var view) && view != null && _hsvHeroItemViewsField != null)
            {
                try
                {
                    if (_hsvHeroItemViewsField.GetValue(view) is IList heroViews)
                    {
                        for (int k = 0; k < heroViews.Count; k++)
                        {
                            if (heroViews[k] is Component itemComp && itemComp != null)
                            {
                                var rc = itemComp.GetComponent<HeroExcludeRightClickHandler>();
                                if (rc != null) UnityEngine.Object.Destroy(rc);
                            }
                        }
                    }
                }
                catch { }
            }
        }
        _trackedHeroSelectViews.Clear();
    }
}
