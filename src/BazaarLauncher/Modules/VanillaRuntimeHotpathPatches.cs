using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using DG.Tweening;
using HarmonyLib;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BazaarLauncher.Modules;

/// <summary>
/// 游戏本体（TheBazaarRuntime / BazaarGameClient / Coffee.SoftMaskForUGUI）核心热路径强类型零反射性能优化总控。
/// 严守两条红线：(1) 绝不引入新 Bug；(2) 绝不改变任何游戏玩法与逻辑还原度。
/// 自动探测 BazaarPerfPreloader 已落地的 IL 改写掩码与原生注入字段，做到零重复挂钩、独立运行自动兜底。
/// </summary>
public static partial class VanillaRuntimeHotpathPatches
{
    // ── BazaarPerfPreloader 功能位掩码契约（与 Preloader 保持完全一致） ──────────
    internal const int PreloaderFlagSoftMask = 1 << 0;
    internal const int PreloaderFlagGaussianBlur = 1 << 1;
    internal const int PreloaderFlagUIParticleSystem = 1 << 2;
    internal const int PreloaderFlagTournamentLock = 1 << 3;
    internal const int PreloaderFlagItemAttrCache = 1 << 4;
    internal const int PreloaderFlagItemEnchantmentCache = 1 << 5;
    internal const int PreloaderFlagNativeFields = 1 << 6;

    private static readonly object s_lifecycleLock = new();
    private static bool s_installed;
    private static Harmony s_harmony;
    private static ManualLogSource s_log;
    private static readonly List<(MethodBase Original, MethodInfo Patch)> s_appliedPatches = new();

    private static int s_preloaderMask;
    private static bool s_preloaderDetected;

    // ── 热路径异常节流日志（避免坏帧时日志风暴反拖垮主线程） ───────────────────────
    private static readonly Dictionary<string, int> s_errorLogCounts = new(StringComparer.Ordinal);
    private const int MaxErrorLogsPerKey = 3;

    // ── 共享零分配缓存：主相机与物理层掩码 ─────────────────────────────────────────
    private static Camera s_cachedMainCamera;
    private static int s_cachedSocketsMask = int.MinValue;
    private static int s_cachedInputMask = int.MinValue;

    // ── Preloader 注入原生字段高速访问器（直接 IL 字段引用，0 反射开销） ───────────
    internal static AccessTools.FieldRef<ItemController, bool> s_itemHoverDisplacedField;
    internal static AccessTools.FieldRef<ItemController, int> s_itemLastHintSectionField;
    internal static AccessTools.FieldRef<ItemController, int> s_itemLastHintSocketField;
    internal static AccessTools.FieldRef<ItemController, int> s_itemLastHintFrameField;
    internal static AccessTools.FieldRef<ItemController, int> s_itemInitGemMaskField;
    internal static AccessTools.FieldRef<TheBazaar.Game.CardFrames.ItemVisualsController, int> s_visualsLastEnchantmentField;
    internal static AccessTools.FieldRef<BoardManager, bool> s_boardTournamentSmCheckedField;
    internal static AccessTools.FieldRef<UnityEngine.UI.Extensions.UIParticleSystem, bool> s_uiParticleWasNonEmptyField;

    // ── Unity 6 ProfilerRecorder 低开销帧归因探针（默认关闭） ───────────────────────
    private static bool s_profilerProbeEnabled;
    private static ProfilerRecorder s_recMainThread;
    private static ProfilerRecorder s_recGcAlloc;
    private static ProfilerRecorder s_recPlayerLoop;
    private static ProfilerRecorder s_recCanvasBuildBatch;
    private static ProfilerRecorder s_recPhysicsSimulate;
    private static readonly StringBuilder s_probeSb = new(160);

    public static bool IsInstalled => s_installed;
    public static int DetectedPreloaderMask => s_preloaderMask;
    public static int AppliedPatchCount => s_appliedPatches.Count;

