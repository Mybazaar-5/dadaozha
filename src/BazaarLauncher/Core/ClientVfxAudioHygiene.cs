using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.Utilities;
using UnityEngine;

namespace BazaarLauncher.Core;

/// <summary>
/// Layer 3 客户端原版 VFX 粒子与 FMOD 音频生命周期根因治理中枢（与 Android <c>BazaarVfxAudioHygiene</c> 对称）：
/// 1. 根治原版 <c>ItemVFXController.OnDestroy</c>（private 同名隐藏基类 <c>CardVFXController.OnDestroy</c>）造成的 <c>_ctsPS</c> 与 <c>loadedParticleSys</c> 永久泄漏；
/// 2. 根治原版 <c>CardVFXController.Cleanup</c> 与 <c>VFXManager.ClearEmitters/ClearPlayableDirectors</c> 将未停止粒子直接 <c>PoolObject()</c> 入池引发的附魔光环叠糊（B040）；
/// 3. 根治原版 <c>SoundEventListener.OnRunInterrupted</c> 启动 <c>EndOfRunSnapshot</c> 后，<c>SoundMenuHandler.OnSceneChanged</c> 因 <c>if (MenuStarted) break;</c> 早退永不停止静音快照（及 2 参 <c>SFXPlayer.StopSfx(EventReference, string)</c> 反射签名失配）引发的全局游戏音效消失（B039）。
/// </summary>
internal static class ClientVfxAudioHygiene
{
    private static int _installed;
    private static Type _cardVfxType;
    private static Type _itemVfxType;
    private static Type _vfxMgrType;
    private static FieldInfo _cardVfxCtsField;
    private static FieldInfo _cardVfxLoadingTasksField;
    private static FieldInfo _cardVfxLoadedPsField;
    private static MethodInfo _cardVfxStopAllMethod;
    private static MethodInfo _itemVfxDisableAllMethod;
    private static FieldInfo _vfxMgrEmittersField;
    private static FieldInfo _vfxMgrDirectorsField;
    private static MethodInfo _vfxMgrClearEmittersMethod;
    private static MethodInfo _vfxMgrClearDirectorsMethod;

    // #1595/#1596 黄雾（沙暴特效）残留根治：原版 SandstormController.OnCombatEnded 错误调用 StopCoroutine(SandstormCountdown())
    // 且 _sandstorm.Stop() 未回零 Evaluate 与清空子粒子，导致沙暴黄雾穿透战斗残留于事件/卡牌后方或遮挡上半屏/背包
    private static Type _sandstormType;
    private static FieldInfo _sandstormDirectorField;
    private static MethodInfo _sandstormOnCombatEndedMethod;
    private static PropertyInfo _playableDirectorTimeProp;
    private static MethodInfo _playableDirectorStopMethod;
    private static MethodInfo _playableDirectorEvaluateMethod;

    private static Type _soundMenuHandlerType;
    private static Type _soundEventListenerType;
    private static MethodInfo _soundMgrPauseBussesMethod;
    private static MethodInfo _sfxStopSfxMethod;
    private static int _sfxStopSfxParamCount;
    private static Type _eventReferenceType;

    private static readonly string[] StuckMuteSnapshotFieldNames =
    {
        "LoadingScreenSnapshot",
        "EndOfRunSnapshot",
        "PauseSnapshot",
        "CardExamineSnapshot",
        "loadingScreenSnapshot",
        "endOfRunSnapshot",
        "pauseSnapshot",
        "cardExamineSnapshot",
    };

