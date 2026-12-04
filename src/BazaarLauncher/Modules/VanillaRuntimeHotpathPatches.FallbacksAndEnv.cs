using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using Coffee.UISoftMask;
using FMODUnity;
using HarmonyLib;
using TheBazaar;
using TheBazaar.Game.CardFrames;
using TheBazaar.Managers;
using TheBazaar.QualityFramework;
using TheBazaar.Rendering;
using TheBazaar.Rendering.PostProcessing;
using TheBazaar.UI.Tournaments;
using UnityEngine;
using UnityEngine.CrashReportHandler;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
using UnityEngine.UI.Extensions;

namespace BazaarLauncher.Modules;

public static partial class VanillaRuntimeHotpathPatches
{
    // ── 1. SFXPlayer 缺失 FMOD Event 负缓存 ────────────────────────────────────────
    private static readonly ConcurrentDictionary<FMOD.GUID, byte> s_missingFmodEventGuids = new();
    private const int MaxMissingFmodGuidEntries = 4096;

    // ── 2. BoardManager.PlayRevealAnimations 同态告警去重 + AllowInteractionIgnoringSimHandlers 自锁修复 ──
    private static AccessTools.FieldRef<BoardManager, bool> s_bmCardsBeingDealtField;
    private static AccessTools.FieldRef<BoardManager, bool> s_bmCardsBeingSpawnedField;
    private static AccessTools.FieldRef<BoardManager, bool> s_bmLoadingCollectiblesField;
    private static AccessTools.FieldRef<BoardManager, bool> s_bmIsRevealingField;
    private static AccessTools.FieldRef<BoardManager, bool> s_bmSkipNextRevealField;
    private static AccessTools.FieldRef<BoardManager, EnchantManager> s_bmEnchantManagerField;
    private static Func<BoardManager, bool> s_bmBoardIsTransitioningGetter;
    private static int s_lastRevealWarnMask = -1;
    private static float s_lastRevealWarnTime = -100f;

    // ── 3. Preloader 缺失时的 5 项自动兜底访问器与回退容器 ──────────────────────────
    // 3a. SoftMask
    private static AccessTools.FieldRef<SoftMask, SoftMask> s_softMaskParentField;
    private static AccessTools.FieldRef<SoftMask, List<SoftMask>> s_softMaskChildrenField;
    private static AccessTools.FieldRef<SoftMask, bool> s_softMaskPartOfParentField;
    private static AccessTools.FieldRef<SoftMask, bool> s_softMaskIgnoreSelfGraphicField;

    // 3b. GaussianBlurRenderFeature
    private static AccessTools.FieldRef<GaussianBlurRenderFeature, GaussianBlurRenderPass> s_blurFeaturePassField;
    private static AccessTools.FieldRef<GaussianBlurRenderPass, GaussianBlurSettings> s_blurPassSettingsField;

    // 3c. UIParticleSystem
    private static AccessTools.FieldRef<UIParticleSystem, ParticleSystem> s_uipSystemField;
    private static AccessTools.FieldRef<UIParticleSystem, Material> s_uipCurrentMaterialField;
    private static AccessTools.FieldRef<UIParticleSystem, Texture> s_uipCurrentTextureField;
    private static Func<UIParticleSystem, bool> s_uipInitializeDelegate;
    private static readonly HashSet<int> s_uipWasNonEmptyFallback = new();

    // 3d. ItemVisualsController.ShowEnchantment
    private static readonly Dictionary<int, int> s_visualsLastEnchantFallback = new();

    // 3e. BoardManager.IsTournamentBoardActionLocked
    private static AccessTools.FieldRef<BoardManager, TournamentGameplayStateMachineController> s_bmTournamentSmField;
    private static readonly HashSet<int> s_bmTournamentCheckedFallback = new();