    /// <summary>
    /// 幂等安装全部强类型热路径补丁。每个子模块均以独立 try/catch 隔离，单一补丁失败绝不阻塞其余优化。
    /// </summary>
    public static void Install(Harmony harmony, ManualLogSource log, bool enableProfilerProbe = false)
    {
        if (harmony == null)
        {
            log?.LogWarning("[VanillaHotpath] Install skipped: harmony instance is null.");
            return;
        }

        lock (s_lifecycleLock)
        {
            s_log = log;
            if (s_installed)
            {
                SetProfilerProbeEnabled(enableProfilerProbe);
                return;
            }

            s_harmony = harmony;
            s_appliedPatches.Clear();
            s_errorLogCounts.Clear();

            // 1. 探测 Preloader 生效位掩码与原生注入字段
            DetectPreloaderState();

            // 2. DOTween 容量预扩容（避免拖拽/战斗连发时扩容卡顿与 GC）
            TryRunModule("DOTween.SetTweensCapacity", () =>
            {
                DOTween.SetTweensCapacity(500, 125);
            });

            // 3. 按子域依次安装强类型补丁（每项完全隔离）
            TryRunModule("DragAndHint", InstallDragAndHintPatches);
            TryRunModule("DataAndL10n", InstallDataAndL10nPatches);
            TryRunModule("CombatAndUi", InstallCombatAndUiPatches);
            TryRunModule("FallbacksAndEnv", InstallFallbacksAndEnvPatches);
            TryRunModule("ReplayAndWarmup", InstallReplayAndWarmupPatches);

            // 4. 挂载切场景轻量清理事件，防止长局跨场景残留实例 ID 缓存
            try
            {
                SceneManager.activeSceneChanged -= OnActiveSceneChanged;
                SceneManager.activeSceneChanged += OnActiveSceneChanged;
            }
            catch (Exception ex)
            {
                LogWarnOnce("SceneChangedHook", $"Failed to subscribe activeSceneChanged: {ex.Message}");
            }

            s_installed = true;
            SetProfilerProbeEnabled(enableProfilerProbe);

            s_log?.LogInfo(
                $"[VanillaHotpath] Installed {s_appliedPatches.Count} strongly-typed patches " +
                $"(PreloaderMask=0x{s_preloaderMask:X2}, NativeFields={(HasPreloaderFlag(PreloaderFlagNativeFields) ? "ON" : "Fallback")}, " +
                $"ProfilerProbe={(s_profilerProbeEnabled ? "ON" : "OFF")}).");
        }
    }

    /// <summary>
    /// 安全卸载本类安装的所有补丁、释放长连接/探针句柄并清理全部缓存。
    /// 仅移除本类登记的补丁，绝不干扰同一 Harmony 实例上其他模块的钩子。
    /// </summary>
    public static void Shutdown()
    {
        lock (s_lifecycleLock)
        {
            if (!s_installed)
            {
                SetProfilerProbeEnabled(false);
                return;
            }

            s_installed = false;

            try
            {
                SceneManager.activeSceneChanged -= OnActiveSceneChanged;
            }
            catch
            {
                // 卸载期忽略场景事件解绑异常
            }

            SetProfilerProbeEnabled(false);

            if (s_harmony != null)
            {
                for (int i = s_appliedPatches.Count - 1; i >= 0; i--)
                {
                    var (original, patch) = s_appliedPatches[i];
                    try
                    {
                        if (original != null && patch != null)
                        {
                            s_harmony.Unpatch(original, patch);
                        }
                    }
                    catch
                    {
                        // 单个补丁解绑失败不阻断其余清理
                    }
                }
            }

            s_appliedPatches.Clear();
            s_harmony = null;

            CleanupDragAndHintState();
            CleanupDataAndL10nState();
            CleanupCombatAndUiState();
            CleanupFallbacksAndEnvState();
            CleanupReplayAndWarmupState();

            s_cachedMainCamera = null;
            s_cachedSocketsMask = int.MinValue;
            s_cachedInputMask = int.MinValue;
        }
    }

    /// <summary>
    /// 启用或关闭基于 Unity 6 ProfilerRecorder 的低开销主线程帧归因探针（默认关闭，关闭态 0 开销）。
    /// </summary>
    public static void SetProfilerProbeEnabled(bool enabled)
    {
        lock (s_lifecycleLock)
        {
            if (enabled == s_profilerProbeEnabled)
            {
                return;
            }

            if (enabled)
            {
                StartProfilerRecorders();
                s_profilerProbeEnabled = true;
            }
            else
            {
                DisposeProfilerRecorders();
                s_profilerProbeEnabled = false;
            }
        }
    }