    private static void EnsureMetadataBound()
    {
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        if (_cardVfxType == null)
        {
            _cardVfxType = GameInspector.FindTypeSafe("TheBazaar.Game.Cards.CardVFXController", "CardVFXController");
            if (_cardVfxType != null)
            {
                _cardVfxCtsField = _cardVfxType.GetField("_ctsPS", anyInst);
                _cardVfxLoadingTasksField = _cardVfxType.GetField("loadingTasks", anyInst);
                _cardVfxLoadedPsField = _cardVfxType.GetField("loadedParticleSys", anyInst);
                _cardVfxStopAllMethod = _cardVfxType.GetMethod("StopAllVFXAssets", anyInst, null, Type.EmptyTypes, null);
            }
        }
        if (_itemVfxType == null)
        {
            _itemVfxType = GameInspector.FindTypeSafe("TheBazaar.Game.Cards.ItemVFXController", "ItemVFXController");
            if (_itemVfxType != null)
            {
                _itemVfxDisableAllMethod = _itemVfxType.GetMethod("DisableAllVFX", anyInst, null, Type.EmptyTypes, null);
            }
        }
        if (_vfxMgrType == null)
        {
            _vfxMgrType = GameInspector.FindTypeSafe("TheBazaar.VFXManager", "VFXManager");
            if (_vfxMgrType != null)
            {
                _vfxMgrEmittersField = _vfxMgrType.GetField("emitters", anyInst);
                _vfxMgrDirectorsField = _vfxMgrType.GetField("playableDirectors", anyInst);
                _vfxMgrClearEmittersMethod = _vfxMgrType.GetMethod("ClearEmitters", anyInst, null, Type.EmptyTypes, null);
                _vfxMgrClearDirectorsMethod = _vfxMgrType.GetMethod("ClearPlayableDirectors", anyInst, null, Type.EmptyTypes, null);
            }
        }
        if (_sandstormType == null)
        {
            _sandstormType = GameInspector.FindTypeSafe("SandstormController", "TheBazaar.SandstormController");
            if (_sandstormType != null)
            {
                _sandstormDirectorField = _sandstormType.GetField("_sandstorm", anyInst);
                _sandstormOnCombatEndedMethod = _sandstormType.GetMethod("OnCombatEnded", anyInst, null, Type.EmptyTypes, null);
            }
            var directorType = _sandstormDirectorField?.FieldType
                ?? GameInspector.FindTypeSafe("UnityEngine.Playables.PlayableDirector");
            if (directorType != null)
            {
                _playableDirectorTimeProp = directorType.GetProperty("time", anyInst);
                _playableDirectorStopMethod = directorType.GetMethod("Stop", anyInst, null, Type.EmptyTypes, null);
                _playableDirectorEvaluateMethod = directorType.GetMethod("Evaluate", anyInst, null, Type.EmptyTypes, null);
            }
        }
        if (_soundMenuHandlerType == null)
            _soundMenuHandlerType = GameInspector.FindTypeSafe("TheBazaar.SoundMenuHandler", "SoundMenuHandler");
        if (_soundEventListenerType == null)
            _soundEventListenerType = GameInspector.FindTypeSafe("TheBazaar.SoundEventListener", "SoundEventListener");
        if (_soundMgrPauseBussesMethod == null)
            _soundMgrPauseBussesMethod = typeof(SoundManager).GetMethod("PauseBusses", anyInst, null, new[] { typeof(bool) }, null);

        if (_sfxStopSfxMethod == null)
        {
            // 原版签名为 public void StopSfx(EventReference eventRef, string instanceName = "")（IL 为 2 参数！）
            foreach (var m in typeof(SFXPlayer).GetMethods(anyInst))
            {
                if (!string.Equals(m.Name, "StopSfx", StringComparison.Ordinal)) continue;
                var ps = m.GetParameters();
                if (ps.Length == 2 && ps[1].ParameterType == typeof(string))
                {
                    _sfxStopSfxMethod = m;
                    _sfxStopSfxParamCount = 2;
                    _eventReferenceType = ps[0].ParameterType;
                    break;
                }
                if (ps.Length == 1)
                {
                    _sfxStopSfxMethod = m;
                    _sfxStopSfxParamCount = 1;
                    _eventReferenceType = ps[0].ParameterType;
                }
            }
        }
    }

    /// <summary>在客户端启动期挂载原版根生命周期修复钩子（幂等单次安装）。</summary>
    internal static void InstallRootLifecyclePatches(SafeHarmonyPatcher patcher)
    {
        if (patcher == null || Interlocked.Exchange(ref _installed, 1) != 0) return;
        EnsureMetadataBound();
        const BindingFlags declaredInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        // 1. 修复 ItemVFXController.OnDestroy 隐藏基类 CardVFXController.OnDestroy 导致的粒子与 CTS 永久泄漏
        var itemOnDestroy = _itemVfxType?.GetMethod("OnDestroy", declaredInst, null, Type.EmptyTypes, null);
        if (itemOnDestroy != null)
        {
            patcher.TryPatchMethod(
                itemOnDestroy,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(ItemVfxOnDestroyShadowedBasePostfix)),
                optional: true,
                label: "Hygiene.B040.ItemVFXController.OnDestroy");
        }