    private static void InstallFallbacksAndEnvPatches()
    {
        // 1. 关闭 CrashReportHandler 异常捕获（消除吞掉异常时触发全量托管栈/内存转储）
        TryRunModule("CrashReportHandler", () =>
        {
            CrashReportHandler.enableCaptureExceptions = false;
        });

        // 2. 阻止移动向帧率上限缩放器在 PC Windows 桌面误触发降帧（防 60 -> 5 FPS 阶梯掉帧）
        if (Application.platform == RuntimePlatform.WindowsPlayer)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(PerformanceFrameCappingScaler), nameof(PerformanceFrameCappingScaler.DecrementFPS), Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(PerfFrameCapDecrementFpsPrefix)),
                label: "Env.PerformanceFrameCappingScaler.DecrementFPS");
        }

        // 3. SFXPlayer.IsEventInLoadedBank 缺失 GUID 负缓存 + Bank 加载自动失效
        PatchMethodSafe(
            AccessTools.Method(typeof(SFXPlayer), nameof(SFXPlayer.IsEventInLoadedBank), new[] { typeof(EventReference) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(SfxIsEventInLoadedBankPrefix)),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(SfxIsEventInLoadedBankPostfix)),
            label: "Audio.SFXPlayer.IsEventInLoadedBank");

        var clearFmodCachePostfix = AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ClearFmodMissingEventCachePostfix));
        MethodInfo smLoadBank = AccessTools.Method(typeof(SoundManager), "LoadBank");
        if (smLoadBank != null)
        {
            PatchMethodSafe(smLoadBank, postfix: clearFmodCachePostfix, label: "Audio.SoundManager.LoadBank.Invalidate");
        }
        MethodInfo smLoadBankAsync = AccessTools.Method(typeof(SoundManager), "LoadBankAsync");
        if (smLoadBankAsync != null)
        {
            PatchMethodSafe(smLoadBankAsync, postfix: clearFmodCachePostfix, label: "Audio.SoundManager.LoadBankAsync.Invalidate");
        }
        MethodInfo fmodLoadBankTextAsset = AccessTools.Method(typeof(RuntimeManager), nameof(RuntimeManager.LoadBank), new[] { typeof(TextAsset), typeof(bool) });
        if (fmodLoadBankTextAsset != null)
        {
            PatchMethodSafe(fmodLoadBankTextAsset, postfix: clearFmodCachePostfix, label: "Audio.FMOD.RuntimeManager.LoadBank(TextAsset).Invalidate");
        }
        MethodInfo fmodLoadBankString = AccessTools.Method(typeof(RuntimeManager), nameof(RuntimeManager.LoadBank), new[] { typeof(string), typeof(bool) });
        if (fmodLoadBankString != null)
        {
            PatchMethodSafe(fmodLoadBankString, postfix: clearFmodCachePostfix, label: "Audio.FMOD.RuntimeManager.LoadBank(string).Invalidate");
        }

        // 4. BoardManager.PlayRevealAnimations 同态重复警告去重 + AllowInteractionIgnoringSimHandlers 10s 自锁死修复
        s_bmCardsBeingDealtField = TryBindFieldRef<BoardManager, bool>("_cardsBeingDealt");
        s_bmCardsBeingSpawnedField = TryBindFieldRef<BoardManager, bool>("_cardsBeingSpawned");
        s_bmLoadingCollectiblesField = TryBindFieldRef<BoardManager, bool>("_isLoadingCollectibles");
        s_bmIsRevealingField = TryBindFieldRef<BoardManager, bool>("_isRevealing");
        s_bmSkipNextRevealField = TryBindFieldRef<BoardManager, bool>("_skipNextReveal");
        s_bmEnchantManagerField = TryBindFieldRef<BoardManager, EnchantManager>("_enchantManager");
        s_bmBoardIsTransitioningGetter = TryCompileBoardIsTransitioningGetter();
        if (s_bmCardsBeingDealtField != null
            && s_bmCardsBeingSpawnedField != null
            && s_bmLoadingCollectiblesField != null
            && s_bmIsRevealingField != null
            && s_bmSkipNextRevealField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(BoardManager), nameof(BoardManager.PlayRevealAnimations), Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardPlayRevealAnimationsDedupePrefix)),
                label: "Log.BoardManager.PlayRevealAnimations.Dedupe");
        }

        if (s_bmCardsBeingDealtField != null
            && s_bmCardsBeingSpawnedField != null
            && s_bmIsRevealingField != null
            && s_bmEnchantManagerField != null
            && s_bmBoardIsTransitioningGetter != null)
        {
            PatchMethodSafe(
                AccessTools.PropertyGetter(typeof(BoardManager), nameof(BoardManager.AllowInteractionIgnoringSimHandlers)),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardAllowInteractionIgnoringSimHandlersPrefix)),
                label: "Fix.BoardManager.AllowInteractionIgnoringSimHandlers.NoSelfDeadlock");
        }

        // 5. 以下 5 项严格检测 BazaarPerfPreloader 掩码：仅当 Preloader 未生效时自动启 Harmony 兜底，绝不双重挂钩
        if (!HasPreloaderFlag(PreloaderFlagSoftMask))
        {
            InstallSoftMaskRaycastFallback();
        }
        if (!HasPreloaderFlag(PreloaderFlagGaussianBlur))
        {
            InstallGaussianBlurSkipFallback();
        }
        if (!HasPreloaderFlag(PreloaderFlagUIParticleSystem))
        {
            InstallUIParticleSystemFallback();
        }
        if (!HasPreloaderFlag(PreloaderFlagItemEnchantmentCache))
        {
            InstallItemVisualsEnchantmentFallback();
        }
        if (!HasPreloaderFlag(PreloaderFlagTournamentLock))
        {
            InstallTournamentLockCacheFallback();
        }
    }

    private static void ResetFallbacksTransientCaches()
    {
        s_missingFmodEventGuids.Clear();
        s_lastRevealWarnMask = -1;
        s_lastRevealWarnTime = -100f;
        s_uipWasNonEmptyFallback.Clear();
        s_visualsLastEnchantFallback.Clear();
        s_bmTournamentCheckedFallback.Clear();
    }

    private static void CleanupFallbacksAndEnvState()
    {
        ResetFallbacksTransientCaches();
    }

    // ── PC 降帧缩放器拦截 ──────────────────────────────────────────────────────────

    private static bool PerfFrameCapDecrementFpsPrefix() => false;

    // ── SFXPlayer 缺失事件负缓存实现 ───────────────────────────────────────────────

    private static bool SfxIsEventInLoadedBankPrefix(EventReference eventRef, ref bool __result)
    {
        if (eventRef.IsNull)
        {
            __result = false;
            return false;
        }

        if (s_missingFmodEventGuids.ContainsKey(eventRef.Guid))
        {
            __result = false;
            return false;
        }
        return true;
    }

    private static void SfxIsEventInLoadedBankPostfix(EventReference eventRef, bool __result)
    {
        if (!__result && !eventRef.IsNull)
        {
            if (s_missingFmodEventGuids.Count >= MaxMissingFmodGuidEntries)
            {
                s_missingFmodEventGuids.Clear();
            }
            s_missingFmodEventGuids[eventRef.Guid] = 1;
        }
    }

    private static void ClearFmodMissingEventCachePostfix()
    {
        s_missingFmodEventGuids.Clear();
    }

    // ── BoardManager.AllowInteractionIgnoringSimHandlers 原版 10s 自锁死修复 ───────
    // 原版 AllowInteractionIgnoringSimHandlers 误包含 && !AppState.SimHandlersProcessing（其内部检查 _gameStateHandler.IsProcessing），
    // 导致 GameStateHandler.HandleMessage 在 IsProcessing=true 时等待自身结束，每次局内 GameStateSync（含命令拒单对齐）必卡死满 10 秒超时。
    // AllowInteractionWithoutConnection 自身紧接仍会检查 !AppState.SimHandlersProcessing，故仅在 IgnoringSimHandlers 中去除该多余判断即可零副作用根治。

    private static Func<BoardManager, bool> TryCompileBoardIsTransitioningGetter()
    {
        FieldInfo btField = null;
        MethodInfo isTransGetter = null;
        try
        {
            btField = typeof(BoardManager).GetField("_boardTransition", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (btField == null) return null;
            isTransGetter = btField.FieldType
                .GetProperty("IsTransitioning", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetGetMethod(nonPublic: true);
            if (isTransGetter == null || isTransGetter.ReturnType != typeof(bool)) return null;

            var dm = new DynamicMethod(
                "Bazaar_GetBoardIsTransitioning",
                typeof(bool),
                new[] { typeof(BoardManager) },
                typeof(BoardManager).Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            Label retFalse = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, btField);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse_S, retFalse);
            il.Emit(OpCodes.Callvirt, isTransGetter);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(retFalse);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (Func<BoardManager, bool>)dm.CreateDelegate(typeof(Func<BoardManager, bool>));
        }
        catch
        {
            if (btField != null && isTransGetter != null)
            {
                return bm =>
                {
                    if (bm == null) return false;
                    object bt = btField.GetValue(bm);
                    return bt != null && isTransGetter.Invoke(bt, null) is bool b && b;
                };
            }
            return null;
        }
    }

    private static bool BoardAllowInteractionIgnoringSimHandlersPrefix(BoardManager __instance, ref bool __result)
    {
        try
        {
            if (__instance == null) return true;

            AppState currentState = AppState.CurrentState;
            EnchantManager enchantMgr = s_bmEnchantManagerField(__instance);

            if (__instance.IsInitialized
                && !s_bmCardsBeingDealtField(__instance)
                && !s_bmCardsBeingSpawnedField(__instance)
                && !__instance.StorageMoving
                && !__instance.IsBoardFlipped
                && !__instance.IsUpdatingBoard
                && !__instance.IsUpdatingSkillBoard
                && !__instance.isUpdatingPresentation
                && !s_bmBoardIsTransitioningGetter(__instance)
                && !s_bmIsRevealingField(__instance)
                && !AppState.IsWaitingForServerResponse
                && (currentState == null || (!currentState.IsCombatState() && !(currentState is ReplayState)))
                && !AppState.BlockInput
                && !CardController.IsAnyCardDragging
                && !__instance.HasCardsToReveal()
                && !(Data.TransitionOut?.IsProcessing ?? false)
                && !(Data.TransitionIn?.IsProcessing ?? false)
                && !(enchantMgr != null && enchantMgr.IsEnchanting))
            {
                __result = __instance.IsBoardPresentationReady();
                return false;
            }

            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BoardAllowInteractionIgnoringSimHandlersPrefix), ex);
            return true;
        }
    }

    // ── BoardManager.PlayRevealAnimations 告警去重实现 ─────────────────────────────

    private static bool BoardPlayRevealAnimationsDedupePrefix(BoardManager __instance, ref Task __result)
    {
        try
        {
            if (__instance == null) return true;
            if (Data.CardRemoval != null && Data.CardRemoval.HasCardsPendingRemoval())
            {
                __result = Task.CompletedTask;
                return false;
            }

            bool dealt = s_bmCardsBeingDealtField(__instance);
            bool spawned = s_bmCardsBeingSpawnedField(__instance);
            bool collectibles = s_bmLoadingCollectiblesField(__instance);
            bool revealing = s_bmIsRevealingField(__instance);

            if (dealt || spawned || collectibles || revealing)
            {
                if (!__instance.HasCardsToReveal())
                {
                    s_bmSkipNextRevealField(__instance) = false;
                    s_lastRevealWarnMask = -1;
                    __result = Task.CompletedTask;
                    return false;
                }

                int mask = (dealt ? 1 : 0) | (spawned ? 2 : 0) | (collectibles ? 4 : 0) | (revealing ? 8 : 0);
                float now = Time.unscaledTime;
                if (mask == s_lastRevealWarnMask && (now - s_lastRevealWarnTime) < 2.0f)
                {
                    // 2 秒内相同加载态的重复告警直接静默返回，与原版完全等价返回完成任务
                    __result = Task.CompletedTask;
                    return false;
                }

                s_lastRevealWarnMask = mask;
                s_lastRevealWarnTime = now;
                return true;
            }

            s_lastRevealWarnMask = -1;
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BoardPlayRevealAnimationsDedupePrefix), ex);
            return true;
        }
    }

    // ── Fallback 1: SoftMask.IsRaycastLocationValid 零 GPU ReadPixels ──────────────

    private static void InstallSoftMaskRaycastFallback()
    {
        s_softMaskParentField = TryBindFieldRef<SoftMask, SoftMask>("_parent");
        s_softMaskChildrenField = TryBindFieldRef<SoftMask, List<SoftMask>>("_children");
        s_softMaskPartOfParentField = TryBindFieldRef<SoftMask, bool>("m_PartOfParent");
        s_softMaskIgnoreSelfGraphicField = TryBindFieldRef<SoftMask, bool>("m_IgnoreSelfGraphic");

        if (s_softMaskParentField == null || s_softMaskChildrenField == null || s_softMaskPartOfParentField == null || s_softMaskIgnoreSelfGraphicField == null)
        {
            return;
        }

        PatchMethodSafe(
            AccessTools.Method(typeof(SoftMask), nameof(SoftMask.IsRaycastLocationValid), new[] { typeof(Vector2), typeof(Camera), typeof(Graphic), typeof(int[]) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(SoftMaskIsRaycastLocationValidFallbackPrefix)),
            label: "Fallback.SoftMask.IsRaycastLocationValid");
    }

    private static bool SoftMaskIsRaycastLocationValidFallbackPrefix(
        SoftMask __instance,
        Vector2 sp,
        Camera eventCamera,
        Graphic g,
        int[] interactions,
        ref bool __result)
    {
        try
        {
            if (__instance == null || !__instance.isActiveAndEnabled || (g == __instance.graphic && g != null && !g.raycastTarget))
            {
                __result = true;
                return false;
            }

            // 沿 _parent 链收集最多 4 层活跃 SoftMask（顶层在索引 0，与 Coffee.UISoftMask stencilDepth 0..3 对齐）
            SoftMask m0 = null, m1 = null, m2 = null, m3 = null;
            int count = 0;
            SoftMask cur = __instance;
            while (cur != null && count < 4)
            {
                if (count == 0) m0 = cur;
                else if (count == 1) m1 = cur;
                else if (count == 2) m2 = cur;
                else m3 = cur;
                count++;
                cur = s_softMaskParentField(cur);
            }

            // 倒序遍历（从根父级 depth=0 到当前层 depth=count-1），精确复现 0=忽略 / 1=Inside / 2=Outside 语义
            for (int depth = 0; depth < count; depth++)
            {
                int interaction = (interactions != null && depth < interactions.Length) ? interactions[depth] : 1;
                if (interaction == 0)
                {
                    continue;
                }

                int idxFromLeaf = count - 1 - depth;
                SoftMask layer = idxFromLeaf == 0 ? m0 : idxFromLeaf == 1 ? m1 : idxFromLeaf == 2 ? m2 : m3;
                if (layer == null || !layer.isActiveAndEnabled)
                {
                    continue;
                }

                bool inside = IsScreenPointInsideSoftMaskLayer(layer, sp, eventCamera);
                if (interaction == 2)
                {
                    // Outside 反转遮罩
                    if (inside)
                    {
                        __result = false;
                        return false;
                    }
                }
                else
                {
                    // Inside 标准遮罩
                    if (!inside)
                    {
                        __result = false;
                        return false;
                    }
                }
            }

            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SoftMaskIsRaycastLocationValidFallbackPrefix), ex);
            return true;
        }
    }

    private static bool IsScreenPointInsideSoftMaskLayer(SoftMask layer, Vector2 sp, Camera eventCamera)
    {
        if (!s_softMaskIgnoreSelfGraphicField(layer))
        {
            RectTransform rt = layer.rectTransform;
            if (rt != null && RectTransformUtility.RectangleContainsScreenPoint(rt, sp, eventCamera))
            {
                return true;
            }
        }

        // 支持 m_PartOfParent 子遮罩并集（与原版绘制进同一父级通道一致）
        List<SoftMask> children = s_softMaskChildrenField(layer);
        if (children != null)
        {
            for (int i = 0; i < children.Count; i++)
            {
                SoftMask child = children[i];
                if (child != null
                    && child.isActiveAndEnabled
                    && s_softMaskPartOfParentField(child)
                    && !s_softMaskIgnoreSelfGraphicField(child))
                {
                    RectTransform crt = child.rectTransform;
                    if (crt != null && RectTransformUtility.RectangleContainsScreenPoint(crt, sp, eventCamera))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // ── Fallback 2: GaussianBlurRenderFeature 模糊未激活时跳过 Enqueue 与 Color Copy ──

    private static void InstallGaussianBlurSkipFallback()
    {
        s_blurFeaturePassField = TryBindFieldRef<GaussianBlurRenderFeature, GaussianBlurRenderPass>("blurRenderPass");
        s_blurPassSettingsField = TryBindFieldRef<GaussianBlurRenderPass, GaussianBlurSettings>("blurSettings");
        if (s_blurFeaturePassField == null || s_blurPassSettingsField == null)
        {
            return;
        }

        PatchMethodSafe(
            AccessTools.Method(typeof(GaussianBlurRenderFeature), nameof(GaussianBlurRenderFeature.AddRenderPasses)),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(GaussianBlurFeatureSkipInactivePrefix)),
            label: "Fallback.GaussianBlurRenderFeature.AddRenderPasses");

        PatchMethodSafe(
            AccessTools.Method(typeof(GaussianBlurRenderFeature), nameof(GaussianBlurRenderFeature.SetupRenderPasses)),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(GaussianBlurFeatureSkipInactivePrefix)),
            label: "Fallback.GaussianBlurRenderFeature.SetupRenderPasses");
    }

    private static bool GaussianBlurFeatureSkipInactivePrefix(GaussianBlurRenderFeature __instance)
    {
        if (__instance == null) return true;
        GaussianBlurRenderPass pass = s_blurFeaturePassField(__instance);
        if (pass == null) return false;
        GaussianBlurSettings settings = s_blurPassSettingsField(pass);
        return settings != null && settings.IsActive();
    }

    // ── Fallback 3: UIParticleSystem 空闲跳过 + 仅 SetVerticesDirty ────────────────

    private static void InstallUIParticleSystemFallback()
    {
        s_uipSystemField = TryBindFieldRef<UIParticleSystem, ParticleSystem>("pSystem");
        s_uipCurrentMaterialField = TryBindFieldRef<UIParticleSystem, Material>("currentMaterial");
        s_uipCurrentTextureField = TryBindFieldRef<UIParticleSystem, Texture>("currentTexture");
        s_uipInitializeDelegate = TryBindMethodDelegate<Func<UIParticleSystem, bool>>(typeof(UIParticleSystem), "Initialize", Type.EmptyTypes);

        if (s_uipSystemField == null || s_uipCurrentMaterialField == null || s_uipCurrentTextureField == null || s_uipInitializeDelegate == null)
        {
            return;
        }

        PatchMethodSafe(
            AccessTools.Method(typeof(UIParticleSystem), "Update", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(UIParticleSystemUpdateFallbackPrefix)),
            label: "Fallback.UIParticleSystem.Update");

        PatchMethodSafe(
            AccessTools.Method(typeof(UIParticleSystem), "LateUpdate", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(UIParticleSystemLateUpdateFallbackPrefix)),
            label: "Fallback.UIParticleSystem.LateUpdate");
    }

    private static bool UIParticleSystemUpdateFallbackPrefix(UIParticleSystem __instance)
    {
        try
        {
            if (__instance == null || __instance.fixedTime || !Application.isPlaying) return false;
            TickUIParticleSystemFast(__instance);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(UIParticleSystemUpdateFallbackPrefix), ex);
            return true;
        }
    }

    private static bool UIParticleSystemLateUpdateFallbackPrefix(UIParticleSystem __instance)
    {
        try
        {
            if (__instance == null) return false;
            if (!Application.isPlaying)
            {
                __instance.SetVerticesDirty();
                return false;
            }

            if (__instance.fixedTime)
            {
                TickUIParticleSystemFast(__instance);
            }

            Material curMat = s_uipCurrentMaterialField(__instance);
            if (__instance.material != curMat)
            {
                s_uipSystemField(__instance) = null;
                s_uipInitializeDelegate(__instance);
            }
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(UIParticleSystemLateUpdateFallbackPrefix), ex);
            return true;
        }
    }

    private static void TickUIParticleSystemFast(UIParticleSystem uip)
    {
        ParticleSystem ps = s_uipSystemField(uip);
        if (ps == null) return;

        // 保留 Simulate 调用以 100% 兼容 startDelay / Burst / 低发射率 / playOnAwake=false 粒子系统（避免 Simulate 暂停态误杀）
        ps.Simulate(Time.unscaledDeltaTime, withChildren: false, restart: false, fixedTimeStep: true);

        if (ps.particleCount > 0)
        {
            if (s_uiParticleWasNonEmptyField != null)
            {
                s_uiParticleWasNonEmptyField(uip) = true;
            }
            else
            {
                s_uipWasNonEmptyFallback.Add(uip.GetInstanceID());
            }

            // 活跃粒子帧仅标脏顶点，彻底消除 SetAllDirty() 触发的 Canvas 布局与材质全量重建
            uip.SetVerticesDirty();
        }
        else
        {
            bool wasNonEmpty;
            if (s_uiParticleWasNonEmptyField != null)
            {
                ref bool f = ref s_uiParticleWasNonEmptyField(uip);
                wasNonEmpty = f;
                if (wasNonEmpty) f = false;
            }
            else
            {
                wasNonEmpty = s_uipWasNonEmptyFallback.Remove(uip.GetInstanceID());
            }

            if (wasNonEmpty)
            {
                // 从有粒子归零的首帧清空最后一次残留顶点，后续空帧 0 标脏
                uip.SetVerticesDirty();
            }
        }

        Material curMat = s_uipCurrentMaterialField(uip);
        Texture curTex = s_uipCurrentTextureField(uip);
        Material mat = uip.material;
        if ((curMat != null && curTex != curMat.mainTexture)
            || (mat != null && curMat != null && mat.shader != curMat.shader))
        {
            s_uipSystemField(uip) = null;
            s_uipInitializeDelegate(uip);
        }
    }

    // ── Fallback 4: ItemVisualsController.ShowEnchantment 材质关键字去重 ───────────

    private static void InstallItemVisualsEnchantmentFallback()
    {
        PatchMethodSafe(
            AccessTools.Method(typeof(ItemVisualsController), "ShowEnchantment", new[] { typeof(EEnchantmentType?) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsShowEnchantmentFallbackPrefix)),
            label: "Fallback.ItemVisualsController.ShowEnchantment");

        var resetEnchantPrefix = AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsResetEnchantCachePrefix));
        PatchMethodSafe(AccessTools.Method(typeof(ItemVisualsController), "SetCardFrameMaterial", new[] { typeof(Material), typeof(bool), typeof(EEnchantmentType?) }), prefix: resetEnchantPrefix, label: "Fallback.ItemVisualsController.SetCardFrameMaterial.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(ItemVisualsController), "ClearEnchantmentKeywords", Type.EmptyTypes), prefix: resetEnchantPrefix, label: "Fallback.ItemVisualsController.ClearEnchantmentKeywords.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(ItemVisualsController), "Cleanup", Type.EmptyTypes), prefix: resetEnchantPrefix, label: "Fallback.ItemVisualsController.Cleanup.Reset");
        PatchMethodSafe(AccessTools.Method(typeof(ItemVisualsController), "OnDestroy", Type.EmptyTypes), prefix: resetEnchantPrefix, label: "Fallback.ItemVisualsController.OnDestroy.Reset");
    }

    private static bool ItemVisualsShowEnchantmentFallbackPrefix(ItemVisualsController __instance, EEnchantmentType? enchantmentType)
    {
        if (__instance == null) return true;
        // 与 Preloader 契约对齐：0=未初始化/已清除，1=显式 null，(int)value + 2=具体附魔
        int encoded = enchantmentType.HasValue ? ((int)enchantmentType.Value + 2) : 1;

        if (s_visualsLastEnchantmentField != null)
        {
            ref int last = ref s_visualsLastEnchantmentField(__instance);
            if (last == encoded)
            {
                return false;
            }
            last = encoded;
            return true;
        }

        int id = __instance.GetInstanceID();
        if (s_visualsLastEnchantFallback.TryGetValue(id, out int prev) && prev == encoded)
        {
            return false;
        }
        s_visualsLastEnchantFallback[id] = encoded;
        return true;
    }

    private static void ItemVisualsResetEnchantCachePrefix(ItemVisualsController __instance)
    {
        if (__instance == null) return;
        if (s_visualsLastEnchantmentField != null)
        {
            s_visualsLastEnchantmentField(__instance) = 0;
        }
        else
        {
            s_visualsLastEnchantFallback.Remove(__instance.GetInstanceID());
        }
    }

    // ── Fallback 5: BoardManager.IsTournamentBoardActionLocked 初始化后负缓存 ──────

    private static void InstallTournamentLockCacheFallback()
    {
        s_bmTournamentSmField = TryBindFieldRef<BoardManager, TournamentGameplayStateMachineController>("_tournamentGameplayStateMachine");
        if (s_bmTournamentSmField == null) return;

        PatchMethodSafe(
            AccessTools.PropertyGetter(typeof(BoardManager), nameof(BoardManager.IsTournamentBoardActionLocked)),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardTournamentLockFallbackPrefix)),
            label: "Fallback.BoardManager.get_IsTournamentBoardActionLocked");

        MethodInfo onSpectateStarted = AccessTools.Method(typeof(BoardManager), "OnTournamentSpectateStarted");
        if (onSpectateStarted != null)
        {
            PatchMethodSafe(
                onSpectateStarted,
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardTournamentSpectateResetPrefix)),
                label: "Fallback.BoardManager.OnTournamentSpectateStarted.Reset");
        }
    }

    private static void BoardTournamentSpectateResetPrefix(BoardManager __instance)
    {
        if (__instance == null) return;
        if (s_boardTournamentSmCheckedField != null)
        {
            s_boardTournamentSmCheckedField(__instance) = false;
        }
        else
        {
            s_bmTournamentCheckedFallback.Remove(__instance.GetInstanceID());
        }
    }

    private static bool BoardTournamentLockFallbackPrefix(BoardManager __instance, ref bool __result)
    {
        if (__instance == null) return true;

        ref TournamentGameplayStateMachineController sm = ref s_bmTournamentSmField(__instance);
        if (sm != null)
        {
            __result = sm.IsBoardActionLocked;
            return false;
        }

        // 仅在 BoardManager.IsInitialized == true 之后才缓存负结果，100% 保留 Init() L808 锦标赛局动态挂载
        if (s_boardTournamentSmCheckedField != null)
        {
            if (s_boardTournamentSmCheckedField(__instance))
            {
                __result = false;
                return false;
            }

            __instance.TryGetComponent(out sm);
            if (__instance.IsInitialized)
            {
                s_boardTournamentSmCheckedField(__instance) = true;
            }
            __result = sm != null && sm.IsBoardActionLocked;
            return false;
        }

        int id = __instance.GetInstanceID();
        if (s_bmTournamentCheckedFallback.Contains(id))
        {
            __result = false;
            return false;
        }

        __instance.TryGetComponent(out sm);
        if (__instance.IsInitialized)
        {
            s_bmTournamentCheckedFallback.Add(id);
        }
        __result = sm != null && sm.IsBoardActionLocked;
        return false;
    }
}