    /// <summary>
    /// 获取当前帧耗时归因摘要行，供性能诊断面板或日志输出使用。
    /// </summary>
    public static string GetProfilerSummaryLine()
    {
        if (!s_profilerProbeEnabled)
        {
            return "Probe[OFF]";
        }

        try
        {
            double mainMs = ReadRecorderMs(ref s_recMainThread);
            double loopMs = ReadRecorderMs(ref s_recPlayerLoop);
            double uiMs = ReadRecorderMs(ref s_recCanvasBuildBatch);
            double physMs = ReadRecorderMs(ref s_recPhysicsSimulate);
            double gcKb = ReadRecorderBytes(ref s_recGcAlloc) / 1024.0;

            lock (s_probeSb)
            {
                s_probeSb.Clear();
                s_probeSb.Append("Probe[ON]: Main=");
                AppendFixed1(s_probeSb, mainMs);
                s_probeSb.Append("ms | Loop=");
                AppendFixed1(s_probeSb, loopMs);
                s_probeSb.Append("ms | UI=");
                AppendFixed2(s_probeSb, uiMs);
                s_probeSb.Append("ms | Phys=");
                AppendFixed2(s_probeSb, physMs);
                s_probeSb.Append("ms | GC=");
                AppendFixed1(s_probeSb, gcKb);
                s_probeSb.Append("KB");
                return s_probeSb.ToString();
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(GetProfilerSummaryLine), ex);
            return "Probe[ERR]";
        }
    }

    // ── Preloader 契约自动探测 ─────────────────────────────────────────────────────

    internal static bool HasPreloaderFlag(int flag) => (s_preloaderMask & flag) == flag;

