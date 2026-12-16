using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.TempoNet.Models;
using BazaarGameShared.TempoNet.Responses;
using BazaarLauncher.Core;
using Coffee.UISoftMask;
using FMOD.Studio;
using FMODUnity;
using HarmonyLib;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.Assets.Scripts.ScriptableObjectsScripts;
using TheBazaar.Game.CardFrames;
using TheBazaar.Managers;
using TheBazaar.QualityFramework;
using TheBazaar.Rendering;
using TheBazaar.Rendering.PostProcessing;
using TheBazaar.SequenceFramework.VisualSequences;
using TheBazaar.UI.Tournaments;
using UnityEngine;
using UnityEngine.CrashReportHandler;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
using UnityEngine.UI.Extensions;

namespace BazaarLauncher.Modules;

public static partial class VanillaRuntimeHotpathPatches
{
    // ── 1. SFXPlayer 缺失 FMOD Event 负缓存 ────────────────────────────────────────
    private static readonly ConcurrentDictionary<FMOD.GUID, byte> s_missingFmodEventGuids = new();
    private const int MaxMissingFmodGuidEntries = 4096;

    // ── 1b. AssetLoader.PoolObject 单池上限（防止无尽爬塔后期 VFX/飘字对象池无限膨胀，绝不触碰 InRun 资产缓存）──
    private const int MaxPooledObjectsPerKey = 24;
    private static AccessTools.FieldRef<AssetLoader, Dictionary<string, List<GameObject>>> s_assetLoaderPoolField;
    private static AccessTools.FieldRef<Poolable, AssetScope?> s_poolableScopeField;

    // ── 1c. ItemVisualsController.Update 按 cardFrameAnchor.hasChanged + 帧级相机缓存短路 ──
    private static AccessTools.FieldRef<ItemVisualsController, Transform> s_visFrameAnchorField;
    private static AccessTools.FieldRef<ItemVisualsController, Camera> s_visMainCamField;
    private static AccessTools.FieldRef<ItemVisualsController, bool> s_visBackVisibleField;
    private static AccessTools.FieldRef<ItemVisualsController, GameObject> s_visCurrentBackField;
    private static AccessTools.FieldRef<ItemVisualsController, GameObject> s_visCurrentFrameField;
    private static AccessTools.FieldRef<ItemVisualsController, Renderer> s_visIllustrationRendererField;
    private static AccessTools.FieldRef<ItemVisualsController, CardBackAssetDataSO> s_visCurrentCardBackAssetField;
    private static readonly Dictionary<int, int> s_visEvaluatedCamByInst = new(64);
    private static readonly Dictionary<int, int> s_visCardBackGenByInst = new(64);
    private static readonly Dictionary<int, CardBackAssetDataSO> s_visExpectedCardBackByInst = new(64);
    private static int s_visCamCheckFrame = -1;
    private static Camera s_visFrameCam;
    private static int s_visFrameCamId;
    private static Vector3 s_visFrameCamPos;
    private static bool s_visFrameCamMoved;

    // ── 1d. VOIdleHandler 零协程左键计时器（取消每次左键 Stop/StartCoroutine 与 WaitForSeconds 分配）──
    private static AccessTools.FieldRef<VOIdleHandler, float> s_voIdleTimeField;
    private static AccessTools.FieldRef<VOIdleHandler, bool> s_voIsRunningField;
    private static AccessTools.FieldRef<VOIdleHandler, bool> s_voIsHeroField;
    private static AccessTools.FieldRef<VOIdleHandler, Coroutine> s_voCoroutineField;
    private static Func<VOPlayer, FMOD.Studio.PLAYBACK_STATE> s_voGetPlaybackStateDelegate;
    private static Action<VOPlayer, bool> s_voPlayIdleDelegate;
    private static readonly Dictionary<int, float> s_voIdleDeadlines = new(8);
    internal static bool IsVoIdleTimerManaged { get; private set; }

    // ── 1e. T0-1 / T0-2 / T1-2 / T2-1 长局零粉卡防泄漏字段与复用缓冲 ──────────────────
    private static Action<AbilityVFX> s_abilityUnsubscribeDelegate;
    private static MethodInfo s_abilityOnImpactMi;
    private static MethodInfo s_abilityOnEndMi;
    private static MethodInfo s_abilityOnDirectorStoppedMi;
    private static FieldInfo s_abilityDirectorField;
    private static EventInfo s_directorStoppedEvent;
    private static AccessTools.FieldRef<Projectile, Action> s_projImpactField;
    private static AccessTools.FieldRef<Projectile, Action> s_projEndField;
    private static AccessTools.FieldRef<VFXManager, Dictionary<string, GameObject>> s_vfxMgrEmittersField;
    private static FieldInfo s_bazaarVfxMgrEmittersField;

    private static Type s_subscriptionMonitorType;
    private static FieldInfo s_subMonListenersField;
    private static readonly List<MonoBehaviour> s_subMonScratch = new(16);

    private static AccessTools.FieldRef<VOPlayer, EventInstance> s_voDialogueEventField;
    private static AccessTools.FieldRef<VOPlayer, GCHandle> s_voSelfHandleField;
    private static AccessTools.FieldRef<SFXPlayer, Dictionary<string, EventInstance>> s_sfxInstancesField;
    private static readonly List<string> s_sfxStoppedKeysScratch = new(32);

    private static FieldInfo s_combatEffectsByFrameField;
    private static FieldInfo s_combatTransformsByFrameField;
    private static FieldInfo s_combatTransformedCardsField;
    private static FieldInfo s_combatTravelTimeField;
    private static FieldInfo s_combatVfxOverridesField;
    private static FieldInfo s_gameNumberGosField;

    private static FieldInfo s_appStateCachedCombatSimField;
    private static FieldInfo s_appStateCachedGameSimField;
    private static FieldInfo s_appStateCachedRunInitField;
    private static FieldInfo s_appStateCombatSimHandlerField;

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

    // ── 1f. VersionShow 左下角版本号水印与安卓端 1:1 统一 ─────────────────────────
    private static AccessTools.FieldRef<VersionShow, TMPro.TextMeshProUGUI> s_versionShowLabelField;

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