        // 2. 修复 CardVFXController.Cleanup 将未 StopEmittingAndClear 的粒子回池及未取消在途 _ctsPS 导致的叠糊
        var cardCleanup = _cardVfxType?.GetMethod("Cleanup", declaredInst, null, Type.EmptyTypes, null);
        if (cardCleanup != null)
        {
            patcher.TryPatchMethod(
                cardCleanup,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardVfxCleanupSanitizePrefix)),
                optional: true,
                label: "Hygiene.B040.CardVFXController.Cleanup");
        }

        // 3. 修复 VFXManager.ClearEmitters / ClearPlayableDirectors 将未清空粒子回池
        if (_vfxMgrClearEmittersMethod != null)
        {
            patcher.TryPatchMethod(
                _vfxMgrClearEmittersMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(VfxManagerClearEmittersPrefix)),
                optional: true,
                label: "Hygiene.B040.VFXManager.ClearEmitters");
        }
        if (_vfxMgrClearDirectorsMethod != null)
        {
            patcher.TryPatchMethod(
                _vfxMgrClearDirectorsMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(VfxManagerClearDirectorsPrefix)),
                optional: true,
                label: "Hygiene.B040.VFXManager.ClearPlayableDirectors");
        }

        // 3b. 修复 SandstormController.OnCombatEnded 沙暴黄雾协程与粒子残留（#1595/#1596）
        if (_sandstormOnCombatEndedMethod != null)
        {
            patcher.TryPatchMethod(
                _sandstormOnCombatEndedMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(SandstormOnCombatEndedPostfix)),
                optional: true,
                label: "Hygiene.B040.SandstormController.OnCombatEnded");
        }

        // 4. 修复 SoundMenuHandler.OnSceneChanged 在 MenuStarted==true 回主菜单及进入 GameScene 时漏停 EndOfRunSnapshot / LoadingScreenSnapshot
        var onSceneChanged = _soundMenuHandlerType?.GetMethod("OnSceneChanged", declaredInst, null, new[] { typeof(SceneID) }, null);
        if (onSceneChanged != null)
        {
            patcher.TryPatchMethod(
                onSceneChanged,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(SoundMenuHandlerOnSceneChangedPostfix)),
                optional: true,
                label: "Hygiene.B039.SoundMenuHandler.OnSceneChanged");
        }

        // 5. B032 触控/移动端二段点击预览-确认状态真值对齐（仅挂 Prefix，严禁挂同步 Postfix：
        //    原版 TooltipParentComponent.ShowCardTooltipController 为 async void，首点 Select() 当帧 IsAlreadyBeingDisplayed() 恒为 false，
        //    若在 Postfix 同步回退 _cardState=0 会导致所有事件/升级选项首点亮一下即被清零、永远无法进入二点确认）
        var ccType = typeof(CardController);
        var mainPtrUp = ccType.GetMethod("MainPointerUp", declaredInst, null, new[] { typeof(UnityEngine.EventSystems.PointerEventData) }, null);
        if (mainPtrUp != null)
        {
            patcher.TryPatchMethod(
                mainPtrUp,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardControllerTwoStepTapPrefix)),
                optional: true,
                label: "Hygiene.B032.CardController.MainPointerUp");
        }
        var passThroughTap = ccType.GetMethod("ResolveMobilePassThroughTap", declaredInst, null, new[] { typeof(Vector2) }, null);
        if (passThroughTap != null)
        {
            patcher.TryPatchMethod(
                passThroughTap,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardControllerTwoStepTapPrefix)),
                optional: true,
                label: "Hygiene.B032.CardController.ResolveMobilePassThroughTap");
        }
    }

    private static void CardControllerTwoStepTapPrefix(CardController __instance)
        => ClientLifecycleTruth.ReconcileCardPreviewStateBeforeTwoStepTap(__instance);

    private static void ItemVfxOnDestroyShadowedBasePostfix(object __instance)
    {
        if (__instance == null) return;
        try
        {
            EnsureMetadataBound();
            CancelAndReplaceOrDisposeCts(__instance, disposeOnly: true);
            ClearLoadingTasks(__instance);
            StopAndClearLoadedParticles(__instance, destroyGameObjects: true);
        }
        catch { }
    }

    private static void CardVfxCleanupSanitizePrefix(object __instance)
    {
        if (__instance == null) return;
        try
        {
            EnsureMetadataBound();
            // 控制器归池复用：必须取消旧 _ctsPS 阻断旧异步粒子落位，并换入全新 CTS 确保复用后仍可正常加载特效
            CancelAndReplaceOrDisposeCts(__instance, disposeOnly: false);
            ClearLoadingTasks(__instance);
            StopAndClearLoadedParticles(__instance, destroyGameObjects: false);
        }
        catch { }
    }

    private static void VfxManagerClearEmittersPrefix(object __instance)
        => StopParticlesInVfxManagerDict(__instance, _vfxMgrEmittersField, destroyGameObjects: false);

    private static void VfxManagerClearDirectorsPrefix(object __instance)
        => StopParticlesInVfxManagerDict(__instance, _vfxMgrDirectorsField, destroyGameObjects: false);

    private static void SandstormOnCombatEndedPostfix(object __instance)
        => SanitizeSandstormController(__instance);

    /// <summary>彻底停止沙暴倒计时协程、回零 PlayableDirector 并清空全部沙暴黄雾子粒子。</summary>
    internal static void SanitizeSandstormController(object sandstormCtrl)
    {
        if (sandstormCtrl == null) return;
        try
        {
            EnsureMetadataBound();
            if (sandstormCtrl is MonoBehaviour mb && mb != null)
            {
                try { mb.StopAllCoroutines(); } catch { }
                StopAndClearAllChildParticles(mb.gameObject);
            }
            var director = _sandstormDirectorField?.GetValue(sandstormCtrl);
            if (director != null && (!(director is UnityEngine.Object duo) || duo != null))
            {
                try { _playableDirectorStopMethod?.Invoke(director, null); } catch { }
                try { _playableDirectorTimeProp?.SetValue(director, 0.0, null); } catch { }
                try { _playableDirectorEvaluateMethod?.Invoke(director, null); } catch { }
                if (director is Component comp && comp != null && comp.gameObject != null)
                {
                    StopAndClearAllChildParticles(comp.gameObject);
                }
            }
        }
        catch { }
    }

    private static void StopAndClearAllChildParticles(GameObject root)
    {
        if (root == null) return;
        try
        {
            var particles = root.GetComponentsInChildren<ParticleSystem>(includeInactive: true);
            if (particles == null) return;
            for (int i = 0; i < particles.Length; i++)
            {
                var ps = particles[i];
                if (ps == null) continue;
                try { ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); } catch { }
                try { ps.Clear(true); } catch { }
            }
        }
        catch { }
    }

    /// <summary>清理场景中全部 SandstormController 残留沙暴黄雾（供 L1 重置与离战切态调用）。</summary>
    internal static void SanitizeAllSandstormControllersForReset()
    {
        try
        {
            EnsureMetadataBound();
            if (_sandstormType == null) return;
            var all = UnityEngine.Object.FindObjectsByType(_sandstormType, FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all == null) return;
            for (int i = 0; i < all.Length; i++)
            {
                SanitizeSandstormController(all[i]);
            }
        }
        catch { }
    }

    private static void SoundMenuHandlerOnSceneChangedPostfix(SceneID activeScene)
    {
        if (activeScene is SceneID.HeroSelectScene or SceneID.GameScene)
        {
            RestoreAudioBussesAndStopStuckSnapshots(logTag: null);
        }
    }

    private static void CancelAndReplaceOrDisposeCts(object cardVfx, bool disposeOnly)
    {
        if (_cardVfxCtsField == null || cardVfx == null) return;
        try
        {
            var oldCts = _cardVfxCtsField.GetValue(cardVfx) as CancellationTokenSource;
            if (!disposeOnly)
            {
                _cardVfxCtsField.SetValue(cardVfx, new CancellationTokenSource());
            }
            if (oldCts != null)
            {
                try { if (!oldCts.IsCancellationRequested) oldCts.Cancel(); } catch { }
                if (disposeOnly)
                {
                    try { oldCts.Dispose(); } catch { }
                }
            }
        }
        catch { }
    }

    private static void ClearLoadingTasks(object cardVfx)
    {
        try
        {
            if (_cardVfxLoadingTasksField?.GetValue(cardVfx) is IDictionary dict)
                dict.Clear();
        }
        catch { }
    }

    private static void StopAndClearLoadedParticles(object cardVfx, bool destroyGameObjects)
    {
        if (_cardVfxLoadedPsField?.GetValue(cardVfx) is not IDictionary dict || dict.Count == 0)
            return;

        var list = new List<ParticleSystem>(dict.Count);
        foreach (var val in dict.Values)
        {
            if (val is ParticleSystem ps && ps != null)
                list.Add(ps);
        }
        if (destroyGameObjects)
            dict.Clear();

        for (int i = 0; i < list.Count; i++)
        {
            var ps = list[i];
            if (ps == null) continue;
            try { ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); } catch { }
            if (destroyGameObjects && ps.gameObject != null)
            {
                try { ps.gameObject.SetActive(false); } catch { }
                try { UnityEngine.Object.Destroy(ps.gameObject); } catch { }
            }
        }
    }

    private static void StopParticlesInVfxManagerDict(object vfxMgr, FieldInfo dictField, bool destroyGameObjects)
    {
        if (vfxMgr == null || dictField == null) return;
        try
        {
            if (dictField.GetValue(vfxMgr) is not IDictionary dict || dict.Count == 0)
                return;
            var gos = new List<GameObject>(dict.Count);
            foreach (var val in dict.Values)
            {
                if (val is GameObject go && go != null)
                    gos.Add(go);
            }
            if (destroyGameObjects)
                dict.Clear();

            for (int i = 0; i < gos.Count; i++)
            {
                var go = gos[i];
                if (go == null) continue;
                try
                {
                    var particles = go.GetComponentsInChildren<ParticleSystem>(includeInactive: true);
                    if (particles != null)
                    {
                        for (int p = 0; p < particles.Length; p++)
                        {
                            if (particles[p] != null)
                                particles[p].Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        }
                    }
                }
                catch { }
                if (destroyGameObjects)
                {
                    try { go.SetActive(false); } catch { }
                    try { UnityEngine.Object.Destroy(go); } catch { }
                }
            }
        }
        catch { }
    }

    /// <summary>供 L1 视觉重置调用：彻底停止并销毁单张卡牌控制器下的全部粒子系统，并刷新 CTS。</summary>
    internal static void StopAndDestroyControllerVfxForReset(CardController ctrl)
    {
        if (ctrl == null) return;
        try
        {
            EnsureMetadataBound();
            if (_cardVfxType != null)
            {
                var vfxComps = ctrl.GetComponentsInChildren(_cardVfxType, includeInactive: true);
                if (vfxComps != null)
                {
                    for (int i = 0; i < vfxComps.Length; i++)
                    {
                        var comp = vfxComps[i];
                        if (comp == null) continue;
                        if (_itemVfxType != null && _itemVfxType.IsInstanceOfType(comp) && _itemVfxDisableAllMethod != null)
                        {
                            try { _itemVfxDisableAllMethod.Invoke(comp, null); } catch { }
                        }
                        else
                        {
                            try { _cardVfxStopAllMethod?.Invoke(comp, null); } catch { }
                        }
                        CancelAndReplaceOrDisposeCts(comp, disposeOnly: false);
                        ClearLoadingTasks(comp);
                        StopAndClearLoadedParticles(comp, destroyGameObjects: true);
                    }
                }
            }

            var childParticles = ctrl.GetComponentsInChildren<ParticleSystem>(includeInactive: true);
            if (childParticles != null)
            {
                for (int i = 0; i < childParticles.Length; i++)
                {
                    if (childParticles[i] != null)
                    {
                        try { childParticles[i].Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[ClientVfxAudioHygiene] StopAndDestroyControllerVfxForReset 异常: " + ex.Message);
        }
    }

    /// <summary>供 L1 视觉重置调用：彻底销毁 VFXManager 中活跃的 emitters 与 playableDirectors（绝不回池）。</summary>
    internal static void PurgeVfxManagerResiduesForReset()
    {
        try
        {
            EnsureMetadataBound();
            if (_vfxMgrType == null) return;
            var vfxMgr = UnityEngine.Object.FindFirstObjectByType(_vfxMgrType);
            if (vfxMgr == null) return;
            StopParticlesInVfxManagerDict(vfxMgr, _vfxMgrEmittersField, destroyGameObjects: true);
            StopParticlesInVfxManagerDict(vfxMgr, _vfxMgrDirectorsField, destroyGameObjects: true);
            _vfxMgrClearEmittersMethod?.Invoke(vfxMgr, null);
            _vfxMgrClearDirectorsMethod?.Invoke(vfxMgr, null);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[ClientVfxAudioHygiene] PurgeVfxManagerResiduesForReset 异常: " + ex.Message);
        }
        SanitizeAllSandstormControllersForReset();
    }

    /// <summary>
    /// 恢复 FMOD 音效总线并停止残留的 LoadingScreenSnapshot / EndOfRunSnapshot / PauseSnapshot / CardExamineSnapshot。
    /// </summary>
    internal static void RestoreAudioBussesAndStopStuckSnapshots(string logTag = "VisualQuickReset")
    {
        try
        {
            if (Time.timeScale <= 0.001f) return;
            EnsureMetadataBound();
            var sm = Services.Get<SoundManager>();
            if (sm == null) return;

            try { _soundMgrPauseBussesMethod?.Invoke(sm, new object[] { false }); } catch { }

            var sfxPlayer = sm.SFXPlayer;
            if (sfxPlayer == null || _sfxStopSfxMethod == null || _eventReferenceType == null)
                return;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            void StopSnapshotsOn(object holder)
            {
                if (holder == null) return;
                var ht = holder.GetType();
                for (int i = 0; i < StuckMuteSnapshotFieldNames.Length; i++)
                {
                    var f = ht.GetField(StuckMuteSnapshotFieldNames[i], anyInst);
                    if (f == null || !_eventReferenceType.IsAssignableFrom(f.FieldType)) continue;
                    var val = f.GetValue(holder);
                    if (val == null) continue;
                    try
                    {
                        object[] args = _sfxStopSfxParamCount == 2 ? new[] { val, (object)string.Empty } : new[] { val };
                        _sfxStopSfxMethod.Invoke(sfxPlayer, args);
                    }
                    catch { }
                }
            }

            StopSnapshotsOn(sm);
            if (_soundMenuHandlerType != null)
                StopSnapshotsOn(UnityEngine.Object.FindFirstObjectByType(_soundMenuHandlerType));
            if (_soundEventListenerType != null)
                StopSnapshotsOn(UnityEngine.Object.FindFirstObjectByType(_soundEventListenerType));

            if (!string.IsNullOrEmpty(logTag))
            {
                BazaarLauncherPlugin.Log?.LogInfo($"[{logTag}][B039] 已恢复 FMOD 音频总线并停止残留静音快照");
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(logTag))
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[{logTag}][B039] RestoreAudioBussesAndStopStuckSnapshots 异常: {ex.Message}");
            }
        }
    }

    internal static async Task RestoreAudioBussesAfterSceneReadyAsync(string logTag = "VisualQuickReset")
    {
        try
        {
            float deadline = Time.unscaledTime + 15f;
            while (Time.unscaledTime < deadline)
            {
                await Task.Delay(250);
                var bm = Singleton<BoardManager>.Instance;
                if (bm != null && bm.IsInitialized && !ClientLifecycleTruth.IsSceneTransitioning())
                {
                    await Task.Delay(400);
                    RestoreAudioBussesAndStopStuckSnapshots(logTag);
                    await Task.Delay(1000);
                    RestoreAudioBussesAndStopStuckSnapshots(logTag: null);
                    return;
                }
            }
            RestoreAudioBussesAndStopStuckSnapshots(logTag);
        }
        catch { }
    }
}