    private static void DetectPreloaderState()
    {
        if (s_preloaderDetected)
        {
            return;
        }

        int mask = 0;

        // 1. 探测 TheBazaarRuntime 与 Coffee.SoftMaskForUGUI 中的 __BazaarPerfPreloaderMarker.PatchedMask
        try
        {
            mask |= ReadMarkerMaskFromAssembly(typeof(BoardManager).Assembly);
        }
        catch (Exception ex)
        {
            LogWarnOnce("DetectMarkerRuntime", $"Failed to inspect TheBazaarRuntime marker: {ex.Message}");
        }

        try
        {
            mask |= ReadMarkerMaskFromAssembly(typeof(Coffee.UISoftMask.SoftMask).Assembly);
        }
        catch (Exception ex)
        {
            LogWarnOnce("DetectMarkerSoftMask", $"Failed to inspect Coffee.SoftMaskForUGUI marker: {ex.Message}");
        }

        // 2. 探测已加载程序集中的 BazaarPerfPreloader.PreloaderPatcher.AppliedMask（若存在）
        try
        {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                Assembly asm = loaded[i];
                string asmName = asm.GetName().Name;
                if (!string.Equals(asmName, "BazaarPerfPreloader", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Type patcherType = asm.GetType("BazaarPerfPreloader.PreloaderPatcher", throwOnError: false);
                if (patcherType != null)
                {
                    FieldInfo field = patcherType.GetField("AppliedMask", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (field != null && field.GetValue(null) is int appliedMask)
                    {
                        mask |= appliedMask;
                    }
                    else
                    {
                        PropertyInfo prop = patcherType.GetProperty("AppliedMask", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (prop != null && prop.GetValue(null) is int appliedMaskProp)
                        {
                            mask |= appliedMaskProp;
                        }
                    }
                }
                break;
            }
        }
        catch (Exception ex)
        {
            LogWarnOnce("DetectPreloaderAsm", $"Failed to inspect BazaarPerfPreloader assembly: {ex.Message}");
        }

        s_preloaderMask = mask;

        // 3. 绑定 Preloader 注入的原生字段（不存在时保持 null，自动走零反射 Dictionary 回退）
        s_itemHoverDisplacedField = TryBindFieldRef<ItemController, bool>("__bzPerfHoverDisplaced");
        s_itemLastHintSectionField = TryBindFieldRef<ItemController, int>("__bzPerfLastHintSection");
        s_itemLastHintSocketField = TryBindFieldRef<ItemController, int>("__bzPerfLastHintSocket");
        s_itemLastHintFrameField = TryBindFieldRef<ItemController, int>("__bzPerfLastHintFrame");
        s_itemInitGemMaskField = TryBindFieldRef<ItemController, int>("__bzPerfInitGemMask");
        s_visualsLastEnchantmentField = TryBindFieldRef<TheBazaar.Game.CardFrames.ItemVisualsController, int>("__bzPerfLastEnchantment");
        s_boardTournamentSmCheckedField = TryBindFieldRef<BoardManager, bool>("__bzPerfTournamentSmChecked");
        s_uiParticleWasNonEmptyField = TryBindFieldRef<UnityEngine.UI.Extensions.UIParticleSystem, bool>("__bzPerfWasNonEmpty");

        s_preloaderDetected = true;
    }

    private static int ReadMarkerMaskFromAssembly(Assembly asm)
    {
        if (asm == null)
        {
            return 0;
        }

        Type markerType = asm.GetType("__BazaarPerfPreloaderMarker", throwOnError: false);
        if (markerType == null)
        {
            return 0;
        }

        FieldInfo maskField = markerType.GetField("PatchedMask", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (maskField != null)
        {
            object val = maskField.IsLiteral ? maskField.GetRawConstantValue() : maskField.GetValue(null);
            if (val is int m)
            {
                return m;
            }
        }
        return 0;
    }

    internal static AccessTools.FieldRef<TInstance, TField> TryBindFieldRef<TInstance, TField>(string fieldName)
    {
        try
        {
            FieldInfo fi = AccessTools.Field(typeof(TInstance), fieldName);
            if (fi == null || fi.FieldType != typeof(TField))
            {
                return null;
            }
            return AccessTools.FieldRefAccess<TInstance, TField>(fi);
        }
        catch
        {
            return null;
        }
    }

    internal static TDelegate TryBindMethodDelegate<TDelegate>(Type declaringType, string methodName, Type[] parameters = null)
        where TDelegate : Delegate
    {
        try
        {
            MethodInfo mi = parameters != null
                ? AccessTools.Method(declaringType, methodName, parameters)
                : AccessTools.Method(declaringType, methodName);
            if (mi == null)
            {
                return null;
            }
            return AccessTools.MethodDelegate<TDelegate>(mi);
        }
        catch
        {
            return null;
        }
    }

    // ── 统一安全打补丁助手（自动追踪以供精确卸载） ─────────────────────────────────

    internal static bool PatchMethodSafe(
        MethodBase original,
        MethodInfo prefix = null,
        MethodInfo postfix = null,
        MethodInfo transpiler = null,
        MethodInfo finalizer = null,
        int priority = Priority.Normal,
        string label = null)
    {
        if (s_harmony == null || original == null)
        {
            if (!string.IsNullOrEmpty(label))
            {
                LogWarnOnce("MissingTarget:" + label, $"Target method not found for '{label}', skipped.");
            }
            return false;
        }

        try
        {
            HarmonyMethod hPrefix = prefix != null ? new HarmonyMethod(prefix) { priority = priority } : null;
            HarmonyMethod hPostfix = postfix != null ? new HarmonyMethod(postfix) { priority = priority } : null;
            HarmonyMethod hTranspiler = transpiler != null ? new HarmonyMethod(transpiler) { priority = priority } : null;
            HarmonyMethod hFinalizer = finalizer != null ? new HarmonyMethod(finalizer) { priority = priority } : null;

            s_harmony.Patch(original, prefix: hPrefix, postfix: hPostfix, transpiler: hTranspiler, finalizer: hFinalizer, ilmanipulator: null);

            if (prefix != null) s_appliedPatches.Add((original, prefix));
            if (postfix != null) s_appliedPatches.Add((original, postfix));
            if (transpiler != null) s_appliedPatches.Add((original, transpiler));
            if (finalizer != null) s_appliedPatches.Add((original, finalizer));
            return true;
        }
        catch (Exception ex)
        {
            LogWarnOnce("PatchFail:" + (label ?? original.Name), $"Failed to patch '{label ?? original.Name}': {ex.Message}");
            return false;
        }
    }

    internal static void TryRunModule(string moduleName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            s_log?.LogError($"[VanillaHotpath] Module '{moduleName}' failed to install: {ex}");
        }
    }

    // ── 共享零分配主相机 & LayerMask 缓存 ──────────────────────────────────────────

    internal static Camera GetCachedMainCamera()
    {
        Camera cam = s_cachedMainCamera;
        if (cam != null && cam.isActiveAndEnabled)
        {
            return cam;
        }

        cam = Camera.main;
        s_cachedMainCamera = cam;
        return cam;
    }

    internal static int GetCachedSocketsMask()
    {
        int mask = s_cachedSocketsMask;
        if (mask == int.MinValue)
        {
            mask = LayerMask.GetMask("Sockets");
            s_cachedSocketsMask = mask;
        }
        return mask;
    }

    internal static int GetCachedInputMask()
    {
        int mask = s_cachedInputMask;
        if (mask == int.MinValue)
        {
            mask = LayerMask.GetMask("Input");
            s_cachedInputMask = mask;
        }
        return mask;
    }

    // ── 场景切换统一复位 ───────────────────────────────────────────────────────────

    private static void OnActiveSceneChanged(Scene prev, Scene next)
    {
        s_cachedMainCamera = null;
        ResetDragAndHintTransientCaches();
        ResetCombatAndUiTransientCaches();
        ResetFallbacksTransientCaches();
        ResetReplayAndWarmupTransientCaches();
    }

    // ── ProfilerRecorder 管理 ──────────────────────────────────────────────────────

    private static void StartProfilerRecorders()
    {
        DisposeProfilerRecorders();
        s_recMainThread = TryStartRecorder(ProfilerCategory.Internal, "Main Thread");
        s_recPlayerLoop = TryStartRecorder(ProfilerCategory.Internal, "PlayerLoop");
        s_recCanvasBuildBatch = TryStartRecorder(ProfilerCategory.Gui, "Canvas.BuildBatch");
        if (!s_recCanvasBuildBatch.Valid)
        {
            s_recCanvasBuildBatch = TryStartRecorder(ProfilerCategory.Gui, "UI.Canvas.BuildBatch");
        }
        s_recPhysicsSimulate = TryStartRecorder(ProfilerCategory.Physics, "Physics.Simulate");
        s_recGcAlloc = TryStartRecorder(ProfilerCategory.Memory, "GC Allocated In Frame");
        if (!s_recGcAlloc.Valid)
        {
            s_recGcAlloc = TryStartRecorder(ProfilerCategory.Memory, "GC.Alloc");
        }
    }

    private static ProfilerRecorder TryStartRecorder(ProfilerCategory category, string statName)
    {
        try
        {
            ProfilerRecorder rec = ProfilerRecorder.StartNew(category, statName, capacity: 16);
            if (!rec.Valid)
            {
                rec.Dispose();
                return default;
            }
            return rec;
        }
        catch
        {
            return default;
        }
    }

    private static void DisposeProfilerRecorders()
    {
        SafeDisposeRecorder(ref s_recMainThread);
        SafeDisposeRecorder(ref s_recGcAlloc);
        SafeDisposeRecorder(ref s_recPlayerLoop);
        SafeDisposeRecorder(ref s_recCanvasBuildBatch);
        SafeDisposeRecorder(ref s_recPhysicsSimulate);
    }

    private static void SafeDisposeRecorder(ref ProfilerRecorder recorder)
    {
        try
        {
            if (recorder.Valid)
            {
                recorder.Dispose();
            }
        }
        catch
        {
            // 释放探针异常不影响游戏
        }
        recorder = default;
    }

    private static double ReadRecorderMs(ref ProfilerRecorder recorder)
    {
        if (!recorder.Valid || recorder.Count <= 0)
        {
            return 0.0;
        }

        // ProfilerRecorder 时间单位为纳秒
        return recorder.LastValue * 1e-6;
    }

    private static double ReadRecorderBytes(ref ProfilerRecorder recorder)
    {
        if (!recorder.Valid || recorder.Count <= 0)
        {
            return 0.0;
        }
        return recorder.LastValue;
    }

    private static void AppendFixed1(StringBuilder sb, double val)
    {
        if (val < 0)
        {
            sb.Append('-');
            val = -val;
        }
        long scaled = (long)Math.Round(val * 10.0);
        sb.Append(scaled / 10).Append('.').Append(scaled % 10);
    }

    private static void AppendFixed2(StringBuilder sb, double val)
    {
        if (val < 0)
        {
            sb.Append('-');
            val = -val;
        }
        long scaled = (long)Math.Round(val * 100.0);
        long frac = scaled % 100;
        sb.Append(scaled / 100).Append('.');
        if (frac < 10) sb.Append('0');
        sb.Append(frac);
    }

    // ── 节流诊断日志 ───────────────────────────────────────────────────────────────

    internal static void LogHookErrorThrottled(string key, Exception ex)
    {
        if (s_log == null) return;
        lock (s_errorLogCounts)
        {
            s_errorLogCounts.TryGetValue(key, out int count);
            if (count >= MaxErrorLogsPerKey) return;
            s_errorLogCounts[key] = count + 1;
        }
        s_log.LogWarning($"[VanillaHotpath] Exception in {key}: {ex.GetType().Name}: {ex.Message}");
    }

    internal static void LogWarnOnce(string key, string message)
    {
        if (s_log == null) return;
        lock (s_errorLogCounts)
        {
            if (s_errorLogCounts.ContainsKey(key)) return;
            s_errorLogCounts[key] = MaxErrorLogsPerKey;
        }
        s_log.LogWarning($"[VanillaHotpath] {message}");
    }

    internal static void LogInfo(string message)
    {
        s_log?.LogInfo($"[VanillaHotpath] {message}");
    }
}