        // 2b. 统一 PC 端左下角版本水印为与安卓端一致的 `Version: <PluginVersion>`（仅改 UI 文本，绝不改 Application.version）
        s_versionShowLabelField ??= TryBindFieldRef<VersionShow, TMPro.TextMeshProUGUI>("versionLabel");
        PatchMethodSafe(
            AccessTools.Method(typeof(VersionShow), "BuildVersionLabel", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VersionShowBuildLabelPostfix)),
            priority: Priority.Last,
            label: "Env.VersionShow.BuildVersionLabel");
        TryRunModule("VersionShow.RefreshInitial", RefreshActiveVersionShowLabels);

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

        // 6. AssetLoader.PoolObject 单池上限保护（上限 24，绝不触碰 _assetCache / InRun 缓存回收禁区）
        InstallAssetLoaderPoolCapPatch();

        // 7. ItemVisualsController.Update 按 cardFrameAnchor.hasChanged 与帧级相机位姿短路
        InstallItemVisualsUpdateThrottlePatch();

        // 8. SFXPlayer 移除每次播放音效的无效 GetComponent<Rigidbody>() 调用
        InstallSfxPlayerNoRigidbodyTranspilers();

        // 9. VOIdleHandler 取消每次左键重建协程与 WaitForSeconds 分配（与 QoLConvenienceModule 静音开关完全协同）
        InstallVoIdleHandlerNoCoroutinePatches();

        // 10. Bug 2 同源守卫：重连直进 LootState 且无 EncounterController 时熔断 60Hz ShowEncounterCarpet / UpdateEncounterVisualization 刷错风暴
        InstallLootStateEmptyEncounterCarpetGuardPatches();

        // 11. #120 长局零粉卡防泄漏全套件（T0-1 AbilityVFX 委托雪球 / T0-2 SubscriptionMonitor / T1-2 VOPlayer FMOD / T2-1 CombatSimHandler & GameNumber）
        InstallLongSessionAntiLeakPatches();
    }

    private static void ResetFallbacksTransientCaches()
    {
        s_missingFmodEventGuids.Clear();
        s_lastRevealWarnMask = -1;
        s_lastRevealWarnTime = -100f;
        s_uipWasNonEmptyFallback.Clear();
        s_visualsLastEnchantFallback.Clear();
        s_bmTournamentCheckedFallback.Clear();
        s_visEvaluatedCamByInst.Clear();
        s_visCardBackGenByInst.Clear();
        s_visExpectedCardBackByInst.Clear();
        s_visCamCheckFrame = -1;
        s_visFrameCam = null;
        s_visFrameCamId = 0;
        s_visFrameCamMoved = true;
        s_voIdleDeadlines.Clear();
    }

    private static void CleanupFallbacksAndEnvState()
    {
        IsVoIdleTimerManaged = false;
        ResetFallbacksTransientCaches();
    }

    // ── PC 降帧缩放器拦截 ──────────────────────────────────────────────────────────

    private static bool PerfFrameCapDecrementFpsPrefix()
        => !(BazaarLauncherPlugin.FrameRatePriority?.Value ?? true);

    // ── PC 左下角版本号水印统一（对齐安卓 Version: 16.7，保留第三方 | 后缀）──────

    private static void VersionShowBuildLabelPostfix(VersionShow __instance)
    {
        ApplyUnifiedVersionWatermark(__instance);
    }

    private static void RefreshActiveVersionShowLabels()
    {
        var shows = UnityEngine.Object.FindObjectsByType<VersionShow>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        if (shows == null || shows.Length == 0) return;
        for (int i = 0; i < shows.Length; i++)
            ApplyUnifiedVersionWatermark(shows[i]);
    }

    private static void ApplyUnifiedVersionWatermark(VersionShow show)
    {
        if (show == null || s_versionShowLabelField == null) return;
        try
        {
            var label = s_versionShowLabelField(show);
            if (label == null) return;
            label.text = ClientLifecycleDecisionMath.FormatUnifiedPcVersionWatermark(
                label.text,
                BazaarLauncherPlugin.PluginVersion);
        }
        catch { }
    }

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

    // ── 6. AssetLoader.PoolObject 单池上限（24）防止无尽爬塔后期 VFX/飘字对象池无限膨胀 ──

    private static void InstallAssetLoaderPoolCapPatch()
    {
        s_assetLoaderPoolField = TryBindFieldRef<AssetLoader, Dictionary<string, List<GameObject>>>("assetPool");
        s_poolableScopeField = TryBindFieldRef<Poolable, AssetScope?>("Scope");
        if (s_assetLoaderPoolField == null || s_poolableScopeField == null) return;

        PatchMethodSafe(
            AccessTools.Method(typeof(AssetLoader), "PoolObject", new[] { typeof(GameObject) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(AssetLoaderPoolObjectCapPrefix)),
            label: "Mem.AssetLoader.PoolObject.Cap24");
    }

    private static bool AssetLoaderPoolObjectCapPrefix(AssetLoader __instance, GameObject go)
    {
        try
        {
            if (__instance == null || go == null) return false;
            Poolable poolable = go.GetComponent<Poolable>();
            if (poolable == null || poolable.InPool) return false;

            Dictionary<string, List<GameObject>> pool = s_assetLoaderPoolField(__instance);
            if (pool == null) return true;

            AssetScope scope = s_poolableScopeField(poolable) ?? __instance.CurrentScope;
            string scopedKey = ((int)scope).ToString() + ":" + poolable.AddressableGuidOrAddress;
            if (!pool.TryGetValue(scopedKey, out List<GameObject> bucket) || bucket == null || bucket.Count < MaxPooledObjectsPerKey)
            {
                return true;
            }

            // 达到上限时先就地清理已被 Unity 销毁的死引用，避免空槽误占配额
            for (int i = bucket.Count - 1; i >= 0; i--)
            {
                if (!bucket[i])
                {
                    int last = bucket.Count - 1;
                    bucket[i] = bucket[last];
                    bucket.RemoveAt(last);
                }
            }

            if (bucket.Count < MaxPooledObjectsPerKey)
            {
                return true;
            }

            // 仅销毁超出单池上限的溢出闲置实例，绝不触碰 _assetCache 与 InRun 资产句柄
            UnityEngine.Object.Destroy(go);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(AssetLoaderPoolObjectCapPrefix), ex);
            return true;
        }
    }

    // ── 7. ItemVisualsController.Update 按 cardFrameAnchor.hasChanged 与帧级相机缓存短路 ──
    // 反编译核验：原版 Update() 仅执行 cardFrameAnchor.IsFacingCamera(currentMainCamera, Vector3.up) 切换卡背激活态，
    // 与闪卡材质、视差控制器及拖拽动画均完全解耦；且全原版 0 处读取 transform.hasChanged。

    private static void InstallItemVisualsUpdateThrottlePatch()
    {
        s_visFrameAnchorField = TryBindFieldRef<ItemVisualsController, Transform>("cardFrameAnchor");
        s_visMainCamField = TryBindFieldRef<ItemVisualsController, Camera>("currentMainCamera");
        s_visBackVisibleField = TryBindFieldRef<ItemVisualsController, bool>("_backVisible");
        s_visCurrentBackField = TryBindFieldRef<ItemVisualsController, GameObject>("currentBack");
        s_visCurrentFrameField = TryBindFieldRef<ItemVisualsController, GameObject>("currentFrame");
        s_visIllustrationRendererField = TryBindFieldRef<ItemVisualsController, Renderer>("cardIllustrationRenderer");
        s_visCurrentCardBackAssetField = TryBindFieldRef<ItemVisualsController, CardBackAssetDataSO>("currentCardBackAsset");

        // Wave 2 卡背与全 Loadout 槽位统一收口：
        // 1) 修复原版 ItemController.Setup(Card) 在 PVPCombatState/ReplayState 不分 Owner 盲传敌方 Loadout 的缺陷；
        //    声明 Priority.High 严格排在 CustomContentVisualModule(Priority.Normal) 之前，零冲突共享钩子。
        PatchMethodSafe(
            AccessTools.Method(typeof(ItemVisualsController), nameof(ItemVisualsController.Setup), new[] { typeof(Card), typeof(BazaarCollectionLoadout) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsSetupCardOwnerLoadoutPrefix)),
            priority: Priority.High,
            label: "Fix.ItemVisualsController.Setup(Card).OwnerLoadoutRouting");

        // 2) 修复原版 Data.UpdateOpponentCollectibles() 漏同步 carpetId（及 toyId/albumId）与旧版 Id!=ItemId 错配导致敌方藏品全退回默认。
        PatchMethodSafe(
            AccessTools.Method(typeof(Data), nameof(Data.UpdateOpponentCollectibles), Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(DataUpdateOpponentCollectiblesPostfix)),
            label: "Fix.Data.UpdateOpponentCollectibles.AllLoadoutSlots");

        if (s_visFrameAnchorField == null || s_visMainCamField == null || s_visBackVisibleField == null || s_visCurrentBackField == null)
        {
            return;
        }

        PatchMethodSafe(
            AccessTools.Method(typeof(ItemVisualsController), "Update", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsUpdateFastPrefix)),
            label: "Render.ItemVisualsController.Update.HasChangedShortCircuit");

        // 修复 B002 + Wave 2 卡背层同步/非 Poolable 孤儿清理/并发代际守卫：
        // 挂钩 SetCardback 与 Setup(Material) 完成回调，第一时间按相机朝向同步 currentBack.SetActive(!facingCamera) 与渲染 Layer，
        // 并对 17/48 套无 Poolable 组件的官方卡背执行旧节点脱离销毁，彻底根除孤儿堆积与异步竞态串图。
        PatchMethodSafe(
            AccessTools.Method(typeof(ItemVisualsController), nameof(ItemVisualsController.SetCardback), new[] { typeof(CardBackAssetDataSO) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsSetCardbackPrefix)),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsSetCardbackPostfix)),
            label: "Render.ItemVisualsController.SetCardback.SyncVisibility");

        PatchMethodSafe(
            AccessTools.Method(
                typeof(ItemVisualsController),
                nameof(ItemVisualsController.Setup),
                new[] { typeof(Material), typeof(ETier), typeof(CardBackAssetDataSO), typeof(bool), typeof(EEnchantmentType?) }),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsSetupMaterialSyncBackPostfix)),
            label: "Render.ItemVisualsController.Setup(Material).SyncBackVisibility");

        PatchMethodSafe(
            AccessTools.Method(typeof(ItemVisualsController), "Cleanup", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsCleanupResetStatePostfix)),
            label: "Render.ItemVisualsController.Cleanup.ResetFacingCache");

        PatchMethodSafe(
            AccessTools.Method(typeof(ItemVisualsController), "OnDestroy", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(ItemVisualsOnDestroyCleanupPostfix)),
            label: "Render.ItemVisualsController.OnDestroy.ResetFacingCache");
    }

    private static void ItemVisualsSetupCardOwnerLoadoutPrefix(Card card, ref BazaarCollectionLoadout loadout)
    {
        try
        {
            if (card == null) return;
            var run = Data.Run;
            bool isPlayerOwned = run?.Player != null && ReferenceEquals(card.Owner, run.Player);
            bool isOpponentOwned = run?.Opponent != null && ReferenceEquals(card.Owner, run.Opponent);
            var pvpOppLoadout = Data.SimPvpOpponent?.PlayerLoadout;
            bool useOpponentLoadout = ClientLifecycleDecisionMath.ShouldUseOpponentCardBackLoadout(
                isPlayerOwned,
                isOpponentOwned,
                pvpOppLoadout != null);
            loadout = useOpponentLoadout ? pvpOppLoadout : null;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetupCardOwnerLoadoutPrefix), ex);
        }
    }

    private static void DataUpdateOpponentCollectiblesPostfix()
    {
        try
        {
            var opp = Data.SimPvpOpponent;
            var loadout = opp?.PlayerLoadout;
            if (loadout == null) return;

            var collectibles = opp.PlayerCollection;
            if (collectibles == null)
            {
                // 补齐原版 Data.UpdateOpponentCollectibles 在 PlayerCollection==null 时漏清空的 3 个槽位
                loadout.carpetId = string.Empty;
                loadout.toyId = string.Empty;
                loadout.albumId = string.Empty;
                return;
            }

            var pairs = new List<(string InstanceId, string ItemId)>(collectibles.Count);
            for (int i = 0; i < collectibles.Count; i++)
            {
                var entry = collectibles[i];
                if (entry == null) continue;
                pairs.Add((entry.Id.ToString("N"), entry.ItemId.ToString("N")));
            }

            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var existing = CollectionManager._opponentCollectibles;
            if (existing != null)
            {
                foreach (var kv in existing)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                    {
                        merged[kv.Key] = kv.Value;
                    }
                }
            }

            string ReconcileSlot(string rawSlotId)
            {
                if (string.IsNullOrWhiteSpace(rawSlotId)) return string.Empty;
                string resolved = ClientLifecycleDecisionMath.ResolveOpponentCollectibleAddressableId(rawSlotId, pairs);
                if (string.IsNullOrEmpty(resolved))
                {
                    // 清洗历史非法非 GUID 伪串（如 "default_cardback_bazaar" / "default_board_*" / "default_carpet_*"）
                    return string.Empty;
                }
                merged[rawSlotId] = resolved;
                string normKey = ClientLifecycleDecisionMath.TryNormalizeStrictCollectibleGuid(rawSlotId);
                if (!string.IsNullOrEmpty(normKey))
                {
                    merged[normKey] = resolved;
                }
                return normKey.Length > 0 ? normKey : rawSlotId;
            }

            loadout.boardId = ReconcileSlot(loadout.boardId);
            loadout.carpetId = ReconcileSlot(loadout.carpetId);
            loadout.cardBackId = ReconcileSlot(loadout.cardBackId);
            loadout.stashId = ReconcileSlot(loadout.stashId);
            loadout.bankId = ReconcileSlot(loadout.bankId);
            loadout.toyId = ReconcileSlot(loadout.toyId);
            loadout.albumId = ReconcileSlot(loadout.albumId);

            if (loadout.heroSkinIds != null)
            {
                for (int i = 0; i < loadout.heroSkinIds.Length; i++)
                {
                    loadout.heroSkinIds[i] = ReconcileSlot(loadout.heroSkinIds[i]);
                }
            }
            if (loadout.cardSkinIds != null)
            {
                for (int i = 0; i < loadout.cardSkinIds.Length; i++)
                {
                    loadout.cardSkinIds[i] = ReconcileSlot(loadout.cardSkinIds[i]);
                }
            }

            CollectionManager.RegisterOpponentCollectibles(merged);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(DataUpdateOpponentCollectiblesPostfix), ex);
        }
    }

    private static void SetGameObjectLayerRecursive(GameObject root, int targetLayer)
    {
        if (root == null || targetLayer < 0 || targetLayer > 31) return;
        root.layer = targetLayer;
        Transform tr = root.transform;
        int childCount = tr.childCount;
        for (int i = 0; i < childCount; i++)
        {
            Transform child = tr.GetChild(i);
            if (child != null)
            {
                SetGameObjectLayerRecursive(child.gameObject, targetLayer);
            }
        }
    }

    private static void SweepOrphanedCardBackChildren(ItemVisualsController ivc)
    {
        if (ivc == null || s_visFrameAnchorField == null) return;
        Transform anchor = s_visFrameAnchorField(ivc);
        if (anchor == null) return;
        GameObject curBack = s_visCurrentBackField != null ? s_visCurrentBackField(ivc) : null;
        GameObject curFrame = s_visCurrentFrameField != null ? s_visCurrentFrameField(ivc) : null;
        for (int i = anchor.childCount - 1; i >= 0; i--)
        {
            Transform child = anchor.GetChild(i);
            if (child == null) continue;
            GameObject cgo = child.gameObject;
            if (ReferenceEquals(cgo, curBack) || ReferenceEquals(cgo, curFrame)) continue;
            string cname = cgo.name;
            if (string.IsNullOrEmpty(cname) || !cname.StartsWith("CardBack_", StringComparison.OrdinalIgnoreCase)) continue;
            if (cgo.GetComponent<Poolable>() != null)
            {
                cgo.PoolObject();
            }
            else
            {
                cgo.SetActive(false);
                child.SetParent(null, false);
                UnityEngine.Object.Destroy(cgo);
            }
        }
    }

    private static void RefreshVisualsCameraStateForFrame()
    {
        int frame = Time.frameCount;
        if (frame == s_visCamCheckFrame) return;
        s_visCamCheckFrame = frame;

        Camera cam = GetCachedMainCamera();
        if (cam == null)
        {
            s_visFrameCam = null;
            s_visFrameCamId = 0;
            s_visFrameCamMoved = true;
            return;
        }

        int camId = cam.GetInstanceID();
        Vector3 pos = cam.transform.position;
        bool moved = camId != s_visFrameCamId || (pos - s_visFrameCamPos).sqrMagnitude > 1e-6f;
        s_visFrameCam = cam;
        s_visFrameCamId = camId;
        s_visFrameCamPos = pos;
        s_visFrameCamMoved = moved;
    }

    private static bool ItemVisualsUpdateFastPrefix(ItemVisualsController __instance)
    {
        try
        {
            if (__instance == null) return false;

            RefreshVisualsCameraStateForFrame();
            Camera cam = s_visFrameCam;
            if (cam == null) return false;

            Transform anchor = s_visFrameAnchorField(__instance);
            if (anchor == null) return false;

            int instId = __instance.GetInstanceID();
            int camId = s_visFrameCamId;

            // B002 根治：仅当 currentBack 已就绪且实际 activeSelf 与 _backVisible 一致时才允许走短路缓存；
            // 若 currentBack 尚未加载完成（null）或刚异步落盘但仍保持激活态（activeSelf != _backVisible），必须放行立即同步！
            GameObject currentBack = s_visCurrentBackField(__instance);
            ref bool backVisible = ref s_visBackVisibleField(__instance);
            bool backStateSynced = currentBack != null && currentBack.activeSelf == backVisible;

            if (!s_visFrameCamMoved
                && !anchor.hasChanged
                && backStateSynced
                && s_visEvaluatedCamByInst.TryGetValue(instId, out int lastCamId)
                && lastCamId == camId)
            {
                return false;
            }

            s_visMainCamField(__instance) = cam;

            // 等价于 cardFrameAnchor.IsFacingCamera(cam, Vector3.up)，省去重复 camera.transform.position 桥接与开方归一化
            Vector3 toCam = s_visFrameCamPos - anchor.position;
            bool facingCamera = Vector3.Dot(anchor.up, toCam) >= 0f;
            bool wantBackVisible = !facingCamera;

            if (backVisible != wantBackVisible)
            {
                backVisible = wantBackVisible;
                if (currentBack != null)
                {
                    currentBack.SetActive(wantBackVisible);
                }
            }
            else if (currentBack != null && currentBack.activeSelf != wantBackVisible)
            {
                // 异步 SetCardback 完成时 _backVisible 已先行翻转为 false，直接纠偏 currentBack 防止卡背永久遮挡正面
                currentBack.SetActive(wantBackVisible);
            }

            anchor.hasChanged = false;
            if (currentBack != null)
            {
                if (s_visEvaluatedCamByInst.Count > 512)
                {
                    s_visEvaluatedCamByInst.Clear();
                }
                s_visEvaluatedCamByInst[instId] = camId;
            }
            else
            {
                s_visEvaluatedCamByInst.Remove(instId);
            }
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsUpdateFastPrefix), ex);
            return true;
        }
    }

    internal static void SyncItemVisualsCardBackNow(ItemVisualsController ivc)
    {
        if (ivc == null || s_visFrameAnchorField == null || s_visBackVisibleField == null || s_visCurrentBackField == null)
        {
            return;
        }

        try
        {
            int instId = ivc.GetInstanceID();
            s_visEvaluatedCamByInst.Remove(instId);

            GameObject currentBack = s_visCurrentBackField(ivc);
            if (currentBack == null) return;

            Transform anchor = s_visFrameAnchorField(ivc);
            // Wave 2：补齐原版 SetCardback 缺失的 Layer 递归同步（对齐 SetCardTierAsset L132-133，防 48 套 Layer=0 卡背与 UI/AboveBoard 相机脱节）
            Renderer artRenderer = s_visIllustrationRendererField != null ? s_visIllustrationRendererField(ivc) : null;
            int targetLayer = artRenderer != null
                ? artRenderer.gameObject.layer
                : (anchor != null ? anchor.gameObject.layer : ObjectLayers.uiLayer);
            if (currentBack.layer != targetLayer)
            {
                SetGameObjectLayerRecursive(currentBack, targetLayer);
            }

            Camera cam = GetCachedMainCamera() ?? (s_visMainCamField != null ? s_visMainCamField(ivc) : null);
            if (anchor == null || cam == null)
            {
                bool expected = s_visBackVisibleField(ivc);
                if (currentBack.activeSelf != expected)
                {
                    currentBack.SetActive(expected);
                }
                return;
            }

            Vector3 toCam = cam.transform.position - anchor.position;
            bool facingCamera = Vector3.Dot(anchor.up, toCam) >= 0f;
            bool wantBackVisible = !facingCamera;
            s_visBackVisibleField(ivc) = wantBackVisible;
            if (currentBack.activeSelf != wantBackVisible)
            {
                currentBack.SetActive(wantBackVisible);
            }
            anchor.hasChanged = true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SyncItemVisualsCardBackNow), ex);
        }
    }

    private static int NextItemVisualsCardBackGen(ItemVisualsController ivc)
    {
        if (ivc == null) return 0;
        int instId = ivc.GetInstanceID();
        if (s_visCardBackGenByInst.Count > 512)
        {
            s_visCardBackGenByInst.Clear();
        }
        s_visCardBackGenByInst.TryGetValue(instId, out int cur);
        int next = unchecked(cur + 1);
        s_visCardBackGenByInst[instId] = next;
        return next;
    }

    private struct SetCardbackHookState
    {
        public int Gen;
        public CardBackAssetDataSO RequestedAsset;
    }

    private static void ItemVisualsSetCardbackPrefix(
        ItemVisualsController __instance,
        CardBackAssetDataSO cardBackAsset,
        out SetCardbackHookState __state)
    {
        __state = default;
        if (__instance == null) return;
        int instId = __instance.GetInstanceID();
        s_visEvaluatedCamByInst.Remove(instId);
        int gen = NextItemVisualsCardBackGen(__instance);
        __state = new SetCardbackHookState { Gen = gen, RequestedAsset = cardBackAsset };

        if (s_visExpectedCardBackByInst.Count > 512)
        {
            s_visExpectedCardBackByInst.Clear();
        }
        s_visExpectedCardBackByInst[instId] = cardBackAsset;

        // 48 套官方卡背中 17 套无 Poolable 组件（含 CardBack_Tinyfication / CardBack_StelleKite）：
        // 替换不同卡背前若旧 currentBack 无 Poolable，原版 PoolObject() 会空转将其永久遗留在 cardFrameAnchor 下；
        // 此处提前安全脱离并销毁，彻底杜绝池化复用卡背孤儿堆积。
        try
        {
            if (s_visCurrentBackField != null && s_visCurrentCardBackAssetField != null)
            {
                CardBackAssetDataSO prevAsset = s_visCurrentCardBackAssetField(__instance);
                GameObject prevBack = s_visCurrentBackField(__instance);
                if (prevBack != null && prevAsset != cardBackAsset && prevBack.GetComponent<Poolable>() == null)
                {
                    prevBack.SetActive(false);
                    prevBack.transform.SetParent(null, false);
                    UnityEngine.Object.Destroy(prevBack);
                    s_visCurrentBackField(__instance) = null;
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetCardbackPrefix), ex);
        }
    }

    private static void ItemVisualsSetCardbackPostfix(
        ItemVisualsController __instance,
        SetCardbackHookState __state,
        ref Task __result)
    {
        if (__instance == null || __result == null) return;
        if (__result.IsCompleted)
        {
            SweepOrphanedCardBackChildren(__instance);
            SyncItemVisualsCardBackNow(__instance);
            return;
        }
        __result = FinalizeSetCardbackVisibilityAsync(__instance, __result, __state.Gen, __state.RequestedAsset);
    }

    private static async Task FinalizeSetCardbackVisibilityAsync(
        ItemVisualsController ivc,
        Task innerTask,
        int expectedGen,
        CardBackAssetDataSO requestedAsset)
    {
        await innerTask;
        if (ivc == null) return;

        int instId = ivc.GetInstanceID();
        if (s_visCardBackGenByInst.TryGetValue(instId, out int latestGen) && latestGen != expectedGen)
        {
            // 实例在异步加载期间已被 Cleanup 归池或被新一次 SetCardback 取代：
            // 1) 若已非激活归池：确保旧卡背不误留激活遮挡；
            // 2) 若已激活并期待新卡背且被迟到旧异步结果覆写了 currentBack：清扫旧节点并触发一次受控重设。
            GameObject staleBack = s_visCurrentBackField != null ? s_visCurrentBackField(ivc) : null;
            if (!ivc.gameObject.activeInHierarchy)
            {
                if (staleBack != null)
                {
                    staleBack.SetActive(false);
                }
                s_visEvaluatedCamByInst.Remove(instId);
                return;
            }

            if (s_visExpectedCardBackByInst.TryGetValue(instId, out var latestWant)
                && latestWant != null
                && latestWant != requestedAsset)
            {
                SweepOrphanedCardBackChildren(ivc);
                if (staleBack != null)
                {
                    if (staleBack.GetComponent<Poolable>() != null)
                    {
                        staleBack.PoolObject();
                    }
                    else
                    {
                        staleBack.SetActive(false);
                        staleBack.transform.SetParent(null, false);
                        UnityEngine.Object.Destroy(staleBack);
                    }
                    s_visCurrentBackField(ivc) = null;
                }
                if (s_visCurrentCardBackAssetField != null)
                {
                    s_visCurrentCardBackAssetField(ivc) = null;
                }
                s_visEvaluatedCamByInst.Remove(instId);
                await ivc.SetCardback(latestWant);
                return;
            }

            s_visEvaluatedCamByInst.Remove(instId);
            return;
        }

        SweepOrphanedCardBackChildren(ivc);
        SyncItemVisualsCardBackNow(ivc);
    }

    private static void ItemVisualsSetupMaterialSyncBackPostfix(ItemVisualsController __instance, ref Task __result)
    {
        if (__instance == null || __result == null) return;
        if (__result.IsCompleted)
        {
            SyncItemVisualsCardBackNow(__instance);
            return;
        }
        __result = FinalizeSetupMaterialBackSyncAsync(__instance, __result);
    }

    private static async Task FinalizeSetupMaterialBackSyncAsync(ItemVisualsController ivc, Task innerTask)
    {
        await innerTask;
        if (ivc != null)
        {
            SyncItemVisualsCardBackNow(ivc);
        }
    }

    private static void ItemVisualsCleanupResetStatePostfix(ItemVisualsController __instance)
    {
        if (__instance == null) return;
        int instId = __instance.GetInstanceID();
        s_visEvaluatedCamByInst.Remove(instId);
        s_visExpectedCardBackByInst.Remove(instId);
        NextItemVisualsCardBackGen(__instance);
        SweepOrphanedCardBackChildren(__instance);

        // 修复原版 Cleanup 漏重置 _backVisible 与卡背激活态导致对象池复用后卡背残留错乱
        if (s_visBackVisibleField != null)
        {
            s_visBackVisibleField(__instance) = true;
        }
        if (s_visCurrentBackField != null)
        {
            GameObject curBack = s_visCurrentBackField(__instance);
            if (curBack != null && curBack.activeSelf)
            {
                curBack.SetActive(false);
            }
        }
        if (s_visFrameAnchorField != null)
        {
            Transform anchor = s_visFrameAnchorField(__instance);
            if (anchor != null)
            {
                anchor.hasChanged = true;
            }
        }
    }

    private static void ItemVisualsOnDestroyCleanupPostfix(ItemVisualsController __instance)
    {
        if (__instance == null) return;
        int instId = __instance.GetInstanceID();
        s_visEvaluatedCamByInst.Remove(instId);
        s_visCardBackGenByInst.Remove(instId);
        s_visExpectedCardBackByInst.Remove(instId);
    }

    // ── 8. SFXPlayer 移除每播音效的无效 GetComponent<Rigidbody>() ──────────────────

    private static void InstallSfxPlayerNoRigidbodyTranspilers()
    {
        MethodInfo transpiler = AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(SfxPlayerStripGetRigidbodyTranspiler));
        if (transpiler == null) return;

        var targets = new (string Name, Type[] Params, string Label)[]
        {
            ("PlayOneShotSfx", new[] { typeof(EventReference), typeof(GameObject), typeof(string), typeof(float) }, "Audio.SFXPlayer.PlayOneShotSfx(float).NoRb"),
            ("PlayOneShotSfx", new[] { typeof(EventReference), typeof(GameObject), typeof(string), typeof(string) }, "Audio.SFXPlayer.PlayOneShotSfx(string).NoRb"),
            ("PlaySfxInternal", new[] { typeof(EventReference), typeof(FMOD.Studio.EventInstance), typeof(GameObject), typeof(string) }, "Audio.SFXPlayer.PlaySfxInternal(4).NoRb"),
            ("PlaySfxInternal", new[] { typeof(EventReference), typeof(FMOD.Studio.EventInstance), typeof(GameObject), typeof(string), typeof(float), typeof(string) }, "Audio.SFXPlayer.PlaySfxInternal(float).NoRb"),
            ("PlaySfxInternal", new[] { typeof(EventReference), typeof(FMOD.Studio.EventInstance), typeof(GameObject), typeof(string), typeof(string), typeof(string) }, "Audio.SFXPlayer.PlaySfxInternal(string).NoRb"),
        };

        for (int i = 0; i < targets.Length; i++)
        {
            MethodInfo mi = AccessTools.Method(typeof(SFXPlayer), targets[i].Name, targets[i].Params);
            if (mi != null)
            {
                PatchMethodSafe(mi, transpiler: transpiler, label: targets[i].Label);
            }
        }
    }

    private static IEnumerable<CodeInstruction> SfxPlayerStripGetRigidbodyTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        for (int i = 0; i < list.Count; i++)
        {
            var ins = list[i];
            if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call)
                && ins.operand is MethodInfo mi
                && mi.Name == "GetComponent"
                && mi.IsGenericMethod
                && mi.GetParameters().Length == 0)
            {
                Type[] genArgs = mi.GetGenericArguments();
                if (genArgs.Length == 1 && genArgs[0] == typeof(Rigidbody))
                {
                    // 原栈顶为 GameObject；原地改 Pop + 插入 Ldnull（向 AttachInstanceToGameObject 传入 null Rigidbody），100% 栈平衡并保留跳转标签
                    ins.opcode = OpCodes.Pop;
                    ins.operand = null;
                    list.Insert(i + 1, new CodeInstruction(OpCodes.Ldnull));
                    i++;
                }
            }
        }
        return list;
    }

    // ── 9. VOIdleHandler 取消每次左键 Stop/StartCoroutine 重建协程 ─────────────────

    private static void InstallVoIdleHandlerNoCoroutinePatches()
    {
        s_voIdleTimeField = TryBindFieldRef<VOIdleHandler, float>("IdleTime");
        s_voIsRunningField = TryBindFieldRef<VOIdleHandler, bool>("IsCoroutineRunning");
        s_voIsHeroField = TryBindFieldRef<VOIdleHandler, bool>("IsHero");
        s_voCoroutineField = TryBindFieldRef<VOIdleHandler, Coroutine>("idleTimerCoroutine");

        if (s_voIdleTimeField == null || s_voIsRunningField == null || s_voIsHeroField == null || s_voCoroutineField == null)
        {
            return;
        }

        // 编译零分配委托绑定原版 internal VOPlayer.GetVOPlaybackState() 与 PlayVO(bool, AudioHookType.OnIdle, empty)
        MethodInfo getPlaybackMi = AccessTools.Method(typeof(VOPlayer), "GetVOPlaybackState", Type.EmptyTypes);
        MethodInfo playVoMi = AccessTools.Method(typeof(VOPlayer), "PlayVO");
        Type hookEnumType = typeof(CardAudio).GetNestedType("AudioHookType", BindingFlags.NonPublic | BindingFlags.Public);
        if (getPlaybackMi == null || playVoMi == null || hookEnumType == null)
        {
            return;
        }

        try
        {
            s_voGetPlaybackStateDelegate = (Func<VOPlayer, FMOD.Studio.PLAYBACK_STATE>)Delegate.CreateDelegate(
                typeof(Func<VOPlayer, FMOD.Studio.PLAYBACK_STATE>), getPlaybackMi);

            object onIdleValue = Enum.Parse(hookEnumType, "OnIdle");
            ParameterInfo[] playParams = playVoMi.GetParameters();
            var playerParam = Expression.Parameter(typeof(VOPlayer), "player");
            var isHeroParam = Expression.Parameter(typeof(bool), "isHero");

            var callArgs = new List<Expression>(playParams.Length)
            {
                isHeroParam,
                Expression.Constant(onIdleValue, hookEnumType),
            };
            for (int i = 2; i < playParams.Length; i++)
            {
                Type pt = playParams[i].ParameterType;
                object defaultVal = pt.IsArray ? Array.CreateInstance(pt.GetElementType(), 0) : null;
                callArgs.Add(Expression.Constant(defaultVal, pt));
            }
            var callExpr = Expression.Call(playerParam, playVoMi, callArgs);
            s_voPlayIdleDelegate = Expression.Lambda<Action<VOPlayer, bool>>(callExpr, playerParam, isHeroParam).Compile();
        }
        catch (Exception ex)
        {
            LogWarnOnce("VOIdle.BindDelegates", $"VOPlayer internal delegate binding failed: {ex.Message}");
            return;
        }

        // 统一使用 Priority.LowerThanNormal，确保 QoLConvenienceModule 的 MuteIdleVoice(STFU) 开关始终优先裁决
        bool okUpdate = PatchMethodSafe(
            AccessTools.Method(typeof(VOIdleHandler), "Update", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoIdleUpdateNoCoroutinePrefix)),
            priority: Priority.LowerThanNormal,
            label: "Audio.VOIdleHandler.Update.NoCoroutine");

        bool okStart = PatchMethodSafe(
            AccessTools.Method(typeof(VOIdleHandler), "StartIdleTimer", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoIdleStartTimerNoCoroutinePrefix)),
            priority: Priority.LowerThanNormal,
            label: "Audio.VOIdleHandler.StartIdleTimer.NoCoroutine");

        bool okStop = PatchMethodSafe(
            AccessTools.Method(typeof(VOIdleHandler), "StopIdleTimer", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoIdleStopTimerNoCoroutinePrefix)),
            priority: Priority.LowerThanNormal,
            label: "Audio.VOIdleHandler.StopIdleTimer.NoCoroutine");

        bool okReset = PatchMethodSafe(
            AccessTools.Method(typeof(VOIdleHandler), "ResetIdleTimer", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoIdleResetTimerNoCoroutinePrefix)),
            priority: Priority.LowerThanNormal,
            label: "Audio.VOIdleHandler.ResetIdleTimer.NoCoroutine");

        PatchMethodSafe(
            AccessTools.Method(typeof(VOIdleHandler), "OnDestroy", Type.EmptyTypes),
            postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoIdleOnDestroyPostfix)),
            label: "Audio.VOIdleHandler.OnDestroy.Cleanup");

        IsVoIdleTimerManaged = okUpdate && okStart && okStop && okReset;
    }

    private static float GetSafeVoIdleInterval(VOIdleHandler handler)
    {
        float t = s_voIdleTimeField(handler);
        return t > 0.1f ? t : 30f;
    }

    private static bool VoIdleStartTimerNoCoroutinePrefix(VOIdleHandler __instance)
    {
        try
        {
            if (__instance == null) return false;
            Coroutine existing = s_voCoroutineField(__instance);
            if (existing != null)
            {
                __instance.StopCoroutine(existing);
                s_voCoroutineField(__instance) = null;
            }
            s_voIdleDeadlines[__instance.GetInstanceID()] = Time.time + GetSafeVoIdleInterval(__instance);
            s_voIsRunningField(__instance) = true;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(VoIdleStartTimerNoCoroutinePrefix), ex);
            return true;
        }
    }

    private static bool VoIdleStopTimerNoCoroutinePrefix(VOIdleHandler __instance)
    {
        try
        {
            if (__instance == null) return false;
            s_voIdleDeadlines.Remove(__instance.GetInstanceID());
            Coroutine existing = s_voCoroutineField(__instance);
            if (existing != null)
            {
                __instance.StopCoroutine(existing);
                s_voCoroutineField(__instance) = null;
            }
            s_voIsRunningField(__instance) = false;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(VoIdleStopTimerNoCoroutinePrefix), ex);
            return true;
        }
    }

    private static bool VoIdleResetTimerNoCoroutinePrefix(VOIdleHandler __instance)
    {
        try
        {
            if (__instance == null) return false;
            s_voIdleDeadlines[__instance.GetInstanceID()] = Time.time + GetSafeVoIdleInterval(__instance);
            s_voIsRunningField(__instance) = true;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(VoIdleResetTimerNoCoroutinePrefix), ex);
            return true;
        }
    }

    private static bool VoIdleUpdateNoCoroutinePrefix(VOIdleHandler __instance)
    {
        try
        {
            if (__instance == null || !s_voIsRunningField(__instance)) return false;

            bool primaryPressed = (Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame)
                || (Touchscreen.current != null && Touchscreen.current.primaryTouch.press.wasPressedThisFrame);

            int id = __instance.GetInstanceID();
            float now = Time.time;
            float interval = GetSafeVoIdleInterval(__instance);

            if (primaryPressed)
            {
                s_voIdleDeadlines[id] = now + interval;
                return false;
            }

            if (!s_voIdleDeadlines.TryGetValue(id, out float due))
            {
                s_voIdleDeadlines[id] = now + interval;
                return false;
            }

            if (now >= due)
            {
                s_voIdleDeadlines[id] = now + interval;
                if (BazaarLauncherPlugin.MuteIdleVoice?.Value != true)
                {
                    SoundManager sm = Services.Get<SoundManager>();
                    if (sm != null && sm.VOPlayer != null && s_voGetPlaybackStateDelegate(sm.VOPlayer) != FMOD.Studio.PLAYBACK_STATE.PLAYING)
                    {
                        s_voPlayIdleDelegate(sm.VOPlayer, s_voIsHeroField(__instance));
                    }
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(VoIdleUpdateNoCoroutinePrefix), ex);
            return true;
        }
    }

    private static void VoIdleOnDestroyPostfix(VOIdleHandler __instance)
    {
        if (__instance != null)
        {
            s_voIdleDeadlines.Remove(__instance.GetInstanceID());
        }
    }

    // ── 10. 重连直进 LootState 无 EncounterController 时熔断 60Hz 刷错风暴 ──────────

    private static void InstallLootStateEmptyEncounterCarpetGuardPatches()
    {
        PatchMethodSafe(
            AccessTools.Method(typeof(TransitionInComponent), "ShowEncounterCarpet", Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(LootShowEncounterCarpetGuardPrefix)),
            label: "Fix.LootState.TransitionInComponent.ShowEncounterCarpet.NullEncounterGuard");

        PatchMethodSafe(
            AccessTools.Method(typeof(BoardManager), nameof(BoardManager.UpdateEncounterVisualization), Type.EmptyTypes),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(BoardUpdateEncounterVisGuardPrefix)),
            label: "Fix.LootState.BoardManager.UpdateEncounterVisualization.NullEncounterGuard");
    }

    /// <summary>
    /// 零 LINQ 分配判定当前是否存在可用 EncounterController（与原版 BoardManager.UpdateEncounterVisualization 语义等价）。
    /// 正常击杀进战利品时 Data.CurrentEncounterController 非空，O(1) 立即放行；仅在重连直进 LootState 缺失遭遇控制器时返回 false。
    /// </summary>
    private static bool HasResolvableEncounterController()
    {
        if (Data.CurrentEncounterController != null)
        {
            return true;
        }

        Guid? encounterId = Data.CurrentEncounterId;
        var entities = Data.Entities;
        var lookup = Data.CardAndSkillLookup;
        if (!encounterId.HasValue || entities == null || lookup == null)
        {
            return false;
        }

        Guid targetId = encounterId.Value;
        foreach (var kv in entities)
        {
            var card = kv.Value;
            if (card != null && card.TemplateId == targetId)
            {
                if (lookup.GetCardController(card) is EncounterController ec && ec != null)
                {
                    return true;
                }
                break;
            }
        }
        return false;
    }

    private static bool LootShowEncounterCarpetGuardPrefix()
    {
        try
        {
            var curState = Data.CurrentState;
            if (curState != null && curState.StateName == ERunState.Loot && !HasResolvableEncounterController())
            {
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(LootShowEncounterCarpetGuardPrefix), ex);
            return true;
        }
    }

    private static bool BoardUpdateEncounterVisGuardPrefix(ref Task __result)
    {
        try
        {
            var curState = Data.CurrentState;
            if (curState != null && curState.StateName == ERunState.Loot && !HasResolvableEncounterController())
            {
                __result = Task.CompletedTask;
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BoardUpdateEncounterVisGuardPrefix), ex);
            return true;
        }
    }

    // ── 11. #120 长局/多局「越玩越卡」零粉卡防泄漏补丁（T0-1 / T0-2 / T1-2 / T2-1 + T1-1 断根） ──

    private static void InstallLongSessionAntiLeakPatches()
    {
        // T0-1：AbilityVFX 委托去重、emitter != null 禁订 OnProjectileEnd、Play 早退退订并归池独立弹体
        MethodInfo unsubMi = AccessTools.Method(typeof(AbilityVFX), "UnsubscribeEvents", Type.EmptyTypes);
        s_abilityOnImpactMi = AccessTools.Method(typeof(AbilityVFX), "OnProjectileImpact", Type.EmptyTypes);
        s_abilityOnEndMi = AccessTools.Method(typeof(AbilityVFX), "OnProjectileEnd", Type.EmptyTypes);
        s_abilityOnDirectorStoppedMi = AccessTools.Method(typeof(AbilityVFX), "OnPlayableDirectorStopped");
        s_abilityDirectorField = AccessTools.Field(typeof(AbilityVFX), "playableDirector");
        s_directorStoppedEvent = s_abilityDirectorField?.FieldType?.GetEvent("stopped", BindingFlags.Public | BindingFlags.Instance);
        s_projImpactField = TryBindFieldRef<Projectile, Action>("OnProjectileImpact");
        s_projEndField = TryBindFieldRef<Projectile, Action>("OnProjectileEnd");
        s_vfxMgrEmittersField = TryBindFieldRef<VFXManager, Dictionary<string, GameObject>>("emitters");
        Type bazaarVfxMgrType = AccessTools.TypeByName("TheBazaar.BazaarVFXManager");
        s_bazaarVfxMgrEmittersField = bazaarVfxMgrType?.GetField("emitters", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        if (unsubMi != null && s_abilityOnImpactMi != null && s_abilityOnEndMi != null)
        {
            try
            {
                s_abilityUnsubscribeDelegate = (Action<AbilityVFX>)Delegate.CreateDelegate(typeof(Action<AbilityVFX>), unsubMi);
                PatchMethodSafe(
                    AccessTools.Method(typeof(AbilityVFX), "SubscribeEvents", Type.EmptyTypes),
                    prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(AbilityVfxSubscribeEventsSafePrefix)),
                    label: "Leak.T0_1.AbilityVFX.SubscribeEvents.NoSnowball");

                PatchMethodSafe(
                    AccessTools.Method(typeof(AbilityVFX), "Play", Type.EmptyTypes),
                    prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(AbilityVfxPlayActiveGuardPrefix)),
                    postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(AbilityVfxPlayEarlyReturnPostfix)),
                    label: "Leak.T0_1.AbilityVFX.Play.EarlyReturnCleanup");
            }
            catch (Exception ex)
            {
                LogWarnOnce("Leak.T0_1.Bind", $"AbilityVFX anti-leak bind failed: {ex.Message}");
            }
        }

        // T0-1 + T2-1：战后 CombatSimHandler.UnsubscribeFromEvents（HandleMessage finally 必经）清空 Emitter Projectile 委托与战斗临时字典
        Type combatSimHandlerType = typeof(AppState).Assembly.GetType("TheBazaar.CombatSimHandler")
            ?? AccessTools.TypeByName("TheBazaar.CombatSimHandler");
        if (combatSimHandlerType != null)
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            s_combatEffectsByFrameField = combatSimHandlerType.GetField("_effectsByFrame", anyInst);
            s_combatTransformsByFrameField = combatSimHandlerType.GetField("_transformsByFrame", anyInst);
            s_combatTransformedCardsField = combatSimHandlerType.GetField("_transformedCards", anyInst);
            s_combatTravelTimeField = combatSimHandlerType.GetField("_travelTimeByCard", anyInst);
            s_combatVfxOverridesField = combatSimHandlerType.GetField("_vfxOverrides", anyInst);

            MethodInfo combatUnsubMi = AccessTools.Method(combatSimHandlerType, "UnsubscribeFromEvents", Type.EmptyTypes);
            if (combatUnsubMi != null)
            {
                PatchMethodSafe(
                    combatUnsubMi,
                    postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CombatSimHandlerAfterCombatPostfix)),
                    label: "Leak.T0_1_T2_1.CombatSimHandler.PostCombatSweep");
            }
        }

        // T0-2：CardController.Cleanup（基类覆盖 ItemController / EncounterController / SocketEffectController / SkillController）清空池化 GO 的 SubscriptionMonitor.listeners
        s_subscriptionMonitorType = typeof(Data).Assembly.GetType("TheBazaar.SubscriptionMonitor")
            ?? AccessTools.TypeByName("TheBazaar.SubscriptionMonitor");
        s_subMonListenersField = s_subscriptionMonitorType?.GetField("listeners", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (s_subscriptionMonitorType != null && s_subMonListenersField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(CardController), nameof(CardController.Cleanup), Type.EmptyTypes),
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(CardControllerCleanupSubscriptionMonitorPostfix)),
                label: "Leak.T0_2.CardController.Cleanup.ClearSubscriptionMonitor");
        }

        // T1-2：VOPlayer.PlayVO 释放被覆写的旧 FMOD EventInstance 并补齐新实例缺失的 setUserData
        s_voDialogueEventField = TryBindFieldRef<VOPlayer, EventInstance>("DialogueVOEvent");
        s_voSelfHandleField = TryBindFieldRef<VOPlayer, GCHandle>("_selfHandle");
        s_sfxInstancesField = TryBindFieldRef<SFXPlayer, Dictionary<string, EventInstance>>("sfxEventInstances");
        MethodInfo playVoMi = AccessTools.Method(typeof(VOPlayer), "PlayVO");
        if (playVoMi != null && s_voDialogueEventField != null && s_voSelfHandleField != null)
        {
            PatchMethodSafe(
                playVoMi,
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoPlayerPlayVoLeakGuardPrefix)),
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(VoPlayerPlayVoLeakGuardPostfix)),
                label: "Leak.T1_2.VOPlayer.PlayVO.FmodHandleGuard");
        }

        // T2-1：GameNumber.InstantiateGameNumberEffect 原地清理 gameNumberEffectGos 中已销毁的 null 死引用
        Type gameNumberType = AccessTools.TypeByName("TheBazaar.UI.Components.GameNumber");
        s_gameNumberGosField = gameNumberType?.GetField("gameNumberEffectGos", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo instGameNumMi = gameNumberType != null
            ? AccessTools.Method(gameNumberType, "InstantiateGameNumberEffect", Type.EmptyTypes)
            : null;
        if (instGameNumMi != null && s_gameNumberGosField != null)
        {
            PatchMethodSafe(
                instGameNumMi,
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(GameNumberPruneNullEffectsPostfix)),
                label: "Leak.T2_1.GameNumber.PruneNullEffects");
        }

        // T1-1 预绑定 AppState 静态缓存字段（仅跨局回大厅安全窗使用）
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        s_appStateCachedCombatSimField = typeof(AppState).GetField("_cachedCombatSim", anyStatic);
        s_appStateCachedGameSimField = typeof(AppState).GetField("_cachedGameSim", anyStatic);
        s_appStateCachedRunInitField = typeof(AppState).GetField("_cachedRunInitialized", anyStatic);
        s_appStateCombatSimHandlerField = typeof(AppState).GetField("_combatSimHandler", anyStatic);
    }

    private static bool AbilityVfxSubscribeEventsSafePrefix(AbilityVFX __instance)
    {
        try
        {
            if (__instance == null) return false;

            // 先退订已有委托，根除同一复用对象上的 O(N^2) 多播委托雪球与重入风暴
            s_abilityUnsubscribeDelegate(__instance);

            if ((bool)__instance.projectile)
            {
                var onImpact = (Action)Delegate.CreateDelegate(typeof(Action), __instance, s_abilityOnImpactMi);
                __instance.projectile.OnProjectileImpact += onImpact;

                // 关键：Emitter 走 emitter.Emit() 彻底绕过 FollowPathAnimation，永不触发 InvokeEndEvent()，禁止订阅 OnProjectileEnd
                if (!(bool)__instance.emitter)
                {
                    var onEnd = (Action)Delegate.CreateDelegate(typeof(Action), __instance, s_abilityOnEndMi);
                    __instance.projectile.OnProjectileEnd += onEnd;
                }
            }

            if (s_abilityDirectorField != null && s_directorStoppedEvent != null && s_abilityOnDirectorStoppedMi != null)
            {
                object dirObj = s_abilityDirectorField.GetValue(__instance);
                if (dirObj is UnityEngine.Object dirUo && dirUo != null)
                {
                    Delegate onStopped = Delegate.CreateDelegate(s_directorStoppedEvent.EventHandlerType, __instance, s_abilityOnDirectorStoppedMi);
                    s_directorStoppedEvent.AddEventHandler(dirObj, onStopped);
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(AbilityVfxSubscribeEventsSafePrefix), ex);
            return true;
        }
    }

    private static bool AbilityVfxPlayActiveGuardPrefix(AbilityVFX __instance)
        => global::BazaarLauncher.Core.ClientVfxAudioHygiene.EnsureAbilityVfxActiveBeforePlay(__instance);

    private static void AbilityVfxPlayEarlyReturnPostfix(AbilityVFX __instance)
    {
        try
        {
            if (__instance == null || __instance.initialized) return;

            // Play() 因 SourceTransform / TargetTransform 为空早退：立刻补退订，并回收非 Emitter 孤儿弹体
            s_abilityUnsubscribeDelegate(__instance);
            if ((bool)__instance.projectile && !(bool)__instance.emitter && __instance.projectile.gameObject != null)
            {
                Poolable poolable = __instance.projectile.gameObject.GetComponent<Poolable>();
                if (poolable != null && !poolable.InPool)
                {
                    __instance.projectile.gameObject.PoolObject();
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(AbilityVfxPlayEarlyReturnPostfix), ex);
        }
    }

    private static void CombatSimHandlerAfterCombatPostfix(object __instance)
    {
        try
        {
            NotifyReplayCombatSimulateEnded();
            ClearCombatSimHandlerTransientDicts(__instance);
            ClearAllEmitterProjectileDelegates();
            global::BazaarLauncher.Core.ClientVfxAudioHygiene.SanitizeCombatResidualVfxAndLines(onlyWhenOutOfCombat: false, purgeOrphanProjectiles: false);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CombatSimHandlerAfterCombatPostfix), ex);
        }
    }

    private static void ClearCombatSimHandlerTransientDicts(object handler)
    {
        if (handler == null) return;
        TryClearCollection(s_combatEffectsByFrameField?.GetValue(handler));
        TryClearCollection(s_combatTransformsByFrameField?.GetValue(handler));
        TryClearCollection(s_combatTransformedCardsField?.GetValue(handler));
        TryClearCollection(s_combatTravelTimeField?.GetValue(handler));
        TryClearCollection(s_combatVfxOverridesField?.GetValue(handler));
    }

    private static void TryClearCollection(object col)
    {
        if (col == null) return;
        if (col is IDictionary dict)
        {
            dict.Clear();
            return;
        }
        if (col is IList list)
        {
            list.Clear();
            return;
        }
        if (col is HashSet<string> hs)
        {
            hs.Clear();
        }
    }

    private static void ClearAllEmitterProjectileDelegates()
    {
        if (s_projImpactField == null || s_projEndField == null) return;

        // 1. VFXManager.emitters
        if (s_vfxMgrEmittersField != null)
        {
            try
            {
                VFXManager[] mgrs = UnityEngine.Object.FindObjectsByType<VFXManager>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < mgrs.Length; i++)
                {
                    if (mgrs[i] == null) continue;
                    ClearProjectileDelegatesInEmitterMap(s_vfxMgrEmittersField(mgrs[i]));
                }
            }
            catch { }
        }

        // 2. BazaarVFXManager.emitters（若挂载在战斗场景单例上）
        if (s_bazaarVfxMgrEmittersField != null)
        {
            try
            {
                var inst = Singleton<BazaarVFXManager>.Instance;
                if (inst != null && s_bazaarVfxMgrEmittersField.GetValue(inst) is Dictionary<string, GameObject> map)
                {
                    ClearProjectileDelegatesInEmitterMap(map);
                }
            }
            catch { }
        }
    }

    private static void ClearProjectileDelegatesInEmitterMap(Dictionary<string, GameObject> map)
    {
        if (map == null || map.Count == 0) return;
        foreach (KeyValuePair<string, GameObject> kv in map)
        {
            GameObject go = kv.Value;
            if (!go) continue;
            Projectile proj = go.GetComponent<Projectile>();
            if (proj == null) continue;

            // #133 P0：仅剔除 Target is AbilityVFX 的委托，完整保留 SoundProjectile 等受击音效监听，避免第 2 场战斗起受击音效永久丢失
            RemoveAbilityVfxDelegatesOnly(ref s_projImpactField(proj));
            RemoveAbilityVfxDelegatesOnly(ref s_projEndField(proj));
        }
    }

    private static void RemoveAbilityVfxDelegatesOnly(ref Action multicast)
    {
        Action cur = multicast;
        if (cur == null) return;

        // 单播快路径（零数组分配）
        if (cur.Target is AbilityVFX && cur.GetInvocationList().Length == 1)
        {
            multicast = null;
            return;
        }

        Delegate[] list = cur.GetInvocationList();
        Action updated = cur;
        bool changed = false;
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i] != null && list[i].Target is AbilityVFX)
            {
                updated = (Action)Delegate.Remove(updated, list[i]);
                changed = true;
            }
        }
        if (changed)
        {
            multicast = updated;
        }
    }

    private static void CardControllerCleanupSubscriptionMonitorPostfix(CardController __instance)
    {
        try
        {
            if (__instance == null || s_subscriptionMonitorType == null || s_subMonListenersField == null) return;
            GameObject go = __instance.gameObject;
            if (!go) return;

            // 仅清空归池 GO 上冗余累积的 SubscriptionMonitor.listeners 列表（不调用 listener.Remove()，绝不误断未归池活对象监听）
            s_subMonScratch.Clear();
            go.GetComponentsInChildren(true, s_subMonScratch);
            for (int i = 0; i < s_subMonScratch.Count; i++)
            {
                MonoBehaviour mon = s_subMonScratch[i];
                if (mon == null || mon.GetType() != s_subscriptionMonitorType) continue;
                if (s_subMonListenersField.GetValue(mon) is IList listeners && listeners.Count > 0)
                {
                    listeners.Clear();
                }
            }
            s_subMonScratch.Clear();
        }
        catch (Exception ex)
        {
            s_subMonScratch.Clear();
            LogHookErrorThrottled(nameof(CardControllerCleanupSubscriptionMonitorPostfix), ex);
        }
    }

    private static bool VoPlayerPlayVoLeakGuardPrefix(VOPlayer __instance, bool isHero, out EventInstance __state)
    {
        __state = default;
        try
        {
            if (__instance != null && s_voDialogueEventField != null)
            {
                __state = s_voDialogueEventField(__instance);
            }

            // #133 P0-3：已预载就绪时原地晋升避免 CardAudio.LoadVOBank 重复键 LogError；战斗中未就绪时转后台异步并跳过本句，绝不主线程 WaitForCompletion()
            if (TryPreventSyncVoLoadInCombat(__instance, isHero))
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(VoPlayerPlayVoLeakGuardPrefix), ex);
        }
        return true;
    }

    private static void VoPlayerPlayVoLeakGuardPostfix(VOPlayer __instance, EventInstance __state)
    {
        try
        {
            if (__instance == null || s_voDialogueEventField == null || s_voSelfHandleField == null) return;

            EventInstance current = s_voDialogueEventField(__instance);
            // 仅当本次 PlayVO 真正创建并替换了新 EventInstance 时才处理旧句柄，绝不误掐被门控跳过的正在播语音
            if (current.handle == __state.handle) return;

            if (__state.isValid())
            {
                __state.setCallback(null);
                __state.setUserData(IntPtr.Zero);
                __state.stop(FMOD.Studio.STOP_MODE.IMMEDIATE);
                __state.release();
                __state.clearHandle();
            }

            // 修复原版 VOPlayer.cs:169：当 _selfHandle 已分配时新实例漏设 setUserData 导致播完回调无法 release() 的永久泄漏
            if (current.isValid())
            {
                current.getUserData(out IntPtr existingUserData);
                if (existingUserData == IntPtr.Zero)
                {
                    ref GCHandle selfHandle = ref s_voSelfHandleField(__instance);
                    if (!selfHandle.IsAllocated)
                    {
                        selfHandle = GCHandle.Alloc(__instance);
                    }
                    current.setUserData(GCHandle.ToIntPtr(selfHandle));
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(VoPlayerPlayVoLeakGuardPostfix), ex);
        }
    }

    private static void GameNumberPruneNullEffectsPostfix(object __instance)
    {
        try
        {
            if (__instance == null || s_gameNumberGosField == null) return;
            if (s_gameNumberGosField.GetValue(__instance) is not List<GameObject> gos || gos.Count <= 4) return;

            for (int i = gos.Count - 1; i >= 0; i--)
            {
                if (!gos[i])
                {
                    gos.RemoveAt(i);
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(GameNumberPruneNullEffectsPostfix), ex);
        }
    }

    /// <summary>
    /// T1-1 跨局回大厅安全窗断根入口（严禁在单局内调用！仅由 PerfOptimizerModule 在 GameScene 卸载且大厅稳定 2 帧后调用）：
    /// 按序执行 AppState.Reset + 清静态回放缓存 -> Data.ResetRunData -> 清 CombatSimHandler 临时字典 -> 释放 SFXPlayer 已停 FMOD 实例 -> 清空 Emitter 残留委托。
    /// 严禁触碰 AssetLoader._assetCache（InRun 已由官方 OnRunScenesUnloaded 安全释放）。
    /// </summary>
    internal static int PerformLobbyPostRunDeepSweep()
    {
        int releasedSfx = 0;

        // 1. 断根 AppState 及静态缓存的大体积 CombatSim / GameSim / RunInitialized 强引用
        try
        {
            AppState.Reset();
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled("LobbySweep.AppState.Reset", ex);
        }
        try { s_appStateCachedCombatSimField?.SetValue(null, null); } catch { }
        try { s_appStateCachedGameSimField?.SetValue(null, null); } catch { }
        try { s_appStateCachedRunInitField?.SetValue(null, null); } catch { }

        // 2. 断根 Data.Entities / CardAndSkillLookup
        try
        {
            Data.ResetRunData();
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled("LobbySweep.Data.ResetRunData", ex);
        }

        // 3. 清空 CombatSimHandler 临时字典与任何残留 Emitter Projectile 委托
        try
        {
            object csh = s_appStateCombatSimHandlerField?.GetValue(null);
            ClearCombatSimHandlerTransientDicts(csh);
        }
        catch { }
        try { ClearAllEmitterProjectileDelegates(); } catch { }

        // 4. 释放 SFXPlayer 中全部已停止/失效的 FMOD EventInstance（保留大厅正在播放的 BGM/UI 音效）
        try
        {
            releasedSfx = ReleaseStoppedSfxInstances();
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled("LobbySweep.SFXPlayer", ex);
        }

        // 5. 清空我方瞬态缓存
        try { ResetFallbacksTransientCaches(); } catch { }

        return releasedSfx;
    }

    private static int ReleaseStoppedSfxInstances()
    {
        if (s_sfxInstancesField == null) return 0;
        SoundManager sm = Services.Get<SoundManager>();
        SFXPlayer sfx = sm?.SFXPlayer;
        if (sfx == null) return 0;

        Dictionary<string, EventInstance> map = s_sfxInstancesField(sfx);
        if (map == null || map.Count == 0) return 0;

        s_sfxStoppedKeysScratch.Clear();
        foreach (KeyValuePair<string, EventInstance> kv in map)
        {
            EventInstance inst = kv.Value;
            if (!inst.isValid())
            {
                s_sfxStoppedKeysScratch.Add(kv.Key);
                continue;
            }
            if (inst.getPlaybackState(out PLAYBACK_STATE state) != FMOD.RESULT.OK || state == PLAYBACK_STATE.STOPPED)
            {
                try { inst.release(); } catch { }
                s_sfxStoppedKeysScratch.Add(kv.Key);
            }
        }

        int removed = s_sfxStoppedKeysScratch.Count;
        for (int i = 0; i < removed; i++)
        {
            map.Remove(s_sfxStoppedKeysScratch[i]);
        }
        s_sfxStoppedKeysScratch.Clear();
        return removed;
    }
}
