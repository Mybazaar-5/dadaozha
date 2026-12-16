using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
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
    private static FieldInfo _cardVfxTieredGroupsField;
    private static FieldInfo _cardVfxUpgradeGroupField;
    private static FieldInfo _cardVfxVfxRootField;
    private static FieldInfo _cardVfxAltVfxRootField;
    private static FieldInfo _cardVfxCardCtrlField;
    private static FieldInfo _cardVfxHintEffectField;
    private static FieldInfo _cardVfxHintPrereqField;
    private static FieldInfo _cardVfxHintTriggerField;
    private static FieldInfo _cardVfxHighlightGoField;
    private static MethodInfo _cardVfxStopAllMethod;
    private static MethodInfo _cardVfxStopCardVfx2Method;
    private static MethodInfo _cardVfxPlayVfx2Method;
    private static MethodInfo _cardVfxStopVfxMethod;
    private static MethodInfo _cardVfxDelayAndPoolMethod;
    private static PropertyInfo _vfxGroupNameFieldProp;
    private static FieldInfo _vfxGroupNameField;
    private static FieldInfo _tieredGroupAssetsField;
    private static PropertyInfo _vfxAssetIdProp;
    private static FieldInfo _tieredAssetTierField;
    private static FieldInfo _itemVfxFusionGroupField;
    private static MethodInfo _itemVfxDisableAllMethod;
    private static FieldInfo _cardCtrlIsInUpgradePreviewField;
    private static Type _tooltipParentType;
    private static MethodInfo _tooltipParentHideCardMethod;
    private static int _staleFusionGlareBlockedCount;
    private static int _allTierStopCardVfxFixedCount;
    private static FieldInfo _vfxMgrEmittersField;
    private static FieldInfo _vfxMgrDirectorsField;
    private static MethodInfo _vfxMgrClearEmittersMethod;
    private static MethodInfo _vfxMgrClearDirectorsMethod;

    // #1595/#1596 + B115 沙暴黄雾/局内残留红线根治：
    //   1. SandstormController.OnCombatEnded 错误调用 StopCoroutine(SandstormCountdown()) 且未清子粒子/LineRenderer/TrailRenderer；
    //   2. BazaarVFXManager.sandstorm 为独立 PlayableDirector，仅 Stop() 未回零 Evaluate；
    //   3. VFXManager.emitters/playableDirectors 与 BazaarVFXManager.emitters/takeovers 跨战斗长驻，且 Emitter 弹体与光束
    //      （AnimatedLineRenderer / BeamRenderer / BeamEmitter / TrailRenderer）在战斗结束或提前取消时未统一熄灭；
    //   4. 诊断包 7 次 PooledScrollRectBase.HandleNavigation 越界异常（原版基类漏了 index - 1 < parent.childCount）。
    private static Type _sandstormType;
    private static FieldInfo _sandstormDirectorField;
    private static MethodInfo _sandstormOnCombatEndedMethod;
    private static Type _bazaarVfxMgrType;
    private static FieldInfo _bazaarVfxMgrSandstormField;
    private static FieldInfo _bazaarVfxMgrEmittersField;
    private static FieldInfo _bazaarVfxMgrTakeoversField;
    private static MethodInfo _bazaarVfxMgrCombatPlaybackDoneMethod;
    private static FieldInfo _bazaarVfxMgrInstanceField;
    private static Type _animatedLineType;
    private static FieldInfo _animatedLineRendererField;
    private static Type _beamRendererType;
    private static FieldInfo _beamRendererMeshField;
    private static Type _beamEmitterType;
    private static FieldInfo _beamEmitterBeamsField;
    private static Type _skillVfxCtrlType;
    private static FieldInfo _skillVfxPickerBeamField;
    private static MethodInfo _itemVfxResetCooldownMethod;
    private static Type _abilityVfxType;
    private static FieldInfo _abilityVfxEmitterField;
    private static FieldInfo _abilityVfxProjectileField;
    private static FieldInfo _abilityVfxDirectorField;
    private static PropertyInfo _abilityVfxDataProp;
    private static FieldInfo _abilityVfxInitializedField;
    private static FieldInfo _abilityVfxProjectileLandedField;
    private static FieldInfo _abilityVfxDirectorFinishedField;
    private static MethodInfo _abilityVfxPlay2Method;
    private static MethodInfo _hitStunApplyModifierMethod;
    private static MethodInfo _pauseAvfxApplyModifierMethod;
    private static MethodInfo _animatedLineStartAnimsMethod;
    private static MethodInfo _beamRendererStartAnimsMethod;
    private static MethodInfo _itemPlayEnchantVisualMethod;
    private static MethodInfo _qualitySettingsApplyQualityMethod;
    private static Type _pooledScrollRectBaseType;
    private static FieldInfo _pooledScrollDataProviderField;
    private static MethodInfo _pooledScrollHandleNavMethod;
    private static MethodInfo _pooledScrollTotalElementsGetter;
    private static MethodInfo _pooledScrollUpdateActiveMethod;
    private static PropertyInfo _playableDirectorTimeProp;
    private static MethodInfo _playableDirectorStopMethod;
    private static MethodInfo _playableDirectorEvaluateMethod;
    private static PropertyInfo _playableDirectorAssetProp;
    private static MethodInfo _playableDirectorGetBindingMethod;
    private static PropertyInfo _playableAssetOutputsProp;
    private static PropertyInfo _playableBindingSourceObjProp;
    private static MethodInfo _timelineGetOutputTrackCountMethod;
    private static MethodInfo _timelineGetOutputTrackMethod;
    private static Type _injectedPickerType;
    private static FieldInfo _injectedPickerDirectorField;
    // BUG-FH3L / Bug-08：Projectile 脏 IsAnimating / 失活弹体 / startEventDelay 醒来失活防协程报错与 10s 超时
    private static Type _projectileType;
    private static FieldInfo _projEmitterField;
    private static FieldInfo _projIsAnimatingField;
    private static FieldInfo _projTravelTimeField;
    private static FieldInfo _projStartEventDelayField;
    private static FieldInfo _projOnImpactField;
    private static MethodInfo _projPlayMethod;
    private static MethodInfo _projCleanupImpactMethod;
    private static MethodInfo _projInvokeImpactMethod;
    private static MethodInfo _projInvokeEndMethod;
    private static MethodInfo _combatStateOnExitMethod;
    private static int _projPlayTimeoutGuardedCount;
    private static int _projInactiveCoroutineGuardedCount;
    private static int _b172CombatEnchantSuppressedCount;
    private static int _cardVfxNullStopGuardedCount;
    private static int _pooledScrollNullProviderGuardedCount;

    // #2651-B：L2 深度无缝重进人物头像下方经验条防隐形根钩子与幂等对账句柄
    private static Type _boardUiCtrlType;
    private static FieldInfo _boardUiExpBarField;
    private static MethodInfo _boardUiInitPlayerMethod;
    private static MethodInfo _bmOnPlayerPortraitPlacedMethod;
    private static MethodInfo _bmIsPlayerCarpetActiveMethod;
    private static FieldInfo _bmPlayerPortraitField;
    private static Type _expBarCtrlType;
    private static MethodInfo _expBarUpdateUiMethod;
    private static MethodInfo _expBarToggleMethod;
    private static MethodInfo _expBarGetBarMethod;
    private static int _playerPortraitPlacedThisRun;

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
                _cardVfxTieredGroupsField = _cardVfxType.GetField("tieredVFXAssetGroups", anyInst);
                _cardVfxUpgradeGroupField = _cardVfxType.GetField("UpgradeVFXAssets", anyInst);
                _cardVfxVfxRootField = _cardVfxType.GetField("VFXRoot", anyInst);
                _cardVfxAltVfxRootField = _cardVfxType.GetField("AlternateVFXRoot", anyInst);
                _cardVfxCardCtrlField = _cardVfxType.GetField("_cardController", anyInst);
                _cardVfxHintEffectField = _cardVfxType.GetField("hintEffectVFX", anyInst);
                _cardVfxHintPrereqField = _cardVfxType.GetField("hintPrereqVFX", anyInst);
                _cardVfxHintTriggerField = _cardVfxType.GetField("hintTriggerVFX", anyInst);
                _cardVfxHighlightGoField = _cardVfxType.GetField("HighlightVFX", anyInst);
                _cardVfxStopAllMethod = _cardVfxType.GetMethod("StopAllVFXAssets", anyInst, null, Type.EmptyTypes, null);
                _cardVfxStopCardVfx2Method = _cardVfxType.GetMethod("StopCardVFX", anyInst, null, new[] { typeof(string), typeof(bool) }, null);
                _cardVfxPlayVfx2Method = _cardVfxType.GetMethod("PlayVFX", anyInst, null, new[] { typeof(ParticleSystem), typeof(string) }, null);
                _cardVfxStopVfxMethod = _cardVfxType.GetMethod("StopVFX", anyInst, null, new[] { typeof(ParticleSystem) }, null);
                _cardVfxDelayAndPoolMethod = _cardVfxType.GetMethod("DelayAndPoolVFX", anyInst, null, new[] { typeof(string), typeof(TimeSpan) }, null);
                var tieredGroupType = _cardVfxUpgradeGroupField?.FieldType;
                if (tieredGroupType != null)
                {
                    _vfxGroupNameField = tieredGroupType.GetField("Name", anyInst | BindingFlags.FlattenHierarchy);
                    _vfxGroupNameFieldProp = tieredGroupType.GetProperty("Name", anyInst | BindingFlags.FlattenHierarchy);
                    _tieredGroupAssetsField = tieredGroupType.GetField("VFXAssets", anyInst);
                    var elemType = _tieredGroupAssetsField?.FieldType?.GetElementType();
                    if (elemType != null)
                    {
                        _vfxAssetIdProp = elemType.GetProperty("ID", anyInst | BindingFlags.FlattenHierarchy);
                        _tieredAssetTierField = elemType.GetField("Tier", anyInst | BindingFlags.FlattenHierarchy);
                    }
                }
            }
        }
        if (_itemVfxType == null)
        {
            _itemVfxType = GameInspector.FindTypeSafe("TheBazaar.Game.Cards.ItemVFXController", "ItemVFXController");
            if (_itemVfxType != null)
            {
                _itemVfxFusionGroupField = _itemVfxType.GetField("fusionVFXAssetGroup", anyInst);
                _itemVfxDisableAllMethod = _itemVfxType.GetMethod("DisableAllVFX", anyInst, null, Type.EmptyTypes, null);
                _itemVfxResetCooldownMethod = _itemVfxType.GetMethod("ResetCooldownVFX", anyInst, null, Type.EmptyTypes, null);
            }
        }
        if (_cardCtrlIsInUpgradePreviewField == null)
        {
            _cardCtrlIsInUpgradePreviewField = typeof(CardController).GetField("_isInUpgradePreview", anyInst);
        }
        if (_tooltipParentType == null)
        {
            _tooltipParentType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.TooltipParentComponent", "TooltipParentComponent");
            if (_tooltipParentType != null)
            {
                _tooltipParentHideCardMethod = _tooltipParentType.GetMethod(
                    "HideCardTooltipController",
                    anyInst | BindingFlags.DeclaredOnly,
                    null,
                    Type.EmptyTypes,
                    null);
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
        if (_bazaarVfxMgrType == null)
        {
            _bazaarVfxMgrType = GameInspector.FindTypeSafe("TheBazaar.BazaarVFXManager", "BazaarVFXManager");
            if (_bazaarVfxMgrType != null)
            {
                const BindingFlags anyStaticFlat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                _bazaarVfxMgrSandstormField = _bazaarVfxMgrType.GetField("sandstorm", anyInst);
                _bazaarVfxMgrEmittersField = _bazaarVfxMgrType.GetField("emitters", anyInst);
                _bazaarVfxMgrTakeoversField = _bazaarVfxMgrType.GetField("takeovers", anyInst);
                _bazaarVfxMgrCombatPlaybackDoneMethod = _bazaarVfxMgrType.GetMethod("CombatPlaybackDone", anyInst);
                _bazaarVfxMgrInstanceField = _bazaarVfxMgrType.GetField("Instance", anyStaticFlat);
            }
        }
        if (_animatedLineType == null)
        {
            _animatedLineType = GameInspector.FindTypeSafe("AnimatedLineRenderer", "TheBazaar.AnimatedLineRenderer");
            if (_animatedLineType != null)
            {
                _animatedLineRendererField = _animatedLineType.GetField("line", anyInst);
            }
        }
        if (_beamRendererType == null)
        {
            _beamRendererType = GameInspector.FindTypeSafe("BeamRenderer", "TheBazaar.BeamRenderer");
            if (_beamRendererType != null)
            {
                _beamRendererMeshField = _beamRendererType.GetField("meshRenderer", anyInst);
            }
        }
        if (_beamEmitterType == null)
        {
            _beamEmitterType = GameInspector.FindTypeSafe("BeamEmitter", "TheBazaar.BeamEmitter");
            if (_beamEmitterType != null)
            {
                _beamEmitterBeamsField = _beamEmitterType.GetField("beams", anyInst);
            }
        }
        if (_skillVfxCtrlType == null)
        {
            _skillVfxCtrlType = GameInspector.FindTypeSafe("SkillVFXController", "TheBazaar.SkillVFXController");
            if (_skillVfxCtrlType != null)
            {
                _skillVfxPickerBeamField = _skillVfxCtrlType.GetField("pickerBeam", anyInst);
            }
        }
        if (_abilityVfxType == null)
        {
            _abilityVfxType = GameInspector.FindTypeSafe("TheBazaar.AbilityVFX", "AbilityVFX");
            if (_abilityVfxType != null)
            {
                _abilityVfxEmitterField = _abilityVfxType.GetField("emitter", anyInst);
                _abilityVfxProjectileField = _abilityVfxType.GetField("projectile", anyInst);
                _abilityVfxDirectorField = _abilityVfxType.GetField("playableDirector", anyInst);
                _abilityVfxDataProp = _abilityVfxType.GetProperty("data", anyInst);
                _abilityVfxInitializedField = _abilityVfxType.GetField("initialized", anyInst);
                _abilityVfxProjectileLandedField = _abilityVfxType.GetField("projectileLanded", anyInst);
                _abilityVfxDirectorFinishedField = _abilityVfxType.GetField("directorFinished", anyInst);
                _abilityVfxPlay2Method = _abilityVfxType.GetMethod("Play", anyInst, null, new[] { typeof(Vector3), typeof(Vector3) }, null);
            }
            var hitStunType = GameInspector.FindTypeSafe("TheBazaar.HitStunAVFXMod", "HitStunAVFXMod");
            if (hitStunType != null)
            {
                _hitStunApplyModifierMethod = hitStunType.GetMethod("ApplyModifier", anyInst | BindingFlags.DeclaredOnly);
            }
            var pauseAvfxType = GameInspector.FindTypeSafe("TheBazaar.PauseAVFXMod", "PauseAVFXMod");
            if (pauseAvfxType != null)
            {
                _pauseAvfxApplyModifierMethod = pauseAvfxType.GetMethod("ApplyModifier", anyInst | BindingFlags.DeclaredOnly);
            }
        }
        if (_animatedLineStartAnimsMethod == null && _animatedLineType != null)
        {
            _animatedLineStartAnimsMethod = _animatedLineType.GetMethod("StartAnimations", anyInst, null, Type.EmptyTypes, null);
        }
        if (_beamRendererStartAnimsMethod == null && _beamRendererType != null)
        {
            _beamRendererStartAnimsMethod = _beamRendererType.GetMethod("StartAnimations", anyInst, null, Type.EmptyTypes, null);
        }
        if (_itemPlayEnchantVisualMethod == null)
        {
            _itemPlayEnchantVisualMethod = typeof(ItemController).GetMethod(
                "PlayEnchantmentVisual",
                anyInst,
                null,
                new[] { typeof(EEnchantmentType), typeof(CancellationToken) },
                null);
        }
        if (_qualitySettingsApplyQualityMethod == null)
        {
            var qsType = GameInspector.FindTypeSafe("TheBazaar.QualityFramework.QualitySettings");
            if (qsType != null)
            {
                foreach (var m in qsType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name == "ApplyQuality")
                    {
                        var ps = m.GetParameters();
                        if (ps.Length >= 1 && ps[0].ParameterType == typeof(GameObject))
                        {
                            _qualitySettingsApplyQualityMethod = m;
                            break;
                        }
                    }
                }
            }
        }
        if (_pooledScrollRectBaseType == null)
        {
            _pooledScrollRectBaseType = GameInspector.FindTypeSafe("TheBazaar.UI.PooledScrollRectBase", "PooledScrollRectBase");
            var pooledElemType = GameInspector.FindTypeSafe("TheBazaar.UI.PooledUIElement", "PooledUIElement");
            if (_pooledScrollRectBaseType != null)
            {
                _pooledScrollDataProviderField = _pooledScrollRectBaseType.GetField("DataProvider", anyInst);
                _pooledScrollTotalElementsGetter = _pooledScrollRectBaseType
                    .GetProperty("TotalElementsCount", anyInst | BindingFlags.DeclaredOnly)
                    ?.GetGetMethod(nonPublic: true);
                _pooledScrollUpdateActiveMethod = _pooledScrollRectBaseType.GetMethod(
                    "UpdateActiveElements",
                    anyInst | BindingFlags.DeclaredOnly,
                    null,
                    Type.EmptyTypes,
                    null);
                if (pooledElemType != null)
                {
                    _pooledScrollHandleNavMethod = _pooledScrollRectBaseType.GetMethod(
                        "HandleNavigation",
                        anyInst | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(int), pooledElemType },
                        null);
                }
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
                _playableDirectorAssetProp = directorType.GetProperty("playableAsset", anyInst);
                _playableDirectorGetBindingMethod = directorType.GetMethod("GetGenericBinding", anyInst, null, new[] { typeof(UnityEngine.Object) }, null);
            }
            var playableAssetType = GameInspector.FindTypeSafe("UnityEngine.Playables.PlayableAsset");
            if (playableAssetType != null)
            {
                _playableAssetOutputsProp = playableAssetType.GetProperty("outputs", anyInst);
            }
            var playableBindingType = GameInspector.FindTypeSafe("UnityEngine.Playables.PlayableBinding");
            if (playableBindingType != null)
            {
                _playableBindingSourceObjProp = playableBindingType.GetProperty("sourceObject", anyInst);
            }
            var timelineAssetType = GameInspector.FindTypeSafe("UnityEngine.Timeline.TimelineAsset");
            if (timelineAssetType != null)
            {
                _timelineGetOutputTrackCountMethod = timelineAssetType
                    .GetProperty("outputTrackCount", anyInst)
                    ?.GetGetMethod(nonPublic: true);
                _timelineGetOutputTrackMethod = timelineAssetType.GetMethod("GetOutputTrack", anyInst, null, new[] { typeof(int) }, null);
            }
        }
        if (_injectedPickerType == null)
        {
            _injectedPickerType = GameInspector.FindTypeSafe("TheBazaar.InjectedEncounterPickerMapController", "InjectedEncounterPickerMapController");
            if (_injectedPickerType != null)
            {
                _injectedPickerDirectorField = _injectedPickerType.GetField("director", anyInst);
            }
        }
        if (_projectileType == null)
        {
            _projectileType = GameInspector.FindTypeSafe("Projectile", "TheBazaar.Projectile");
            if (_projectileType != null)
            {
                _projEmitterField = _projectileType.GetField("emitter", anyInst);
                _projIsAnimatingField = _projectileType.GetField("<IsAnimating>k__BackingField", anyInst);
                _projTravelTimeField = _projectileType.GetField("travelTime", anyInst);
                _projStartEventDelayField = _projectileType.GetField("startEventDelay", anyInst);
                _projOnImpactField = _projectileType.GetField("OnProjectileImpact", anyInst);
                _projPlayMethod = _projectileType.GetMethod("Play", anyInst, null, new[] { typeof(Vector3), typeof(Vector3) }, null);
                _projCleanupImpactMethod = _projectileType.GetMethod("CleanupImpact", anyInst, null, Type.EmptyTypes, null);
                _projInvokeImpactMethod = _projectileType.GetMethod("InvokeImpactEvent", anyInst, null, Type.EmptyTypes, null);
                _projInvokeEndMethod = _projectileType.GetMethod("InvokeEndEvent", anyInst, null, Type.EmptyTypes, null);
            }
        }
        if (_combatStateOnExitMethod == null)
        {
            _combatStateOnExitMethod = typeof(CombatState).GetMethod("OnExit", anyInst | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
        }
        if (_soundMenuHandlerType == null)
            _soundMenuHandlerType = GameInspector.FindTypeSafe("TheBazaar.SoundMenuHandler", "SoundMenuHandler");
        if (_soundEventListenerType == null)
            _soundEventListenerType = GameInspector.FindTypeSafe("TheBazaar.SoundEventListener", "SoundEventListener");
        if (_soundMgrPauseBussesMethod == null)
            _soundMgrPauseBussesMethod = typeof(SoundManager).GetMethod("PauseBusses", anyInst, null, new[] { typeof(bool) }, null);

        if (_boardUiCtrlType == null)
        {
            _boardUiCtrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Components.BoardUIController", "BoardUIController");
            var playerType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Player", "Player");
            if (_boardUiCtrlType != null)
            {
                _boardUiExpBarField = _boardUiCtrlType.GetField("ExperienceBar", anyInst);
                if (playerType != null)
                {
                    _boardUiInitPlayerMethod = _boardUiCtrlType.GetMethod(
                        "Init",
                        anyInst | BindingFlags.DeclaredOnly,
                        null,
                        new[] { playerType },
                        null);
                }
            }
            _expBarCtrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Components.ExperienceBarController", "ExperienceBarController");
            if (_expBarCtrlType != null)
            {
                if (playerType != null)
                {
                    _expBarUpdateUiMethod = _expBarCtrlType.GetMethod("UpdateUI", anyInst, null, new[] { playerType }, null);
                }
                _expBarToggleMethod = _expBarCtrlType.GetMethod("ToggleExperienceBarAndText", anyInst, null, new[] { typeof(bool) }, null);
                _expBarGetBarMethod = _expBarCtrlType.GetMethod("GetBar", anyInst, null, Type.EmptyTypes, null);
            }
            var bmType = typeof(BoardManager);
            _bmOnPlayerPortraitPlacedMethod = bmType.GetMethod("OnPlayerPortraitPlaced", anyInst | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            _bmIsPlayerCarpetActiveMethod = bmType.GetMethod("IsPlayerCarpetActive", anyInst, null, Type.EmptyTypes, null);
            _bmPlayerPortraitField = bmType.GetField("playerPortrait", anyInst);
        }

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

        // 2. 修复 CardVFXController.Cleanup 将未 StopEmittingAndClear 的粒子回池及未取消在途 _ctsPS 导致的叠糊，
        //    并补齐 B146：StopAllVFXAssets 漏清 tieredVFXAssetGroups（含 UpgradeVFXAssets）与 DelayAndPoolVFX 回池前漏停粒子
        var cardCleanup = _cardVfxType?.GetMethod("Cleanup", declaredInst, null, Type.EmptyTypes, null);
        if (cardCleanup != null)
        {
            patcher.TryPatchMethod(
                cardCleanup,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardVfxCleanupSanitizePrefix)),
                optional: true,
                label: "Hygiene.B040.CardVFXController.Cleanup");
        }
        if (_cardVfxStopAllMethod != null)
        {
            patcher.TryPatchMethod(
                _cardVfxStopAllMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardVfxStopAllAssetsPostfix)),
                optional: true,
                label: "Hygiene.B146.CardVFXController.StopAllVFXAssets");
        }
        if (_cardVfxDelayAndPoolMethod != null)
        {
            patcher.TryPatchMethod(
                _cardVfxDelayAndPoolMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardVfxDelayAndPoolPostfix)),
                optional: true,
                label: "Hygiene.B146.CardVFXController.DelayAndPoolVFX");
        }
        // 2b. BUG-YEWW 根治：
        //     - StopCardVFX(string, bool) Postfix：原版 StopTierVFX 仅查当前品阶（如升白银后只查 FusionCardGlare_Silver），
        //       彻底漏停旧阶 FusionCardGlare_Bronze 导致蓝色向上升级箭头永久常驻；此处统一扫停同名分级组全部品阶实例；
        //     - PlayVFX(ParticleSystem, string) Prefix：阻断已失去可融合资格后才异步加载完成的陈旧 FusionCardGlare 回播；
        //     - TooltipParentComponent.HideCardTooltipController Postfix：非拖拽且无锁弹窗收起时同步清掉孤立的联动绿框。
        if (_cardVfxStopCardVfx2Method != null)
        {
            patcher.TryPatchMethod(
                _cardVfxStopCardVfx2Method,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardVfxStopCardVfxAllTiersPostfix)),
                optional: true,
                label: "Hygiene.YEWW.CardVFXController.StopCardVFX");
        }
        if (_cardVfxPlayVfx2Method != null)
        {
            patcher.TryPatchMethod(
                _cardVfxPlayVfx2Method,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardVfxPlayVfxStaleGlareGuardPrefix)),
                optional: true,
                label: "Hygiene.YEWW.CardVFXController.PlayVFX");
        }
        if (_tooltipParentHideCardMethod != null)
        {
            patcher.TryPatchMethod(
                _tooltipParentHideCardMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(TooltipParentHideCardTooltipClearHintsPostfix)),
                optional: true,
                label: "Hygiene.YEWW.TooltipParentComponent.HideCardTooltipController");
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

        // 3b. 修复 SandstormController.OnCombatEnded 沙暴黄雾与红线特效残留（#1595/#1596/B115）
        if (_sandstormOnCombatEndedMethod != null)
        {
            patcher.TryPatchMethod(
                _sandstormOnCombatEndedMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(SandstormOnCombatEndedPostfix)),
                optional: true,
                label: "Hygiene.B040.SandstormController.OnCombatEnded");
        }

        // 3c. B115：BazaarVFXManager.CombatPlaybackDone 同步归零独立 sandstorm PlayableDirector 并清扫战斗光束/拖尾残留
        if (_bazaarVfxMgrCombatPlaybackDoneMethod != null)
        {
            patcher.TryPatchMethod(
                _bazaarVfxMgrCombatPlaybackDoneMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(BazaarVfxCombatPlaybackDonePostfix)),
                optional: true,
                label: "Hygiene.B115.BazaarVFXManager.CombatPlaybackDone");
        }

        // 3d. 诊断包 7 次 PooledScrollRectBase.HandleNavigation 越界异常 + B145 PooledScrollRectBase.DataProvider 空引用根治
        if (_pooledScrollHandleNavMethod != null)
        {
            patcher.TryPatchMethod(
                _pooledScrollHandleNavMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(PooledScrollHandleNavigationPrefix)),
                optional: true,
                label: "Hygiene.B115.PooledScrollRectBase.HandleNavigation");
        }
        if (_pooledScrollTotalElementsGetter != null)
        {
            patcher.TryPatchMethod(
                _pooledScrollTotalElementsGetter,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(PooledScrollGetTotalElementsCountPrefix)),
                optional: true,
                label: "Hygiene.B145.PooledScrollRectBase.get_TotalElementsCount");
        }
        if (_pooledScrollUpdateActiveMethod != null)
        {
            patcher.TryPatchMethod(
                _pooledScrollUpdateActiveMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(PooledScrollUpdateActiveElementsPrefix)),
                optional: true,
                label: "Hygiene.B145.PooledScrollRectBase.UpdateActiveElements");
        }

        // 3e. BUG-FH3L：CardVFXController.StopVFX(null) 空引用护盾 + Projectile.Play 失活/脏 IsAnimating 10s 超时根治 + CombatState.OnExit 幂等沙暴清理
        if (_cardVfxStopVfxMethod != null)
        {
            patcher.TryPatchMethod(
                _cardVfxStopVfxMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardVfxStopVfxNullGuardPrefix)),
                optional: true,
                label: "Hygiene.FH3L.CardVFXController.StopVFX");
        }
        if (_projPlayMethod != null)
        {
            patcher.TryPatchMethod(
                _projPlayMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(ProjectilePlayGuardPrefix)),
                optional: true,
                label: "Hygiene.FH3L.Projectile.Play");
        }
        if (_combatStateOnExitMethod != null)
        {
            patcher.TryPatchMethod(
                _combatStateOnExitMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CombatStateOnExitSandstormPostfix)),
                optional: true,
                label: "Hygiene.FH3L.CombatState.OnExit");
        }

        // 3f. Bug-08 A（Projectile_*_PV(Clone) 失活物体启动协程报错根治）+ B172（战中附魔/缩小特写遮挡战场根治）+ QualitySettings 空对象 NRE 防护
        if (_abilityVfxPlay2Method != null)
        {
            patcher.TryPatchMethod(
                _abilityVfxPlay2Method,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(AbilityVfxPlay2ActiveGuardPrefix)),
                optional: true,
                label: "Hygiene.Bug08.AbilityVFX.Play2");
        }
        if (_hitStunApplyModifierMethod != null)
        {
            patcher.TryPatchMethod(
                _hitStunApplyModifierMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(AvfxModRequireActiveAbilityVfxPrefix)),
                optional: true,
                label: "Hygiene.Bug08.HitStunAVFXMod.ApplyModifier");
        }
        if (_pauseAvfxApplyModifierMethod != null)
        {
            patcher.TryPatchMethod(
                _pauseAvfxApplyModifierMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(AvfxModRequireActiveAbilityVfxPrefix)),
                optional: true,
                label: "Hygiene.Bug08.PauseAVFXMod.ApplyModifier");
        }
        if (_animatedLineStartAnimsMethod != null)
        {
            patcher.TryPatchMethod(
                _animatedLineStartAnimsMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(RequireActiveMonoBehaviourPrefix)),
                optional: true,
                label: "Hygiene.Bug08.AnimatedLineRenderer.StartAnimations");
        }
        if (_beamRendererStartAnimsMethod != null)
        {
            patcher.TryPatchMethod(
                _beamRendererStartAnimsMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(RequireActiveMonoBehaviourPrefix)),
                optional: true,
                label: "Hygiene.Bug08.BeamRenderer.StartAnimations");
        }
        if (_itemPlayEnchantVisualMethod != null)
        {
            patcher.TryPatchMethod(
                _itemPlayEnchantVisualMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(ItemControllerPlayEnchantmentVisualCombatGuardPrefix)),
                optional: true,
                label: "Hygiene.B172.ItemController.PlayEnchantmentVisual");
        }
        if (_qualitySettingsApplyQualityMethod != null)
        {
            patcher.TryPatchMethod(
                _qualitySettingsApplyQualityMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(QualitySettingsApplyQualityNullGuardPrefix)),
                optional: true,
                label: "Hygiene.Bug783J.QualitySettings.ApplyQuality");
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
        // BUG-UL5U：与 Android B032.CardController.ShowTooltips + Fusion.CardTooltipCtrl.OnFadeOutComplete 双端对称，
        // 展示前驱逐已完结/入池 _cardTooltipDataModel，并拦截滞后 OnFadeOutComplete 覆盖活跃详情窗
        var showTooltipsMethod = ccType.GetMethod("ShowTooltips", declaredInst, null, Type.EmptyTypes, null);
        if (showTooltipsMethod != null)
        {
            patcher.TryPatchMethod(
                showTooltipsMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardControllerShowTooltipsPrefix)),
                optional: true,
                label: "Hygiene.UL5U.CardController.ShowTooltips");
        }
        var ttcType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.CardTooltipController", "CardTooltipController");
        var onFadeOutCompleteMethod = ttcType != null
            ? AccessTools.Method(ttcType, "OnFadeOutComplete", Type.EmptyTypes)
            : null;
        if (onFadeOutCompleteMethod != null)
        {
            patcher.TryPatchMethod(
                onFadeOutCompleteMethod,
                prefix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardTooltipOnFadeOutCompletePrefix)),
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(CardTooltipOnFadeOutCompletePostfix)),
                optional: true,
                label: "Hygiene.UL5U.CardTooltipController.OnFadeOutComplete");
        }

        // 6. #2651-B 根治 L2 深度无缝重进人物头像下方经验条因 Init/PlayerPortraitPlaced 竞态永久隐藏
        if (_boardUiInitPlayerMethod != null)
        {
            patcher.TryPatchMethod(
                _boardUiInitPlayerMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(BoardUiControllerInitPlayerPostfix)),
                optional: true,
                label: "Hygiene.B116.BoardUIController.Init");
        }
        if (_bmOnPlayerPortraitPlacedMethod != null)
        {
            patcher.TryPatchMethod(
                _bmOnPlayerPortraitPlacedMethod,
                postfix: AccessTools.Method(typeof(ClientVfxAudioHygiene), nameof(BoardManagerOnPlayerPortraitPlacedPostfix)),
                optional: true,
                label: "Hygiene.B116.BoardManager.OnPlayerPortraitPlaced");
        }
    }

    internal static void ResetPlayerPortraitPlacedTracking()
    {
        Interlocked.Exchange(ref _playerPortraitPlacedThisRun, 0);
    }

    private static void BoardUiControllerInitPlayerPostfix(object __instance, object player)
    {
        try
        {
            if (__instance == null || player == null || !ReferenceEquals(player, Data.Run?.Player))
                return;
            // 若 BoardUIController.Init 晚于 OnPlayerPortraitPlaced 执行，原版第 185 行会把经验条重新关灯且永不再收事件；
            // 此处按真值表即时补刷显形
            ReconcilePlayerExperienceBarVisibility(explicitBoardUi: __instance);
        }
        catch { }
    }

    private static void BoardManagerOnPlayerPortraitPlacedPostfix()
    {
        try
        {
            Interlocked.Exchange(ref _playerPortraitPlacedThisRun, 1);
            ReconcilePlayerExperienceBarVisibility(explicitBoardUi: null);
        }
        catch { }
    }

    /// <summary>
    /// #2651-B 幂等经验条可见性对账（零 Update 轮询，供原版根钩子与 L2 重进就绪回调共用）：
    /// 仅在棋盘就绪、玩家头像已落位可见、非 PVP 铺地毯隐藏期且经验条仍隐藏时，强制刷新数据并重新点亮经验条与等级文字。
    /// </summary>
    internal static void ReconcilePlayerExperienceBarVisibility(object explicitBoardUi = null)
    {
        try
        {
            EnsureMetadataBound();
            var bm = Singleton<BoardManager>.Instance;
            var player = Data.Run?.Player;
            bool boardReady = bm != null && bm.IsInitialized && player != null;
            if (!boardReady) return;

            bool portraitVisible = Volatile.Read(ref _playerPortraitPlacedThisRun) != 0;
            if (!portraitVisible && _bmIsPlayerCarpetActiveMethod != null)
            {
                try
                {
                    if (_bmIsPlayerCarpetActiveMethod.Invoke(bm, null) is bool active && active)
                        portraitVisible = true;
                }
                catch { }
            }
            if (!portraitVisible && _bmPlayerPortraitField?.GetValue(bm) is GameObject portraitGo && portraitGo != null && portraitGo.activeInHierarchy)
            {
                portraitVisible = true;
            }

            string curAppState = GameInspector.GetAppStateName() ?? string.Empty;
            bool isPvpCarpetHiding = string.Equals(curAppState, "PVPCombatState", StringComparison.Ordinal)
                && !portraitVisible;

            object expBar = null;
            if (explicitBoardUi != null && _boardUiExpBarField != null)
            {
                expBar = _boardUiExpBarField.GetValue(explicitBoardUi);
            }
            if (expBar == null)
            {
                expBar = Data.PlayerExperienceBar;
            }
            if (expBar == null)
            {
                var gsm = Singleton<GameServiceManager>.Instance;
                if (gsm != null && gsm.playerBoardUI != null && _boardUiExpBarField != null)
                {
                    expBar = _boardUiExpBarField.GetValue(gsm.playerBoardUI);
                }
            }
            if (expBar == null || (expBar is UnityEngine.Object euo && euo == null))
                return;

            bool barVisible = false;
            if (_expBarGetBarMethod != null && _expBarCtrlType != null && _expBarCtrlType.IsInstanceOfType(expBar))
            {
                if (_expBarGetBarMethod.Invoke(expBar, null) is GameObject barGo && barGo != null)
                {
                    barVisible = barGo.activeInHierarchy;
                }
            }

            if (!ClientLifecycleDecisionMath.ShouldForceRevealPlayerExperienceBar(
                isInRunBoardReady: boardReady,
                isPlayerPortraitPlacedOrVisible: portraitVisible,
                isPvpCarpetHidingPhase: isPvpCarpetHiding,
                isExperienceBarVisible: barVisible))
            {
                return;
            }

            if (_expBarCtrlType != null && _expBarCtrlType.IsInstanceOfType(expBar))
            {
                try { _expBarUpdateUiMethod?.Invoke(expBar, new object[] { player }); } catch { }
                try { _expBarToggleMethod?.Invoke(expBar, new object[] { true }); } catch { }
            }
            else if (expBar is TheBazaar.SequenceFramework.VisualSequences.IPlayerExperienceBar ifaceBar)
            {
                try { ifaceBar.ToggleExperienceBarAndText(true); } catch { }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("ClientVfxAudioHygiene.ReconcilePlayerExperienceBarVisibility", ex);
        }
    }

    private static void CardControllerTwoStepTapPrefix(CardController __instance)
        => ClientLifecycleTruth.ReconcileCardPreviewStateBeforeTwoStepTap(__instance);

    private static void CardControllerShowTooltipsPrefix(CardController __instance)
    {
        ClientLifecycleTruth.NotifyShowTooltipsAttempt();
        ClientLifecycleTruth.ReconcileTooltipNodeSequenceBeforeShow();
    }

    [HarmonyPriority(Priority.High)]
    private static bool CardTooltipOnFadeOutCompletePrefix(object __instance)
        => ClientLifecycleTruth.OnPrimaryTooltipFadeOutPreCheck(__instance);

    [HarmonyPriority(Priority.High)]
    private static void CardTooltipOnFadeOutCompletePostfix(object __instance)
        => ClientLifecycleTruth.OnPrimaryTooltipFadeOutCompleted(__instance);

    private static void ItemVfxOnDestroyShadowedBasePostfix(object __instance)
    {
        if (__instance == null) return;
        try
        {
            EnsureMetadataBound();
            CancelAndReplaceOrDisposeCts(__instance, disposeOnly: true);
            ClearLoadingTasks(__instance);
            StopAndDeactivateTieredVfxGroups(__instance, destroyGameObjects: true);
            StopAndClearLoadedParticles(__instance, destroyGameObjects: true);
            StopAndDeactivateCardVfxRoots(__instance, destroyGameObjects: true, onlyUpgradeOrTiered: false);
        }
        catch { }
    }

    private static void CardVfxCleanupSanitizePrefix(object __instance)
    {
        if (__instance == null) return;
        try
        {
            EnsureMetadataBound();
            // 控制器归池复用：必须取消旧 _ctsPS 阻断旧异步粒子落位，并换入全新 CTS 确保复用后仍可正常加载特效；
            // 同时停播内置 hintEffectVFX/hintPrereqVFX/hintTriggerVFX 与 HighlightVFX 并清 _isInUpgradePreview，
            // 彻底根治 CardsPendingRemovalTriggerComponent 先 RemoveCardController 再 ClearCardHighlights 导致的归池卡带脏绿框/融合标复用（BUG-YEWW）。
            CancelAndReplaceOrDisposeCts(__instance, disposeOnly: false);
            ClearLoadingTasks(__instance);
            StopCardHintAndHighlightVfx(__instance, onlyIfActive: false);
            if (_cardVfxCardCtrlField?.GetValue(__instance) is CardController ownerCtrl && ownerCtrl != null)
            {
                ResetUpgradePreviewFlagSafe(ownerCtrl);
            }
            StopAndDeactivateTieredVfxGroups(__instance, destroyGameObjects: false);
            StopAndClearLoadedParticles(__instance, destroyGameObjects: false);
            StopAndDeactivateCardVfxRoots(__instance, destroyGameObjects: false, onlyUpgradeOrTiered: false);
        }
        catch { }
    }

    private static void CardVfxStopAllAssetsPostfix(object __instance)
    {
        if (__instance == null) return;
        try
        {
            EnsureMetadataBound();
            StopCardHintAndHighlightVfx(__instance, onlyIfActive: false);
            StopAndDeactivateTieredVfxGroups(__instance, destroyGameObjects: false);
            StopAndDeactivateCardVfxRoots(__instance, destroyGameObjects: false, onlyUpgradeOrTiered: true);
        }
        catch { }
    }

    private static void CardVfxStopCardVfxAllTiersPostfix(object __instance, string vfxName)
    {
        if (__instance == null || string.IsNullOrEmpty(vfxName)) return;
        try
        {
            EnsureMetadataBound();
            StopAllTiersOfCardVfxGroup(__instance, vfxName);
        }
        catch { }
    }

    private static bool IsFusionGlareVfxName(string vfxName)
    {
        return string.Equals(vfxName, "FusionCardGlare", StringComparison.Ordinal)
            || string.Equals(vfxName, "SkillFusionGlare", StringComparison.Ordinal);
    }

    private static bool CardVfxPlayVfxStaleGlareGuardPrefix(object __instance, ParticleSystem particle, string vfxName)
    {
        if (particle == null) return false;
        if (__instance == null || !IsFusionGlareVfxName(vfxName))
            return true;
        try
        {
            EnsureMetadataBound();
            var ownerCtrl = _cardVfxCardCtrlField?.GetValue(__instance) as CardController;
            bool shouldBlock = ownerCtrl == null
                || !ownerCtrl.isActiveAndEnabled
                || ownerCtrl.CardData == null
                || !ownerCtrl.CanFuse();
            if (!shouldBlock)
            {
                var curState = AppState.CurrentState;
                if (curState is CombatState or PVPCombatState or ReplayState)
                {
                    shouldBlock = true;
                }
            }
            if (shouldBlock)
            {
                StopAndDeactivateParticleSystem(particle, destroyGameObjects: false);
                Interlocked.Increment(ref _staleFusionGlareBlockedCount);
                return false;
            }
        }
        catch { }
        return true;
    }

    private static void TooltipParentHideCardTooltipClearHintsPostfix(object __instance)
    {
        try
        {
            if (CardController.IsAnyCardDragging || CardController.DraggedCard != null)
                return;
            if (__instance is TheBazaar.UI.Tooltips.TooltipParentComponent tp && tp != null)
            {
                if (tp.HasAnyLockedTooltipControllers() || tp.IsCardToCardTransitionActive)
                    return;
            }
            Singleton<BoardManager>.Instance?.ClearCardHighlights();
        }
        catch { }
    }

    /// <summary>
    /// BUG-YEWW 统一收口：安全停播原版 <c>CardVFXController</c> 预制体内建的 3 枚联动提示粒子
    /// （<c>hintEffectVFX</c>/<c>hintPrereqVFX</c>/<c>hintTriggerVFX</c>）与 <c>HighlightVFX</c> 根节点（永不 Destroy 预制体内置节点）。
    /// </summary>
    internal static void StopCardHintAndHighlightVfx(object cardVfx, bool onlyIfActive = false)
    {
        if (cardVfx == null || (cardVfx is UnityEngine.Object cuo && cuo == null)) return;
        try
        {
            EnsureMetadataBound();
            void StopHintPs(FieldInfo field)
            {
                if (field?.GetValue(cardVfx) is not ParticleSystem ps || ps == null) return;
                if (onlyIfActive && (ps.gameObject == null || (!ps.gameObject.activeSelf && !ps.isPlaying)))
                    return;
                StopAndDeactivateParticleSystem(ps, destroyGameObjects: false);
            }
            StopHintPs(_cardVfxHintEffectField);
            StopHintPs(_cardVfxHintPrereqField);
            StopHintPs(_cardVfxHintTriggerField);

            if (_cardVfxHighlightGoField?.GetValue(cardVfx) is GameObject hlGo && hlGo != null && hlGo.activeSelf)
            {
                try { hlGo.SetActive(false); } catch { }
            }
        }
        catch { }
    }

    /// <summary>BUG-YEWW：复位 <c>CardController._isInUpgradePreview</c>，防异常切态/融合/回池后 <c>CanFuse()</c> 永久粘滞为 true。</summary>
    internal static void ResetUpgradePreviewFlagSafe(CardController ctrl)
    {
        if (ctrl == null) return;
        try
        {
            EnsureMetadataBound();
            if (_cardCtrlIsInUpgradePreviewField?.GetValue(ctrl) is bool inPrev && inPrev)
            {
                _cardCtrlIsInUpgradePreviewField.SetValue(ctrl, false);
            }
        }
        catch { }
    }

    /// <summary>
    /// BUG-YEWW：遍历当前盘面全部活跃 <c>CardController</c>，兜底停掉未登记在 <c>_hintHighlights</c> 中的残留联动绿框粒子。
    /// 供 <c>BoardManager.ClearCardHighlights</c> Postfix 与视觉重置复用（零堆分配）。
    /// </summary>
    internal static void StopAllResidualCardHintVfxOnBoard()
    {
        try
        {
            var dict = Data.CardAndSkillLookup?.CardControllerDictionary;
            if (dict == null || dict.Count == 0) return;
            foreach (CardController cc in dict.Values)
            {
                if (cc == null) continue;
                var itemVfx = (cc as ItemController)?.CardVFXController;
                var skillVfx = (cc as SkillController)?.VfxSkillController;
                var baseVfx = cc.VFXController;
                if (itemVfx != null)
                {
                    StopCardHintAndHighlightVfx(itemVfx, onlyIfActive: true);
                }
                if (skillVfx != null && !ReferenceEquals(skillVfx, itemVfx))
                {
                    StopCardHintAndHighlightVfx(skillVfx, onlyIfActive: true);
                }
                if (baseVfx != null && !ReferenceEquals(baseVfx, itemVfx) && !ReferenceEquals(baseVfx, skillVfx))
                {
                    StopCardHintAndHighlightVfx(baseVfx, onlyIfActive: true);
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// BUG-YEWW：补齐原版 <c>CardVFXController.StopTierVFX</c> 仅按当前品阶查表的结构性盲区——
    /// 按 <paramref name="vfxName"/> 扫停 <c>loadedParticleSys</c> 中同名与全品阶后缀（<c>vfxName_*</c>）及对应 <c>TieredCardVFXAssetGroup</c> 全阶实例。
    /// </summary>
    internal static void StopAllTiersOfCardVfxGroup(object cardVfx, string vfxName)
    {
        if (cardVfx == null || string.IsNullOrEmpty(vfxName)) return;
        try
        {
            EnsureMetadataBound();
            string prefix = vfxName + "_";
            bool isFusionGlare = IsFusionGlareVfxName(vfxName);

            if (_cardVfxLoadedPsField?.GetValue(cardVfx) is IDictionary loadedDict && loadedDict.Count > 0)
            {
                var idsToStop = new HashSet<string>(StringComparer.Ordinal) { vfxName };
                void CollectTieredGroupIds(object groupObj)
                {
                    if (groupObj == null) return;
                    string grpName = _vfxGroupNameField?.GetValue(groupObj) as string
                        ?? _vfxGroupNameFieldProp?.GetValue(groupObj) as string;
                    if (!string.IsNullOrEmpty(grpName) && !string.Equals(grpName, vfxName, StringComparison.Ordinal))
                    {
                        if (!isFusionGlare) return;
                    }
                    if (_tieredGroupAssetsField?.GetValue(groupObj) is Array arr)
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            var asset = arr.GetValue(i);
                            if (asset == null) continue;
                            string id = _vfxAssetIdProp?.GetValue(asset) as string;
                            if (!string.IsNullOrEmpty(id))
                                idsToStop.Add(id);
                            if (!string.IsNullOrEmpty(grpName) && _tieredAssetTierField?.GetValue(asset) is object tierObj && tierObj != null)
                                idsToStop.Add(grpName + "_" + tierObj);
                        }
                    }
                }

                if (_cardVfxTieredGroupsField?.GetValue(cardVfx) is IDictionary tieredDict && tieredDict.Contains(vfxName))
                {
                    CollectTieredGroupIds(tieredDict[vfxName]);
                }
                if (isFusionGlare && _itemVfxType != null && _itemVfxType.IsInstanceOfType(cardVfx) && _itemVfxFusionGroupField != null)
                {
                    CollectTieredGroupIds(_itemVfxFusionGroupField.GetValue(cardVfx));
                }

                var toStop = new List<ParticleSystem>(4);
                foreach (DictionaryEntry de in loadedDict)
                {
                    if (de.Value is not ParticleSystem ps || ps == null) continue;
                    string key = de.Key as string ?? string.Empty;
                    if (idsToStop.Contains(key) || key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        toStop.Add(ps);
                    }
                }
                for (int i = 0; i < toStop.Count; i++)
                {
                    var ps = toStop[i];
                    if (ps != null && ps.gameObject != null && (ps.gameObject.activeSelf || ps.isPlaying))
                    {
                        StopAndDeactivateParticleSystem(ps, destroyGameObjects: false);
                        Interlocked.Increment(ref _allTierStopCardVfxFixedCount);
                    }
                }
            }

            if (isFusionGlare)
            {
                void SweepFusionGlareRoot(Transform root)
                {
                    if (root == null) return;
                    int cnt = root.childCount;
                    for (int i = 0; i < cnt; i++)
                    {
                        Transform child = root.GetChild(i);
                        if (child == null || child.gameObject == null || !child.gameObject.activeSelf) continue;
                        string nm = child.name ?? string.Empty;
                        if (nm.IndexOf("fusion", StringComparison.OrdinalIgnoreCase) < 0
                            || nm.IndexOf("glare", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        bool hasPoolable = child.gameObject.TryGetComponent<Poolable>(out var pl) && pl != null;
                        if (!ClientLifecycleDecisionMath.IsDynamicCardVfxRootDirectChild(nm, hasPoolable, onlyUpgradeOrTiered: true))
                            continue;
                        StopAndClearAllVisualEffectsUnder(child.gameObject, disableLineRenderers: false);
                        try { child.gameObject.SetActive(false); } catch { }
                    }
                }
                try { SweepFusionGlareRoot(_cardVfxVfxRootField?.GetValue(cardVfx) as Transform); } catch { }
                try { SweepFusionGlareRoot(_cardVfxAltVfxRootField?.GetValue(cardVfx) as Transform); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// BUG-YEWW：供 <c>BoardManager.OnCardFusedHandler</c> 唯一收口入口调用——
    /// 在融合发生时立即复位源卡/目标卡的 <c>_isInUpgradePreview</c>、全品阶熄灭旧阶 <c>FusionCardGlare</c> 与残留 Hint 绿框，
    /// 并调用 <c>BoardManager.ClearCardHighlights()</c> 避免原版仅 <c>HideTooltips()</c> 而遗留高亮。
    /// </summary>
    internal static void SanitizeFusionTransitionVisuals(BoardManager bm, CardController selectedCtrl, CardController fusedCtrl)
    {
        try
        {
            EnsureMetadataBound();
            void CleanVfx(object vfx)
            {
                if (vfx == null) return;
                StopAllTiersOfCardVfxGroup(vfx, "FusionCardGlare");
                StopAllTiersOfCardVfxGroup(vfx, "SkillFusionGlare");
                StopCardHintAndHighlightVfx(vfx, onlyIfActive: false);
            }
            void CleanOne(CardController cc)
            {
                if (cc == null) return;
                ResetUpgradePreviewFlagSafe(cc);
                var itemVfx = (cc as ItemController)?.CardVFXController;
                var skillVfx = (cc as SkillController)?.VfxSkillController;
                var baseVfx = cc.VFXController;
                if (itemVfx != null) CleanVfx(itemVfx);
                if (skillVfx != null && !ReferenceEquals(skillVfx, itemVfx)) CleanVfx(skillVfx);
                if (baseVfx != null && !ReferenceEquals(baseVfx, itemVfx) && !ReferenceEquals(baseVfx, skillVfx)) CleanVfx(baseVfx);
            }
            CleanOne(selectedCtrl);
            CleanOne(fusedCtrl);
            bm?.ClearCardHighlights();
        }
        catch { }
    }

    private static void CardVfxDelayAndPoolPostfix(object __instance, string vfxId, ref Task __result)
    {
        if (__instance == null || string.IsNullOrEmpty(vfxId) || __result == null) return;
        try
        {
            EnsureMetadataBound();
            ParticleSystem trackedPs = null;
            if (_cardVfxLoadedPsField?.GetValue(__instance) is IDictionary dict && dict.Contains(vfxId))
            {
                trackedPs = dict[vfxId] as ParticleSystem;
            }
            if (trackedPs == null) return;
            __result = WrapDelayAndPoolVfxCleanupAsync(__result, __instance, vfxId, trackedPs);
        }
        catch { }
    }

    private static async Task WrapDelayAndPoolVfxCleanupAsync(Task inner, object cardVfx, string vfxId, ParticleSystem trackedPs)
    {
        try
        {
            await inner;
        }
        finally
        {
            try
            {
                if (trackedPs != null)
                {
                    bool stillOwnedSameInstance = false;
                    if (cardVfx != null && (!(cardVfx is UnityEngine.Object cuo) || cuo != null)
                        && _cardVfxLoadedPsField?.GetValue(cardVfx) is IDictionary dict
                        && dict.Contains(vfxId))
                    {
                        stillOwnedSameInstance = ReferenceEquals(dict[vfxId], trackedPs);
                    }
                    // 正常到时被 TryRemove 回池，或所属控制器已销毁：强制 StopEmittingAndClear + SetActive(false)，杜绝升级粒子残留
                    if (!stillOwnedSameInstance)
                    {
                        try { trackedPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); } catch { }
                        try { trackedPs.Clear(true); } catch { }
                        if (trackedPs.gameObject != null && trackedPs.gameObject.activeSelf)
                        {
                            try { trackedPs.gameObject.SetActive(false); } catch { }
                        }
                    }
                }
            }
            catch { }
        }
    }

    private static void VfxManagerClearEmittersPrefix(object __instance)
        => StopParticlesInVfxManagerDict(__instance, _vfxMgrEmittersField, destroyGameObjects: false);

    private static void VfxManagerClearDirectorsPrefix(object __instance)
        => StopParticlesInVfxManagerDict(__instance, _vfxMgrDirectorsField, destroyGameObjects: false);

    private static void SandstormOnCombatEndedPostfix(object __instance)
    {
        SanitizeSandstormController(__instance);
        SanitizeBazaarVfxManagerSandstorm();
    }

    private static void BazaarVfxCombatPlaybackDonePostfix()
        => SanitizeCombatResidualVfxAndLines(onlyWhenOutOfCombat: false, purgeOrphanProjectiles: false);

    private static bool CardVfxStopVfxNullGuardPrefix(ParticleSystem particle)
    {
        if (particle == null)
        {
            Interlocked.Increment(ref _cardVfxNullStopGuardedCount);
            return false;
        }
        return true;
    }

    private static bool ProjectilePlayGuardPrefix(MonoBehaviour __instance, Vector3 __0, Vector3 __1)
    {
        if (__instance == null) return false;
        try
        {
            EnsureMetadataBound();
            // 挂载 Emitter 的弹体由原版 Projectile.Play -> emitter.Emit(start, end) 驱动；先确保宿主热缓存处于激活态
            var em = _projEmitterField?.GetValue(__instance);
            if (em != null && (!(em is UnityEngine.Object euo) || euo != null))
            {
                if (__instance.gameObject != null && !__instance.gameObject.activeInHierarchy)
                {
                    var p = __instance.transform != null ? __instance.transform.parent : null;
                    if (!__instance.gameObject.activeSelf && (p == null || p.gameObject.activeInHierarchy))
                    {
                        try { __instance.gameObject.SetActive(true); } catch { }
                    }
                }
                if (__instance.gameObject == null || !__instance.gameObject.activeInHierarchy)
                {
                    EnqueueDeferredProjectileCompletion(__instance);
                    return false;
                }
                return true;
            }

            bool goActive = __instance.gameObject != null && __instance.gameObject.activeInHierarchy && __instance.enabled;
            float travelSec = (_projTravelTimeField?.GetValue(__instance) is float ft) ? ft : 0.25f;
            if (!goActive || travelSec <= 0.0001f)
            {
                try { _projIsAnimatingField?.SetValue(__instance, false); } catch { }
                EnqueueDeferredProjectileCompletion(__instance);
                int n = Interlocked.Increment(ref _projPlayTimeoutGuardedCount);
                ClientLifecycleTruth.RecordFlightEvent(
                    "PROJECTILE_PLAY_GUARD",
                    $"inactive_or_zero_travel active={goActive} travel={travelSec:0.###} count={n}");
                if (n <= 5 || n % 50 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[ClientVfxAudioHygiene][BUG-FH3L][B145] Projectile.Play 失活或 travelTime<=0，已下一帧安全补发 Impact/End 防 Experience 丢回调与 ShootProjectile 10s 超时 (active={goActive}, travel={travelSec:0.###}, count={n})");
                }
                return false;
            }

            if (_projIsAnimatingField?.GetValue(__instance) is bool anim && anim)
            {
                // 复用弹体此前因 StopAllCoroutines / SetActive(false) 打断协程而残留脏 IsAnimating=true：先干净复位再允许原版正常发射
                try { __instance.StopAllCoroutines(); } catch { }
                try { _projCleanupImpactMethod?.Invoke(__instance, null); } catch { }
                try { _projIsAnimatingField.SetValue(__instance, false); } catch { }
                int n = Interlocked.Increment(ref _projPlayTimeoutGuardedCount);
                ClientLifecycleTruth.RecordFlightEvent("PROJECTILE_PLAY_GUARD", $"dirty_isAnimating_reset count={n}");
                if (n <= 5 || n % 50 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[ClientVfxAudioHygiene][BUG-FH3L] Projectile.Play 检测到脏 IsAnimating=true，已复位后再发射以防 ShootProjectile 10s 超时 (count={n})");
                }
            }

            // Bug-08 A 源头根治：原版 Projectile.cs:316-317 在 await Task.Delay(startEventDelay) 醒来后未检活即直接 StartCoroutine(FollowPathAnimation())，
            // 战斗结束/入池期间对象已失活即抛 "Coroutine couldn't be started because the game object 'Projectile_*_PV(Clone)' is inactive!"。
            float startDelay = _projStartEventDelayField?.GetValue(__instance) is float sd ? sd : 0f;
            if (startDelay > 0.0001f && _projPlayMethod != null && _projStartEventDelayField != null)
            {
                _ = PlayProjectileAfterStartDelaySafeAsync(__instance, __0, __1, startDelay);
                return false;
            }
        }
        catch { }
        return true;
    }

    private static void EnqueueDeferredProjectileCompletion(MonoBehaviour projMb)
    {
        if (projMb == null) return;
        // B145 关键根治：严禁在 Projectile.Play Prefix 内同步触发 InvokeImpactEvent！
        // 原版 AbilityVFX.Play() 在 L101 调 HandleProjectile -> projectile.Play() 后，才在 L108 赋值 projectileLanded = false；
        // 改为下一帧主线程派发，确保严格晚于 AbilityVFX.Play() L108 执行，100% 零丢经验/弹体回调。
        var capturedProj = projMb;
        MainThreadDispatcher.Enqueue(() =>
        {
            if (capturedProj == null) return;
            try { _projInvokeImpactMethod?.Invoke(capturedProj, null); } catch { }
            try { _projInvokeEndMethod?.Invoke(capturedProj, null); } catch { }
            try
            {
                var avComp = _abilityVfxType != null ? capturedProj.GetComponent(_abilityVfxType) : null;
                if (avComp != null)
                {
                    _abilityVfxProjectileLandedField?.SetValue(avComp, true);
                }
            }
            catch { }
        });
    }

    private static async Task PlayProjectileAfterStartDelaySafeAsync(MonoBehaviour projMb, Vector3 start, Vector3 end, float origDelay)
    {
        try
        {
            int delayMs = Math.Max(1, (int)(origDelay * 1000f));
            await Task.Delay(delayMs).ConfigureAwait(false);
        }
        catch { }

        MainThreadDispatcher.Enqueue(() =>
        {
            if (projMb == null || _projPlayMethod == null || _projStartEventDelayField == null) return;
            if (projMb.gameObject == null || !projMb.isActiveAndEnabled || !projMb.gameObject.activeInHierarchy)
            {
                // 延迟期间对象已失活/入池：安全完成回调而绝不调 StartCoroutine 炸 inactive Error
                Interlocked.Increment(ref _projInactiveCoroutineGuardedCount);
                try { _projIsAnimatingField?.SetValue(projMb, false); } catch { }
                EnqueueDeferredProjectileCompletion(projMb);
                return;
            }

            try
            {
                _projStartEventDelayField.SetValue(projMb, 0f);
                _projPlayMethod.Invoke(projMb, new object[] { start, end });
            }
            catch { }
            finally
            {
                try { if (projMb != null) _projStartEventDelayField.SetValue(projMb, origDelay); } catch { }
            }
        });
    }

    /// <summary>
    /// Bug-08 A 源头根治：由 <c>AbilityVFX.Play()</c>（<c>FallbacksAndEnv</c> 复用同一挂点）与 <c>AbilityVFX.Play(Vector3, Vector3)</c> 共用，
    /// 确保 <c>VFXManager.emitters</c> 热缓存对象处于激活态，并对已入池/父节点失活对象安全收口，根绝 <c>HitStunAVFXMod</c>/<c>PauseAVFXMod</c>/<c>Projectile</c> 在 inactive 物体上启动协程报错。
    /// </summary>
    internal static bool EnsureAbilityVfxActiveBeforePlay(MonoBehaviour abilityVfx)
    {
        if (abilityVfx == null || abilityVfx.gameObject == null) return false;
        try
        {
            EnsureMetadataBound();
            if (!abilityVfx.gameObject.activeInHierarchy)
            {
                var emitterObj = _abilityVfxEmitterField?.GetValue(abilityVfx);
                bool hasEmitter = emitterObj != null && (!(emitterObj is UnityEngine.Object euo) || euo != null);
                var parent = abilityVfx.transform != null ? abilityVfx.transform.parent : null;
                if (hasEmitter && !abilityVfx.gameObject.activeSelf && (parent == null || parent.gameObject.activeInHierarchy))
                {
                    try { abilityVfx.gameObject.SetActive(true); } catch { }
                }
            }

            if (!abilityVfx.gameObject.activeInHierarchy || !abilityVfx.enabled)
            {
                Interlocked.Increment(ref _projInactiveCoroutineGuardedCount);
                try { _abilityVfxInitializedField?.SetValue(abilityVfx, true); } catch { }
                MarkAbilityVfxCompleteSafe(abilityVfx);
                var projMb = _abilityVfxProjectileField?.GetValue(abilityVfx) as MonoBehaviour;
                if (projMb != null)
                {
                    EnqueueDeferredProjectileCompletion(projMb);
                }
                return false;
            }
        }
        catch { }
        return true;
    }

    private static bool AbilityVfxPlay2ActiveGuardPrefix(MonoBehaviour __instance)
        => EnsureAbilityVfxActiveBeforePlay(__instance);

    private static bool AvfxModRequireActiveAbilityVfxPrefix(MonoBehaviour __0)
    {
        if (__0 == null || __0.gameObject == null || !__0.isActiveAndEnabled || !__0.gameObject.activeInHierarchy)
        {
            Interlocked.Increment(ref _projInactiveCoroutineGuardedCount);
            return false;
        }
        return true;
    }

    private static bool RequireActiveMonoBehaviourPrefix(MonoBehaviour __instance)
    {
        if (__instance == null || __instance.gameObject == null || !__instance.isActiveAndEnabled || !__instance.gameObject.activeInHierarchy)
        {
            Interlocked.Increment(ref _projInactiveCoroutineGuardedCount);
            return false;
        }
        return true;
    }

    private static bool IsInCombatOrReplayForEnchantSuppression()
    {
        try
        {
            var appState = AppState.CurrentState;
            if (appState is CombatState or PVPCombatState or ReplayState)
            {
                return true;
            }
            var runState = Data.CurrentState?.StateName;
            if (runState is ERunState.Combat or ERunState.PVPCombat)
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// B172 源头根治：原版 <c>ItemController.PlayEnchantmentVisual</c> 是战外祭坛居中放大特写动画（把卡牌 Rig 拉至镜头正中
    /// <c>Camera.main + _enchantAnimationCameraOffset</c>），战斗中因战中缩小/地产附魔触发 <c>CardSizePresentationChanged</c>
    /// 或战前队列延迟开播时会导致巨型卡面持续遮挡整个战场并波及战后结算。
    /// 处于战斗/回放态时直接走原版 <c>OnEnchanted()</c> 静默秒切分支（同时无缝驱动 <c>RevealTinyTransition</c> 与附魔视觉刷新），零遮挡零看门狗。
    /// </summary>
    private static bool ItemControllerPlayEnchantmentVisualCombatGuardPrefix(
        ItemController __instance,
        EEnchantmentType __0,
        ref Task __result)
    {
        if (!IsInCombatOrReplayForEnchantSuppression())
        {
            return true;
        }

        try
        {
            if (__instance != null && __instance.gameObject != null)
            {
                try { __instance.OnEnchanted(); } catch { }
                try { __instance.BlockVisualUpdates(false); } catch { }
                try { __instance.SetArtLayerDefault(); } catch { }
            }
            int cnt = Interlocked.Increment(ref _b172CombatEnchantSuppressedCount);
            if (cnt == 1 || cnt % 25 == 0)
            {
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[ClientVfxAudioHygiene][B172] 战斗/回放态附魔/缩小视觉已静默秒切 OnEnchanted()，跳过镜头居中放大遮挡 (ench={__0}, count={cnt})");
            }
        }
        catch { }

        __result = Task.CompletedTask;
        return false;
    }

    private static bool QualitySettingsApplyQualityNullGuardPrefix(GameObject __0)
        => __0 != null;

    private static void MarkAbilityVfxCompleteSafe(object abilityVfx)
    {
        if (abilityVfx == null || (abilityVfx is UnityEngine.Object uo && uo == null)) return;
        try { _abilityVfxProjectileLandedField?.SetValue(abilityVfx, true); } catch { }
        try { _abilityVfxDirectorFinishedField?.SetValue(abilityVfx, true); } catch { }
    }

    private static void CombatStateOnExitSandstormPostfix()
        => SanitizeAllSandstormControllersForReset();

    private static void ResetProjectileAnimatingAndUnblockImpact(MonoBehaviour projMb, bool unblockNonAbilityWaiters)
    {
        if (projMb == null) return;
        try
        {
            EnsureMetadataBound();
            bool wasAnimating = _projIsAnimatingField?.GetValue(projMb) is bool a && a;
            try { projMb.StopAllCoroutines(); } catch { }
            try { _projIsAnimatingField?.SetValue(projMb, false); } catch { }
            try { _projCleanupImpactMethod?.Invoke(projMb, null); } catch { }

            if (unblockNonAbilityWaiters && wasAnimating && _projOnImpactField != null && _projInvokeImpactMethod != null)
            {
                if (_projOnImpactField.GetValue(projMb) is Delegate del && del != null)
                {
                    Delegate filtered = del;
                    var list = del.GetInvocationList();
                    bool hasExternalWaiter = false;
                    for (int i = 0; i < list.Length; i++)
                    {
                        var item = list[i];
                        if (item == null) continue;
                        var tgt = item.Target;
                        if (tgt != null && _abilityVfxType != null && _abilityVfxType.IsInstanceOfType(tgt))
                        {
                            filtered = Delegate.Remove(filtered, item);
                        }
                        else if (tgt is UnityEngine.Object uo && uo == null)
                        {
                            filtered = Delegate.Remove(filtered, item);
                        }
                        else
                        {
                            hasExternalWaiter = true;
                        }
                    }
                    if (!ReferenceEquals(filtered, del))
                    {
                        try { _projOnImpactField.SetValue(projMb, filtered); } catch { }
                    }
                    if (hasExternalWaiter && filtered != null)
                    {
                        try { _projInvokeImpactMethod.Invoke(projMb, null); } catch { }
                    }
                }
            }
        }
        catch { }
    }

    private static bool PooledScrollGetTotalElementsCountPrefix(object __instance, ref int __result)
    {
        if (__instance == null || _pooledScrollDataProviderField?.GetValue(__instance) == null)
        {
            __result = 0;
            Interlocked.Increment(ref _pooledScrollNullProviderGuardedCount);
            return false;
        }
        return true;
    }

    private static bool PooledScrollUpdateActiveElementsPrefix(object __instance)
    {
        if (__instance == null || _pooledScrollDataProviderField?.GetValue(__instance) == null)
        {
            Interlocked.Increment(ref _pooledScrollNullProviderGuardedCount);
            return false;
        }
        return true;
    }

    private static bool PooledScrollHandleNavigationPrefix(ref int index, object newElement)
    {
        if (newElement is not Component elemComp || elemComp == null || elemComp.transform == null)
            return false;
        Transform parent = elemComp.transform.parent;
        if (parent == null)
            return false;
        int safeIdx = ClientLifecycleDecisionMath.ResolveSafePooledSiblingIndex(
            requestedIndex: index,
            actualSiblingIndex: elemComp.transform.GetSiblingIndex(),
            parentChildCount: parent.childCount);
        if (safeIdx < 0)
            return false;
        index = safeIdx;
        return true;
    }

    /// <summary>彻底停止沙暴倒计时协程、回零 PlayableDirector、清空全部内部与外部绑定沙暴黄雾/星点粒子与音频。</summary>
    internal static void SanitizeSandstormController(object sandstormCtrl)
    {
        if (sandstormCtrl == null) return;
        try
        {
            EnsureMetadataBound();
            if (sandstormCtrl is MonoBehaviour mb && mb != null)
            {
                try { mb.StopAllCoroutines(); } catch { }
                StopAndClearAllVisualEffectsUnder(mb.gameObject, disableLineRenderers: true);
                StopAllAudioSourcesUnder(mb.gameObject);
            }
            var director = _sandstormDirectorField?.GetValue(sandstormCtrl);
            SanitizePlayableDirectorAndChildren(director, disableLineRenderers: true, deactivateBoundVfx: true);
        }
        catch { }
    }

    internal static void SanitizePlayableDirectorExternal(object director, bool disableLineRenderers, bool deactivateBoundVfx)
        => SanitizePlayableDirectorAndChildren(director, disableLineRenderers, deactivateBoundVfx);

    internal static void StopAndClearVisualsUnderExternal(GameObject root, bool disableLineRenderers)
        => StopAndClearAllVisualEffectsUnder(root, disableLineRenderers);

    /// <summary>同步清理场景中残留的 InjectedEncounterPickerMapController（羊皮卷/地图 PlayableDirector）。</summary>
    internal static void SanitizeInjectedEncounterPickers()
    {
        try
        {
            EnsureMetadataBound();
            if (_injectedPickerType == null) return;
            var all = UnityEngine.Object.FindObjectsByType(_injectedPickerType, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            if (all == null) return;
            for (int i = 0; i < all.Length; i++)
            {
                var inj = all[i];
                if (inj == null) continue;
                var dir = _injectedPickerDirectorField?.GetValue(inj);
                if (dir != null)
                {
                    SanitizePlayableDirectorAndChildren(dir, disableLineRenderers: true, deactivateBoundVfx: true);
                }
                if (inj is Component comp && comp != null && comp.gameObject != null)
                {
                    StopAndClearAllVisualEffectsUnder(comp.gameObject, disableLineRenderers: true);
                    if (comp.gameObject.activeSelf)
                    {
                        try { comp.gameObject.SetActive(false); } catch { }
                    }
                }
            }
        }
        catch { }
    }

    private static void StopAllAudioSourcesUnder(GameObject root)
    {
        if (root == null) return;
        try
        {
            var sources = root.GetComponentsInChildren<AudioSource>(includeInactive: true);
            if (sources == null) return;
            for (int i = 0; i < sources.Length; i++)
            {
                if (sources[i] != null)
                {
                    try { sources[i].Stop(); } catch { }
                }
            }
        }
        catch { }
    }

    private static bool IsSafeToDeactivateExternalBoundVfxGo(GameObject boundGo, GameObject dirGo)
    {
        if (boundGo == null || ReferenceEquals(boundGo, dirGo)) return false;
        try
        {
            if (dirGo != null && dirGo.transform != null && boundGo.transform != null
                && dirGo.transform.IsChildOf(boundGo.transform))
            {
                return false;
            }
            if (boundGo.GetComponentInChildren<Camera>(includeInactive: true) != null) return false;
            if (boundGo.GetComponentInChildren<Canvas>(includeInactive: true) != null) return false;
            if (boundGo.GetComponentInChildren<BoardManager>(includeInactive: true) != null) return false;
            if (_sandstormType != null && boundGo.GetComponentInChildren(_sandstormType, includeInactive: true) != null) return false;

            if (boundGo.GetComponentInChildren<ParticleSystem>(includeInactive: true) != null) return true;
            if (boundGo.GetComponentInChildren<TrailRenderer>(includeInactive: true) != null) return true;
            if (boundGo.GetComponentInChildren<LineRenderer>(includeInactive: true) != null) return true;
            if (boundGo.GetComponentInChildren<AudioSource>(includeInactive: true) != null) return true;
            if (_animatedLineType != null && boundGo.GetComponentInChildren(_animatedLineType, includeInactive: true) != null) return true;
            if (_beamRendererType != null && boundGo.GetComponentInChildren(_beamRendererType, includeInactive: true) != null) return true;
        }
        catch { }
        return false;
    }

    private static void SanitizePlayableDirectorAndChildren(object director, bool disableLineRenderers, bool deactivateBoundVfx = false)
    {
        if (director == null || (director is UnityEngine.Object duo && duo == null)) return;
        EnsureMetadataBound();
        // B115 + BUG-FH3L（M775A366130F0.jpg & M30E937A34A1D.jpg 实拍核验）：
        // 1. 先 time=0 -> Evaluate() 将 ActivationTrack/Shader/沙暴轨道归回第 0 帧隐藏态，再 Stop() 销毁 PlayableGraph；
        // 2. 清理 dir.gameObject 子树；
        // 3. 遍历 playableAsset.outputs / TimelineAsset.GetOutputTrack -> GetGenericBinding(sourceObject)，
        //    彻底停播、清粒、重置并隐藏绑定在外部场景节点上的沙暴黄雾/星点粒子与 AudioSource。
        try { _playableDirectorTimeProp?.SetValue(director, 0.0, null); } catch { }
        try { _playableDirectorEvaluateMethod?.Invoke(director, null); } catch { }
        try { _playableDirectorStopMethod?.Invoke(director, null); } catch { }

        GameObject dirGo = (director is Component comp && comp != null) ? comp.gameObject : null;
        var visited = new HashSet<GameObject>();
        if (dirGo != null)
        {
            visited.Add(dirGo);
            StopAndClearAllVisualEffectsUnder(dirGo, disableLineRenderers);
            if (deactivateBoundVfx)
            {
                StopAllAudioSourcesUnder(dirGo);
            }
        }

        if (_playableDirectorAssetProp == null || _playableDirectorGetBindingMethod == null)
            return;

        object asset = null;
        try { asset = _playableDirectorAssetProp.GetValue(director, null); } catch { }
        if (asset == null || (asset is UnityEngine.Object auo && auo == null))
            return;

        var trackKeys = new List<UnityEngine.Object>();
        var seenKeys = new HashSet<UnityEngine.Object>();

        // 路径 A：通用 PlayableAsset.outputs -> PlayableBinding.sourceObject
        if (_playableAssetOutputsProp != null)
        {
            try
            {
                if (_playableAssetOutputsProp.GetValue(asset, null) is IEnumerable outputs)
                {
                    int guard = 0;
                    foreach (var binding in outputs)
                    {
                        if (++guard > 64) break;
                        if (binding == null) continue;
                        var srcProp = _playableBindingSourceObjProp
                            ?? binding.GetType().GetProperty("sourceObject", BindingFlags.Public | BindingFlags.Instance);
                        if (srcProp?.GetValue(binding, null) is UnityEngine.Object srcObj && srcObj != null && seenKeys.Add(srcObj))
                        {
                            trackKeys.Add(srcObj);
                        }
                    }
                }
            }
            catch { }
        }

        // 路径 B：TimelineAsset.GetOutputTrackCount / GetOutputTrack(i) 兜底
        if (trackKeys.Count == 0 && _timelineGetOutputTrackCountMethod != null && _timelineGetOutputTrackMethod != null
            && _timelineGetOutputTrackCountMethod.DeclaringType != null
            && _timelineGetOutputTrackCountMethod.DeclaringType.IsInstanceOfType(asset))
        {
            try
            {
                if (_timelineGetOutputTrackCountMethod.Invoke(asset, null) is int cnt && cnt > 0)
                {
                    int lim = Math.Min(cnt, 64);
                    for (int i = 0; i < lim; i++)
                    {
                        if (_timelineGetOutputTrackMethod.Invoke(asset, new object[] { i }) is UnityEngine.Object trackObj
                            && trackObj != null && seenKeys.Add(trackObj))
                        {
                            trackKeys.Add(trackObj);
                        }
                    }
                }
            }
            catch { }
        }

        for (int i = 0; i < trackKeys.Count; i++)
        {
            UnityEngine.Object boundObj = null;
            try { boundObj = _playableDirectorGetBindingMethod.Invoke(director, new object[] { trackKeys[i] }) as UnityEngine.Object; } catch { }
            if (boundObj == null) continue;

            GameObject boundGo = boundObj as GameObject ?? (boundObj as Component)?.gameObject;
            if (boundGo == null || !visited.Add(boundGo)) continue;

            StopAndClearAllVisualEffectsUnder(boundGo, disableLineRenderers);
            StopAllAudioSourcesUnder(boundGo);
            if (deactivateBoundVfx && boundGo.activeSelf && IsSafeToDeactivateExternalBoundVfxGo(boundGo, dirGo))
            {
                try { boundGo.SetActive(false); } catch { }
            }
        }
    }

    private static object TryGetBazaarVfxManagerInstance()
    {
        try
        {
            if (_bazaarVfxMgrInstanceField != null)
            {
                var inst = _bazaarVfxMgrInstanceField.GetValue(null);
                if (inst != null && (!(inst is UnityEngine.Object uo) || uo != null))
                    return inst;
            }
            if (_bazaarVfxMgrType != null)
            {
                return UnityEngine.Object.FindFirstObjectByType(_bazaarVfxMgrType);
            }
        }
        catch { }
        return null;
    }

    private static void SanitizeBazaarVfxManagerSandstorm()
    {
        try
        {
            EnsureMetadataBound();
            var bvm = TryGetBazaarVfxManagerInstance();
            if (bvm == null) return;
            var sandDir = _bazaarVfxMgrSandstormField?.GetValue(bvm);
            SanitizePlayableDirectorAndChildren(sandDir, disableLineRenderers: true, deactivateBoundVfx: true);
        }
        catch { }
    }

    private static void StopAndClearAllVisualEffectsUnder(GameObject root, bool disableLineRenderers)
    {
        if (root == null) return;
        try
        {
            var particles = root.GetComponentsInChildren<ParticleSystem>(includeInactive: true);
            if (particles != null)
            {
                for (int i = 0; i < particles.Length; i++)
                {
                    var ps = particles[i];
                    if (ps == null) continue;
                    try { ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); } catch { }
                    try { ps.Clear(true); } catch { }
                }
            }
        }
        catch { }

        try
        {
            var trails = root.GetComponentsInChildren<TrailRenderer>(includeInactive: true);
            if (trails != null)
            {
                for (int i = 0; i < trails.Length; i++)
                {
                    var tr = trails[i];
                    if (tr == null) continue;
                    try { tr.Clear(); } catch { }
                }
            }
        }
        catch { }

        if (!disableLineRenderers) return;

        try
        {
            if (_animatedLineType != null)
            {
                var animLines = root.GetComponentsInChildren(_animatedLineType, includeInactive: true);
                if (animLines != null)
                {
                    for (int i = 0; i < animLines.Length; i++)
                    {
                        if (animLines[i] is MonoBehaviour mb && mb != null)
                        {
                            try { mb.StopAllCoroutines(); } catch { }
                        }
                        if (_animatedLineRendererField?.GetValue(animLines[i]) is LineRenderer lr && lr != null)
                        {
                            try { lr.enabled = false; } catch { }
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            if (_beamRendererType != null)
            {
                var beamRenderers = root.GetComponentsInChildren(_beamRendererType, includeInactive: true);
                if (beamRenderers != null)
                {
                    for (int i = 0; i < beamRenderers.Length; i++)
                    {
                        if (beamRenderers[i] is MonoBehaviour mb && mb != null)
                        {
                            try { mb.StopAllCoroutines(); } catch { }
                        }
                        if (_beamRendererMeshField?.GetValue(beamRenderers[i]) is MeshRenderer mr && mr != null)
                        {
                            try { mr.enabled = false; } catch { }
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            if (_beamEmitterType != null)
            {
                var beamEmitters = root.GetComponentsInChildren(_beamEmitterType, includeInactive: true);
                if (beamEmitters != null)
                {
                    for (int i = 0; i < beamEmitters.Length; i++)
                    {
                        if (beamEmitters[i] is MonoBehaviour mb && mb != null)
                        {
                            try { mb.StopAllCoroutines(); } catch { }
                        }
                        if (_beamEmitterBeamsField?.GetValue(beamEmitters[i]) is IList beamList)
                        {
                            for (int b = 0; b < beamList.Count; b++)
                            {
                                if (beamList[b] is LineRenderer blr && blr != null)
                                {
                                    try { blr.enabled = false; } catch { }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            var lines = root.GetComponentsInChildren<LineRenderer>(includeInactive: true);
            if (lines != null)
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    var lr = lines[i];
                    if (lr == null) continue;
                    try { lr.enabled = false; } catch { }
                }
            }
        }
        catch { }
    }

    /// <summary>清理场景中全部 SandstormController 与 BazaarVFXManager.sandstorm 残留沙暴特效。</summary>
    internal static void SanitizeAllSandstormControllersForReset()
    {
        try
        {
            EnsureMetadataBound();
            if (_sandstormType != null)
            {
                var all = UnityEngine.Object.FindObjectsByType(_sandstormType, FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        SanitizeSandstormController(all[i]);
                    }
                }
            }
        }
        catch { }
        SanitizeBazaarVfxManagerSandstorm();
    }

    /// <summary>
    /// B115 战斗结束 / 退出回放 / 离战切态统一视效清扫中枢（零每帧轮询，严格事件驱动）：
    ///   1. 双沙暴 PlayableDirector（SandstormController + BazaarVFXManager.sandstorm）停协程/回零/清粒子与线框；
    ///   2. 停止 VFXManager.emitters/playableDirectors 与 BazaarVFXManager.emitters/takeovers 上残留粒子/TrailRenderer/
    ///      AnimatedLineRenderer/BeamRenderer/LineRenderer（保留 emitters 热缓存与 SoundProjectile 委托）；
    ///   3. 离战稳态时同步隐藏未在拖拽的 SkillVFXController.pickerBeam，并回收场景中卡死的独立战斗弹体/光束 AbilityVFX。
    /// </summary>
    internal static void SanitizeCombatResidualVfxAndLines(bool onlyWhenOutOfCombat, bool purgeOrphanProjectiles)
    {
        try
        {
            if (onlyWhenOutOfCombat)
            {
                var curState = GameInspector.GetCurrentAppState();
                string stName = curState?.GetType().Name ?? string.Empty;
                if (stName is "CombatState" or "PVPCombatState")
                    return;
                if (stName == "ReplayState" && GameInspector.GetMember(curState, "IsReplaying") is bool rep && rep)
                    return;
            }

            EnsureMetadataBound();

            // 1. 双沙暴控制器与 PlayableDirector 彻底清零
            SanitizeAllSandstormControllersForReset();

            // 2. 清扫 VFXManager.emitters & playableDirectors（不销毁 emitters 字典，保留热缓存与受击音效）
            if (_vfxMgrType != null)
            {
                var vfxMgrs = UnityEngine.Object.FindObjectsByType(_vfxMgrType, FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (vfxMgrs != null)
                {
                    for (int i = 0; i < vfxMgrs.Length; i++)
                    {
                        var vm = vfxMgrs[i];
                        if (vm == null) continue;
                        StopParticlesInVfxManagerDict(vm, _vfxMgrEmittersField, destroyGameObjects: false, resetPlayableDirectors: true, resetProjectiles: onlyWhenOutOfCombat);
                        StopParticlesInVfxManagerDict(vm, _vfxMgrDirectorsField, destroyGameObjects: false, resetPlayableDirectors: true, resetProjectiles: false);
                    }
                }
            }

            // 3. 清扫 BazaarVFXManager.emitters & takeovers
            var bvm = TryGetBazaarVfxManagerInstance();
            if (bvm != null)
            {
                StopParticlesInVfxManagerDict(bvm, _bazaarVfxMgrEmittersField, destroyGameObjects: false, resetPlayableDirectors: true, resetProjectiles: onlyWhenOutOfCombat);
                StopParticlesInVfxManagerDict(bvm, _bazaarVfxMgrTakeoversField, destroyGameObjects: false, resetPlayableDirectors: true, resetProjectiles: false);
            }

            // 4. 离战态额外清扫：隐藏残留 SkillVFXController.pickerBeam、熄灭场景中粘滞的战斗光束/孤儿弹体
            if (purgeOrphanProjectiles)
            {
                bool dragging = false;
                try { dragging = CardController.IsAnyCardDragging; } catch { }

                if (!dragging && _skillVfxCtrlType != null && _skillVfxPickerBeamField != null)
                {
                    var skillVfxs = UnityEngine.Object.FindObjectsByType(_skillVfxCtrlType, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                    if (skillVfxs != null)
                    {
                        for (int i = 0; i < skillVfxs.Length; i++)
                        {
                            if (_skillVfxPickerBeamField.GetValue(skillVfxs[i]) is Component pb && pb != null && pb.gameObject != null && pb.gameObject.activeSelf)
                            {
                                StopAndClearAllVisualEffectsUnder(pb.gameObject, disableLineRenderers: true);
                                try { pb.gameObject.SetActive(false); } catch { }
                            }
                        }
                    }
                }

                if (_animatedLineType != null)
                {
                    var activeLines = UnityEngine.Object.FindObjectsByType(_animatedLineType, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                    if (activeLines != null)
                    {
                        for (int i = 0; i < activeLines.Length; i++)
                        {
                            if (activeLines[i] is MonoBehaviour mb && mb != null)
                            {
                                try { mb.StopAllCoroutines(); } catch { }
                            }
                            if (_animatedLineRendererField?.GetValue(activeLines[i]) is LineRenderer lr && lr != null && lr.enabled)
                            {
                                try { lr.enabled = false; } catch { }
                            }
                        }
                    }
                }

                if (_beamRendererType != null)
                {
                    var activeBeams = UnityEngine.Object.FindObjectsByType(_beamRendererType, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                    if (activeBeams != null)
                    {
                        for (int i = 0; i < activeBeams.Length; i++)
                        {
                            if (activeBeams[i] is MonoBehaviour mb && mb != null)
                            {
                                try { mb.StopAllCoroutines(); } catch { }
                            }
                            if (_beamRendererMeshField?.GetValue(activeBeams[i]) is MeshRenderer mr && mr != null && mr.enabled)
                            {
                                try { mr.enabled = false; } catch { }
                            }
                        }
                    }
                }

                // 回收场景中仍激活的独立非 Emitter 战斗 AbilityVFX（例如跨战斗卡死的光束/弹体对象）
                if (_abilityVfxType != null)
                {
                    var activeAbilityVfxs = UnityEngine.Object.FindObjectsByType(_abilityVfxType, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                    if (activeAbilityVfxs != null)
                    {
                        for (int i = 0; i < activeAbilityVfxs.Length; i++)
                        {
                            var av = activeAbilityVfxs[i];
                            if (av is not Component comp || comp == null || comp.gameObject == null) continue;
                            // 仅处理战斗残留：非 Emitter 的独立对象若仍处于 activeInHierarchy 则停止视效并归池
                            var emitterObj = _abilityVfxEmitterField?.GetValue(av);
                            bool hasEmitter = emitterObj != null && (!(emitterObj is UnityEngine.Object euo) || euo != null);
                            if (hasEmitter)
                            {
                                StopAndClearAllVisualEffectsUnder(comp.gameObject, disableLineRenderers: true);
                                continue;
                            }
                            if (comp.gameObject.activeInHierarchy)
                            {
                                var projMb = _abilityVfxProjectileField?.GetValue(av) as MonoBehaviour;
                                // B145：非战斗简单弹体（如 ExperienceBarController.GenerateSimpleProjectile(Experience) / 金币 / 头像切换，
                                // 其 AbilityVFX.data == null）若正正常飞行中，严禁在离战清扫中误杀回池导致 GenerateSimpleProjectile 丢回调卡死
                                object combatData = _abilityVfxDataProp?.GetValue(av);
                                bool isActiveNonCombatFlight = combatData == null
                                    && projMb != null
                                    && (_projIsAnimatingField?.GetValue(projMb) is bool isAnim && isAnim);
                                if (isActiveNonCombatFlight)
                                {
                                    continue;
                                }

                                if (projMb != null)
                                {
                                    // BUG-FH3L：停协程并归池前必须复位 Projectile.IsAnimating=false 并唤醒外部等待者，彻底消灭 ShootProjectile 10s 超时
                                    ResetProjectileAnimatingAndUnblockImpact(projMb, unblockNonAbilityWaiters: true);
                                }
                                MarkAbilityVfxCompleteSafe(av);
                                StopAndClearAllVisualEffectsUnder(comp.gameObject, disableLineRenderers: true);
                                var dirObj = _abilityVfxDirectorField?.GetValue(av);
                                SanitizePlayableDirectorAndChildren(dirObj, disableLineRenderers: true);
                                if (comp.gameObject.TryGetComponent<Poolable>(out var poolable) && poolable != null && !poolable.InPool)
                                {
                                    try { comp.gameObject.PoolObject(); } catch { }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("ClientVfxAudioHygiene.SanitizeCombatResidualVfxAndLines", ex);
        }
    }

    /// <summary>供离战逐卡清扫复用：复位 ItemVFXController.activeCooldown 防止红/蓝读条线粘滞于卡面。</summary>
    internal static void ResetItemCooldownVfxSafe(object itemCtrl)
    {
        if (itemCtrl is not Component comp || comp == null) return;
        try
        {
            EnsureMetadataBound();
            if (_itemVfxType == null || _itemVfxResetCooldownMethod == null) return;
            var itemVfx = comp.GetComponentInChildren(_itemVfxType, includeInactive: true);
            if (itemVfx != null)
            {
                _itemVfxResetCooldownMethod.Invoke(itemVfx, null);
            }
        }
        catch { }
    }

    private static void SoundMenuHandlerOnSceneChangedPostfix(SceneID activeScene)
    {
        if (activeScene == SceneID.HeroSelectScene)
        {
            ResetPlayerPortraitPlacedTracking();
        }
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

    private static void StopAndDeactivateParticleSystem(ParticleSystem ps, bool destroyGameObjects)
    {
        if (ps == null) return;
        try { ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); } catch { }
        try { ps.Clear(true); } catch { }
        if (ps.gameObject != null)
        {
            try { ps.gameObject.SetActive(false); } catch { }
            if (destroyGameObjects)
            {
                try { UnityEngine.Object.Destroy(ps.gameObject); } catch { }
            }
        }
    }

    /// <summary>
    /// B146：遍历清理 <c>CardVFXController.tieredVFXAssetGroups</c>（含 <c>UpgradeVFXAssets</c> / <c>RevealVFXAssets</c>）
    /// 在 <c>loadedParticleSys</c> 中的全部粒子实例，强制 <c>Stop(true, StopEmittingAndClear)</c> + <c>SetActive(false)</c>，
    /// 彻底根治原版 <c>StopAllVFXAssets()</c> 漏清分级特效及被取消 5s <c>DelayAndPoolVFX</c> 导致的升级特效残留。
    /// </summary>
    private static void StopAndDeactivateTieredVfxGroups(object cardVfx, bool destroyGameObjects)
    {
        if (cardVfx == null) return;
        try
        {
            if (_cardVfxLoadedPsField?.GetValue(cardVfx) is not IDictionary loadedDict || loadedDict.Count == 0)
                return;

            var groupPrefixes = new HashSet<string>(StringComparer.Ordinal);
            var assetIds = new HashSet<string>(StringComparer.Ordinal);

            void CollectGroup(object groupObj)
            {
                if (groupObj == null) return;
                string grpName = _vfxGroupNameField?.GetValue(groupObj) as string
                    ?? _vfxGroupNameFieldProp?.GetValue(groupObj) as string;
                if (!string.IsNullOrEmpty(grpName))
                {
                    groupPrefixes.Add(grpName + "_");
                }
                if (_tieredGroupAssetsField?.GetValue(groupObj) is Array arr)
                {
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var asset = arr.GetValue(i);
                        if (asset == null) continue;
                        string id = _vfxAssetIdProp?.GetValue(asset) as string;
                        if (!string.IsNullOrEmpty(id))
                        {
                            assetIds.Add(id);
                        }
                    }
                }
            }

            if (_cardVfxTieredGroupsField?.GetValue(cardVfx) is IDictionary tieredDict)
            {
                foreach (DictionaryEntry de in tieredDict)
                {
                    if (de.Key is string keyName && !string.IsNullOrEmpty(keyName))
                    {
                        groupPrefixes.Add(keyName + "_");
                    }
                    CollectGroup(de.Value);
                }
            }

            var upgradeGroup = _cardVfxUpgradeGroupField?.GetValue(cardVfx);
            if (upgradeGroup != null)
            {
                CollectGroup(upgradeGroup);
            }
            if (_itemVfxType != null && _itemVfxType.IsInstanceOfType(cardVfx) && _itemVfxFusionGroupField != null)
            {
                var fusionGroup = _itemVfxFusionGroupField.GetValue(cardVfx);
                if (fusionGroup != null)
                {
                    CollectGroup(fusionGroup);
                }
            }

            if (groupPrefixes.Count == 0 && assetIds.Count == 0)
                return;

            var matchedKeys = new List<object>();
            var matchedPs = new List<ParticleSystem>();
            foreach (DictionaryEntry de in loadedDict)
            {
                if (de.Value is not ParticleSystem ps || ps == null) continue;
                string keyStr = de.Key as string ?? string.Empty;
                bool matched = assetIds.Contains(keyStr);
                if (!matched && !string.IsNullOrEmpty(keyStr))
                {
                    foreach (var prefix in groupPrefixes)
                    {
                        if (keyStr.StartsWith(prefix, StringComparison.Ordinal))
                        {
                            matched = true;
                            break;
                        }
                    }
                }
                if (matched)
                {
                    matchedKeys.Add(de.Key);
                    matchedPs.Add(ps);
                }
            }

            for (int i = 0; i < matchedPs.Count; i++)
            {
                StopAndDeactivateParticleSystem(matchedPs[i], destroyGameObjects);
            }
            if (destroyGameObjects)
            {
                for (int i = 0; i < matchedKeys.Count; i++)
                {
                    try { loadedDict.Remove(matchedKeys[i]); } catch { }
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Layer 3 安全清扫卡牌 <c>VFXRoot</c> / <c>AlternateVFXRoot</c> 下的动态实例化特效直接子节点（#3174/#3176 根因修复）：
    /// 严禁对 <c>VFXRoot (Asset/FX)</c> 递归 <c>GetComponentsInChildren&lt;ParticleSystem&gt;</c> 并对子孙节点调 <c>SetActive(false)</c>，
    /// 否则会永久关死原版预制体内建的冷却走条（<c>Timer/*Cooldown*</c>）、加速/减速/冰冻及技能粒子树。
    /// </summary>
    private static void StopAndDeactivateCardVfxRoots(
        object cardVfx,
        bool destroyGameObjects,
        bool onlyUpgradeOrTiered = false)
    {
        if (cardVfx == null) return;
        void CleanRoot(Transform root)
        {
            if (root == null) return;
            try
            {
                int childCount = root.childCount;
                if (childCount <= 0) return;
                // 倒序遍历直接子节点，避免 PoolObject() 重设父节点导致索引前移漏扫
                for (int i = childCount - 1; i >= 0; i--)
                {
                    if (i >= root.childCount) continue;
                    Transform child = root.GetChild(i);
                    if (child == null) continue;
                    GameObject childGo = child.gameObject;
                    if (childGo == null || ReferenceEquals(childGo, root.gameObject)) continue;

                    Poolable poolable = null;
                    bool hasPoolable = false;
                    try
                    {
                        hasPoolable = childGo.TryGetComponent<Poolable>(out poolable) && poolable != null;
                    }
                    catch { }

                    if (!ClientLifecycleDecisionMath.IsDynamicCardVfxRootDirectChild(
                        child.name,
                        hasPoolable,
                        onlyUpgradeOrTiered))
                    {
                        continue;
                    }

                    // 1. 仅停播并清空该动态特效子树下的粒子与拖尾（绝不对任何子孙 ParticleSystem 节点调 SetActive(false)）
                    StopAndClearAllVisualEffectsUnder(childGo, disableLineRenderers: false);

                    // 2. 仅对该动态直接子根节点关活（销毁态 Destroy；Cleanup 回池态对未入池 Poolable 顺带安全归池）
                    if (childGo.activeSelf)
                    {
                        try { childGo.SetActive(false); } catch { }
                    }
                    if (destroyGameObjects)
                    {
                        try { UnityEngine.Object.Destroy(childGo); } catch { }
                    }
                    else if (!onlyUpgradeOrTiered && hasPoolable && poolable != null && !poolable.InPool)
                    {
                        try { childGo.PoolObject(); } catch { }
                    }
                }
            }
            catch { }
        }
        try { CleanRoot(_cardVfxVfxRootField?.GetValue(cardVfx) as Transform); } catch { }
        try { CleanRoot(_cardVfxAltVfxRootField?.GetValue(cardVfx) as Transform); } catch { }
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
            StopAndDeactivateParticleSystem(list[i], destroyGameObjects);
        }
    }

    private static void StopParticlesInVfxManagerDict(
        object vfxMgr,
        FieldInfo dictField,
        bool destroyGameObjects,
        bool resetPlayableDirectors = false,
        bool resetProjectiles = false)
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
                if (resetProjectiles && _projectileType != null)
                {
                    try
                    {
                        if (go.GetComponent(_projectileType) is MonoBehaviour projMb && projMb != null)
                        {
                            ResetProjectileAnimatingAndUnblockImpact(projMb, unblockNonAbilityWaiters: true);
                        }
                    }
                    catch { }
                }
                StopAndClearAllVisualEffectsUnder(go, disableLineRenderers: true);
                if (resetPlayableDirectors && _playableDirectorStopMethod != null)
                {
                    try
                    {
                        var dirType = _playableDirectorStopMethod.DeclaringType;
                        if (dirType != null)
                        {
                            var dirs = go.GetComponentsInChildren(dirType, includeInactive: true);
                            if (dirs != null)
                            {
                                for (int d = 0; d < dirs.Length; d++)
                                {
                                    SanitizePlayableDirectorAndChildren(dirs[d], disableLineRenderers: true);
                                }
                            }
                        }
                    }
                    catch { }
                }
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
            ResetUpgradePreviewFlagSafe(ctrl);
            if (_cardVfxType != null)
            {
                var vfxComps = ctrl.GetComponentsInChildren(_cardVfxType, includeInactive: true);
                if (vfxComps != null)
                {
                    for (int i = 0; i < vfxComps.Length; i++)
                    {
                        var comp = vfxComps[i];
                        if (comp == null) continue;
                        StopCardHintAndHighlightVfx(comp, onlyIfActive: false);
                        StopAllTiersOfCardVfxGroup(comp, "FusionCardGlare");
                        StopAllTiersOfCardVfxGroup(comp, "SkillFusionGlare");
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
                        StopAndDeactivateTieredVfxGroups(comp, destroyGameObjects: true);
                        StopAndClearLoadedParticles(comp, destroyGameObjects: true);
                        StopAndDeactivateCardVfxRoots(comp, destroyGameObjects: true, onlyUpgradeOrTiered: false);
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
                    ReconcilePlayerExperienceBarVisibility();
                    await Task.Delay(1000);
                    RestoreAudioBussesAndStopStuckSnapshots(logTag: null);
                    ReconcilePlayerExperienceBarVisibility();
                    return;
                }
            }
            RestoreAudioBussesAndStopStuckSnapshots(logTag);
        }
        catch { }
    }
}
