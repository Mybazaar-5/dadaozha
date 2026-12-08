using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using BazaarLauncher.Core;

namespace BazaarLauncher;

/// <summary>
/// V15.3 用户反馈 6 项问题客户端专项修复补丁：
///   1. 问题 2：GameplayMessageController（格子满/金币不足/不可出售等浮窗提示）补齐 CJK 中文字体，根治 □□□ 豆腐块；
///   2. 问题 1：BoardManager 补齐 Encounter/LevelUp/Loot/Pedestal 阶段的待删卡前置清理、禁用碰撞体宽度归零防错位、以及通用货架翻牌看门狗；
///   3. 问题 5B：ProcessCardSpawnedEvents 前置解锁 Opponent（及 Player）容器槽位掩码，并在战斗与异步发卡结束后强制揭示对手物品，杜绝对手物品不可见；
///   4. 问题 6：Resume 重连时强制 PlayerSkillPresentationManager.Initialize 批量重建技能、并在加载完成后巡检补救被隐藏/遗漏的手牌物品与技能。
/// </summary>
internal static partial class CompatAuditPatch
{
    private static int _userFeedbackPatchedCount;
    private static int _gameplayMsgFontFixedCount;
    private static int _layoutColliderGuardCount;
    private static int _opponentCardsForceShownCount;
    private static int _resumeCardsRecoveredCount;
    private static int _resumeSkillsRecoveredCount;
    private static int _js01StartingSocketEffectsRecoveredCount;
    private static int _js01StartingItemsRecoveredCount;
    private static int _js01StartingSkillsRecoveredCount;
    private static int _generalShelfWatchdogSeq;
    private static int _opponentRevealSweepSeq;
    private static int _resumeReconcileSeq;
    private static int _js01ReconcileSeq;
    private static int _js01RunEpoch;
    private static int _js01ReconcileInFlight;
    private static float _js01StartupWindowUntil;
    private static readonly object _js01ReconcileLock = new();
    private static readonly HashSet<string> _js01ReconciledRunKeys = new(StringComparer.Ordinal);

    // ── GameplayMessageController 反射与私有 CJK 字体缓存 ──
    private static FieldInfo _gmcTextObjectField;
    private static TMP_FontAsset _gmcPrivateOsCjkFont;
    private static bool _gmcOsFontAttempted;

    // ── BoardManager 布局/显隐/对手/技能反射缓存 ──
    private static PropertyInfo _bmCurrentStateProp;
    private static PropertyInfo _bmIsInitializedProp;
    private static PropertyInfo _bmIsCarpetUnrollingProp;
    private static PropertyInfo _bmIsUpdatingSkillBoardProp;
    private static MethodInfo _bmMarkBoardAsDirtyMethod;
    private static MethodInfo _bmShowOpponentCardsMethod;
    private static MethodInfo _bmSpawnCardsMethod;
    private static PropertyInfo _appStateSimHandlersProcessingProp;
    private static PropertyInfo _appStateGameSimHandlerProcessingProp;
    private static FieldInfo _appStateCachedRunInitializedField;
    private static MethodInfo _seCheckInitialSocketStateMethod;
    private static PropertyInfo _cardSectionProp;
    private static FieldInfo _bmCardsBeingSpawnedField;
    private static FieldInfo _bmCardsBeingDealtField;
    private static PropertyInfo _bmIsUpdatingBoardProp;
    private static FieldInfo _bmIsRevealingField;
    private static PropertyInfo _bmIsRevealingProp;
    private static FieldInfo _bmIsLoadingCollectiblesField;
    private static FieldInfo _bmSkillsForPlayerPresField;
    private static FieldInfo _bmSkillsForOpponentPresField;
    private static int _spawnCardsQueueCleanedCount;
    private static PropertyInfo _dataCanWeDisplaySeqNodesProp;
    private static PropertyInfo _dataIsStorageOpenProp;
    private static MethodInfo _cardRemovalHasPendingMethod;
    private static MethodInfo _tiTryProcessPendingRemovalMethod;
    private static MethodInfo _lookupGetSkillProxiesMethod;
    private static MethodInfo _playerSpmInitMethod;
    private static PropertyInfo _ufCardCtrlIsVisibleProp;
    private static MethodInfo _ufCardCtrlShowCardMethod;
    private static FieldInfo _ufCardCtrlAnimatorField;
    private static PropertyInfo _ufCardCtrlAnimatorProp;
    private static FieldInfo _ufAnimCardFaceUpParamField;
    private static MethodInfo _ufAnimatorSetBoolHashMethod;
    private static MethodInfo _ufAnimatorSetBoolStrMethod;
    private static Type _ufUnityColliderType;
    private static PropertyInfo _ufColliderEnabledProp;
    private static Func<object, bool> _ufColliderGetEnabledDelegate;
    private static Action<object, bool> _ufColliderSetEnabledDelegate;
    private static MethodInfo _ufPhysicsSyncTransformsMethod;
    private static Action _ufPhysicsSyncTransformsDelegate;
    // 性能优化：仅在 StartRunFinalize 后的 Resume 启动窗口内才于 PlayRevealAnimations 后执行完整性巡检，常规局内翻牌零巡检
    private static float _resumeIntegritySweepWindowUntil;
    // 跨天/衍生玩家物品生成后的轻量显隐与控制器自愈序列号及活跃时间窗（覆盖 PvP 战后 CombatDespawnSim 混发 CardSpawned + CardDealt + 新日过场场景）
    private static int _playerSpawnSweepSeq;
    private static float _playerSpawnSweepWindowUntil;

    // 问题 7 & 7+：商店融合 OnCardFusedHandler 早退清残影 & SocketOperations 跨区落槽去重句柄
    private static FieldInfo _bmCardsForFuseField;
    private static MethodInfo _cardRemovalGetPendingMethod;
    private static MethodInfo _cardRemovalAddCardPendingMethod;
    private static MethodInfo _itemCtrlUpdateCardMethod;
    private static int _fusedEarlyReturnSweepSeq;
    private static int _fusedEarlyReturnCleanedCount;
    private static int _socketOpsDifferentCarpetDedupedCount;

    /// <summary>D4-P1-8：插件卸载时在主线程释放动态 CJK 字体图集、材质与字体资产 GPU 显存。</summary>
    internal static void ReleasePrivateCjkFontOnMain()
    {
        DestroyTmpFontAssetWithGpuResources(ref _gmcPrivateOsCjkFont);
        _gmcOsFontAttempted = false;
    }

    private static void DestroyTmpFontAssetWithGpuResources(ref TMP_FontAsset fa)
    {
        if (fa == null) return;
        try
        {
            if (fa.atlasTextures != null)
            {
                for (int i = 0; i < fa.atlasTextures.Length; i++)
                {
                    if (fa.atlasTextures[i] != null)
                    {
                        try { UnityEngine.Object.Destroy(fa.atlasTextures[i]); } catch { }
                    }
                }
            }
            if (fa.material != null)
            {
                try { UnityEngine.Object.Destroy(fa.material); } catch { }
            }
            try { UnityEngine.Object.Destroy(fa); } catch { }
        }
        catch { }
        fa = null;
    }

    /// <summary>切场/结束对局/热卸载时递增看门狗序列号，取消全部尚未触发的延迟主线程回调。</summary>
    private static void CancelPendingRunScopedWatchdogs()
    {
        Interlocked.Increment(ref _hour6WatchdogSeq);
        Interlocked.Increment(ref _generalShelfWatchdogSeq);
        Interlocked.Increment(ref _opponentRevealSweepSeq);
        Interlocked.Increment(ref _playerSpawnSweepSeq);
        Interlocked.Increment(ref _resumeReconcileSeq);
        Interlocked.Increment(ref _js01ReconcileSeq);
        Interlocked.Increment(ref _fusedEarlyReturnSweepSeq);
        _resumeIntegritySweepWindowUntil = 0f;
        _playerSpawnSweepWindowUntil = 0f;
        _js01StartupWindowUntil = 0f;
        CancelWave5Watchdogs();
    }

    /// <summary>JS-01：随 Data.ResetRunData / 切场 / 局结束 / 热卸载清理开局实体补建幂等缓存与防重入标记。</summary>
    private static void ClearStartingEntitiesReconcileCaches()
    {
        Interlocked.Increment(ref _js01ReconcileSeq);
        Interlocked.Increment(ref _js01RunEpoch);
        Interlocked.Exchange(ref _js01ReconcileInFlight, 0);
        _js01StartupWindowUntil = 0f;
        lock (_js01ReconcileLock)
        {
            _js01ReconciledRunKeys.Clear();
        }
    }

    private static void PatchUserFeedbackFixes(SafeHarmonyPatcher patcher)
    {
        int before = patcher.SucceededCount;

        // ── A. 问题 2：GameplayMessageController CJK 字体修复（根治格子满提示 □□□）──
        try
        {
            var gmcType = AccessTools.TypeByName("TheBazaar.GameplayMessageController");
            if (gmcType != null)
            {
                _gmcTextObjectField = gmcType.GetField("textObject", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                var initMethod = AccessTools.Method(gmcType, "Init");
                if (initMethod != null)
                {
                    patcher.TryPatchMethod(initMethod,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameplayMessageInitPostfix)),
                        optional: true,
                        label: "UserFix.GameplayMessageController.Init");
                }
                var showMethod = AccessTools.Method(gmcType, "ShowNotification", new[] { typeof(string) });
                if (showMethod != null)
                {
                    patcher.TryPatchMethod(showMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameplayMessageShowNotificationPrefix)),
                        optional: true,
                        label: "UserFix.GameplayMessageController.ShowNotification");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.GameplayMessage: " + ex.Message);
        }

        // ── B. 问题 1 & 5B & 6：BoardManager 布局防错位、待删清理、对手显隐与 Resume 技能/手牌修复 ──
        try
        {
            var bmType = GameInspector.FindTypeSafe("BoardManager");
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            if (dataType != null)
            {
                _dataCanWeDisplaySeqNodesProp = dataType.GetProperty("CanWeDisplaySequenceNodes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _dataIsStorageOpenProp = dataType.GetProperty("IsStorageOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }

            if (bmType != null)
            {
                const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _bmCurrentStateProp = bmType.GetProperty("CurrentState", instFlags);
                _bmIsInitializedProp = bmType.GetProperty("IsInitialized", instFlags);
                _bmIsCarpetUnrollingProp = bmType.GetProperty("IsCarpetUnrolling", instFlags);
                _bmIsUpdatingSkillBoardProp = bmType.GetProperty("IsUpdatingSkillBoard", instFlags);
                _bmMarkBoardAsDirtyMethod = bmType.GetMethod("MarkBoardAsDirty", instFlags, null, Type.EmptyTypes, null);
                _bmHasCardsToRevealMethod ??= AccessTools.Method(bmType, "HasCardsToReveal", Type.EmptyTypes);
                _bmShowOpponentCardsMethod = bmType.GetMethod("ShowOpponentCards", instFlags);
                _bmCardsBeingSpawnedField = bmType.GetField("_cardsBeingSpawned", instFlags);
                _bmCardsBeingDealtField = bmType.GetField("_cardsBeingDealt", instFlags);
                _bmIsUpdatingBoardProp = bmType.GetProperty("IsUpdatingBoard", instFlags);
                // BoardManager.cs:370/374 中 _isRevealing 与 _isLoadingCollectibles 均为私有字段（IsRevealing 为只读属性）
                _bmIsRevealingField = bmType.GetField("_isRevealing", instFlags);
                _bmIsRevealingProp = bmType.GetProperty("IsRevealing", instFlags);
                _bmIsLoadingCollectiblesField = bmType.GetField("_isLoadingCollectibles", instFlags);
                _bmSkillsForPlayerPresField = bmType.GetField("skillsForPlayerPresentation", instFlags);
                _bmSkillsForOpponentPresField = bmType.GetField("skillsForOpponentPresentation", instFlags);
                _bmCardsForFuseField = bmType.GetField("cardsForFuse", instFlags);

                // 1. 待删卡清理扩展至 Encounter / LevelUp / Loot / Pedestal（防止旧货架卡与新选项/商店卡错位重叠）
                var pendingRemovalMethod = AccessTools.Method(bmType, "ProcessPendingRemovalBeforeChoiceLayout", new[] { typeof(bool) });
                if (pendingRemovalMethod != null)
                {
                    patcher.TryPatchMethod(pendingRemovalMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessPendingRemovalBeforeLayoutPrefix)),
                        optional: true,
                        label: "UserFix.BoardManager.ProcessPendingRemovalBeforeChoiceLayout");
                }

                // 2. 布局宽度计算与等距排版时防护禁用碰撞体（bounds.size.x == 0 导致错位/堆叠），优先以强类型 IEnumerable __0 接参消除 object[] __args 装箱
                var getWidthMethod = bmType.GetMethod("GetCombinedWidthOfCardsToLayout", instFlags);
                if (getWidthMethod != null)
                {
                    var wPs = getWidthMethod.GetParameters();
                    MethodInfo wPrefix = (wPs.Length > 0 && typeof(IEnumerable).IsAssignableFrom(wPs[0].ParameterType))
                        ? AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPrefixTyped))
                        : AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPrefix));
                    patcher.TryPatchMethod(getWidthMethod,
                        prefix: wPrefix,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.GetCombinedWidthOfCardsToLayout");
                }
                var layoutEvenMethod = bmType.GetMethod("LayoutChoicesEvenlySpaced", instFlags);
                if (layoutEvenMethod != null)
                {
                    var lPs = layoutEvenMethod.GetParameters();
                    MethodInfo lPrefix = (lPs.Length > 0 && typeof(IEnumerable).IsAssignableFrom(lPs[0].ParameterType))
                        ? AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPrefixTyped))
                        : AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPrefix));
                    patcher.TryPatchMethod(layoutEvenMethod,
                        prefix: lPrefix,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(LayoutGuardCardsPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.LayoutChoicesEvenlySpaced");
                }

                // 3. SpawnCards：Resume 期间强制走技能快照批量 Initialize，并挂载 Finalizer 兜底清理 skillsForPlayerPresentation 与 IsUpdatingSkillBoard (P1-11)
                foreach (var m in bmType.GetMethods(instFlags))
                {
                    if (m.Name != "SpawnCards") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 6 && ps[5].ParameterType == typeof(bool))
                    {
                        _bmSpawnCardsMethod = m;
                        patcher.TryPatchMethod(m,
                            prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerSpawnCardsPrefix)),
                            finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerSpawnCardsFinalizer)),
                            optional: true,
                            label: "UserFix.BoardManager.SpawnCards");
                        break;
                    }
                }

                // 4. PlayRevealAnimations 结束后补一次 Resume 手牌与对手物品显隐巡检
                var playRevealMethod = AccessTools.Method(bmType, "PlayRevealAnimations");
                if (playRevealMethod != null)
                {
                    patcher.TryPatchMethod(playRevealMethod,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerPlayRevealPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.PlayRevealAnimations");
                }

                // 4b. 问题 7+：商店二合一融合 OnCardFusedHandler 早退时，源卡进 CardsPendingRemoval 却永不触发清理，此处补兜底清理残影
                var onCardFusedMethod = bmType.GetMethod("OnCardFusedHandler", instFlags, null, new[] { typeof(GameSimEventCardFused) }, null);
                if (onCardFusedMethod != null)
                {
                    patcher.TryPatchMethod(onCardFusedMethod,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(BoardManagerOnCardFusedEarlyReturnPostfix)),
                        optional: true,
                        label: "UserFix.BoardManager.OnCardFusedHandler");
                }
            }

            // 5. 新日过场动画结束（NewDayTransitionController.Close）后，若近期发生过玩家物品生成，确保复检一次显隐
            var newDayCtrlType = GameInspector.FindTypeSafe("NewDayTransitionController");
            var newDayCloseMethod = newDayCtrlType?.GetMethod("Close", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (newDayCloseMethod != null)
            {
                patcher.TryPatchMethod(newDayCloseMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(NewDayTransitionClosePostfix)),
                    optional: true,
                    label: "UserFix.NewDayTransitionController.Close");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.BoardManager: " + ex.Message);
        }

        // ── C. 问题 5B & 6：GameSimHandler.ProcessCardSpawnedEvents 前置解锁槽位掩码 + 通用看门狗 ──
        try
        {
            var gshType = AccessTools.TypeByName("TheBazaar.GameSimHandler");
            if (gshType != null)
            {
                var procSpawned = gshType.GetMethod("ProcessCardSpawnedEvents", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (procSpawned != null)
                {
                    patcher.TryPatchMethod(procSpawned,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardSpawnedEventsUnlockPrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardSpawnedEventsSweepPostfix)),
                        optional: true,
                        label: "UserFix.GameSimHandler.ProcessCardSpawnedEvents");
                }
                var procDealt = gshType.GetMethod("ProcessCardDealtEvents", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (procDealt != null)
                {
                    patcher.TryPatchMethod(procDealt,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardDealtGeneralWatchdogPostfix)),
                        optional: true,
                        label: "UserFix.GameSimHandler.ProcessCardDealtEvents");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.GameSimHandler: " + ex.Message);
        }

        // ── D. 问题 6 & JS-01：StartRunAppState.FinalizeRunInitialization 结束后执行开局预生成实体差量补建与 Resume 完整性自愈 ──
        try
        {
            var appStateType = AccessTools.TypeByName("TheBazaar.AppState");
            if (appStateType != null)
            {
                const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                _appStateSimHandlersProcessingProp = appStateType.GetProperty("SimHandlersProcessing", staticFlags);
                _appStateGameSimHandlerProcessingProp = appStateType.GetProperty("GameSimHandlerProcessing", staticFlags);
                _appStateCachedRunInitializedField = appStateType.GetField("_cachedRunInitialized", staticFlags);
            }
            var socketEffectCtrlType = GameInspector.FindTypeSafe("SocketEffectController", "TheBazaar.SocketEffectController");
            _seCheckInitialSocketStateMethod = socketEffectCtrlType?.GetMethod("CheckInitialSocketState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            var clientCardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            _cardSectionProp = clientCardType?.GetProperty("Section", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            var startRunType = AccessTools.TypeByName("TheBazaar.StartRunAppState");
            // 问题 3：进入新局/重进对局 StartRunAppState.OnEnter 时强清原生跨局残留静态拖拽锁与选卡动画锁
            var startRunOnEnter = startRunType?.GetMethod(
                "OnEnter",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null);
            if (startRunOnEnter != null)
            {
                patcher.TryPatchMethod(startRunOnEnter,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(StartRunOnEnterResetStaticLocksPrefix)),
                    optional: true,
                    label: "UserFix.StartRunAppState.OnEnter");
            }

            var finalizeMethod = startRunType?.GetMethod("FinalizeRunInitialization", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (finalizeMethod != null)
            {
                patcher.TryPatchMethod(finalizeMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(StartRunFinalizePostfix)),
                    optional: true,
                    label: "UserFix.StartRunAppState.FinalizeRunInitialization");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.StartRunAppState: " + ex.Message);
        }

        // ── E. 问题 7 & 7+：SocketOperations.MoveCardToSocketOnDifferentCarpet 目标容器去重（防跨区拖放/拖卡升阶产生双影）──
        try
        {
            patcher.TryPatch(
                typeof(SocketOperations),
                nameof(SocketOperations.MoveCardToSocketOnDifferentCarpet),
                new[] { typeof(ISocketable), typeof(IPlayerInventory), typeof(IPlayerInventory), typeof(List<EContainerSocketId>) },
                prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SocketOpsMoveDifferentCarpetPrefix)),
                postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SocketOpsMoveDifferentCarpetPostfix)),
                optional: true,
                label: "UserFix.SocketOperations.MoveCardToSocketOnDifferentCarpet");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.UserFix.SocketOperations: " + ex.Message);
        }

        Interlocked.Exchange(ref _userFeedbackPatchedCount, Math.Max(0, patcher.SucceededCount - before));
    }

    // ════════════════════════════════════════════════════════════════════════
    //  1. 问题 2：GameplayMessageController CJK 字体修复（根治 □□□）
    // ════════════════════════════════════════════════════════════════════════

    private static void GameplayMessageInitPostfix(object __instance)
    {
        EnsureGameplayMessageChineseFont(__instance, "你没有空间放置该物品");
    }

    private static void GameplayMessageShowNotificationPrefix(object __instance, string notificationText)
    {
        if (string.IsNullOrEmpty(notificationText)) return;
        EnsureGameplayMessageChineseFont(__instance, notificationText);
    }

    private static void EnsureGameplayMessageChineseFont(object controller, string sampleText)
    {
        try
        {
            if (controller == null || _gmcTextObjectField == null) return;
            if (_gmcTextObjectField.GetValue(controller) is not TextMeshProUGUI tmp || tmp == null) return;

            bool needsCjk = ContainsCjk(sampleText);
            if (!needsCjk) return;

            // 若当前已挂载本补丁的私有动态 CJK 字体，直接放行避免反复重解析
            if (_gmcPrivateOsCjkFont != null && tmp.font == _gmcPrivateOsCjkFont)
                return;

            // 在 Unity 主线程允许动态字体按需尝试烘焙字形（tryAddCharacter: true），准确判定是否真支持中文
            if (tmp.font != null && FontSupportsAllCjkChars(tmp.font, sampleText, tryAdd: true))
                return;

            var cjkFont = ResolveGameplayMessageCjkFont(sampleText);
            if (cjkFont == null) return;

            if (tmp.font != cjkFont)
            {
                tmp.font = cjkFont;
                tmp.UpdateMeshPadding();
                tmp.SetAllDirty();
                Interlocked.Increment(ref _gameplayMsgFontFixedCount);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsureGameplayMessageChineseFont: " + ex.Message);
        }
    }

    private static bool ContainsCjk(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= '\u4E00' && c <= '\u9FFF') return true;
        }
        return false;
    }

    private static bool FontSupportsAllCjkChars(TMP_FontAsset font, string text, bool tryAdd)
    {
        if (font == null) return false;
        try
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c >= '\u4E00' && c <= '\u9FFF')
                {
                    if (!font.HasCharacter(c, searchFallbacks: true, tryAddCharacter: tryAdd))
                        return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TMP_FontAsset ResolveGameplayMessageCjkFont(string sampleText)
    {
        string probeText = ContainsCjk(sampleText) ? sampleText : "空间放置";

        // 1. 优先零开销复用原版 NotoFontFallbackRuntime 已挂载 CJK 回退链的原生中文字库（必须实测支持中文，防止英文/未挂载回退链时误返回拉丁字体）
        try
        {
            var notoType = AccessTools.TypeByName("TheBazaar.Localization.NotoFontFallbackRuntime");
            if (notoType != null)
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                foreach (var name in new[] { "_loadedSansPrimary", "_loadedSerifPrimary", "_sansPrimary", "_serifPrimary" })
                {
                    var f = notoType.GetField(name, flags);
                    if (f?.GetValue(null) is TMP_FontAsset fa && fa != null
                        && fa.fallbackFontAssetTable != null && fa.fallbackFontAssetTable.Count > 0
                        && FontSupportsAllCjkChars(fa, probeText, tryAdd: true))
                    {
                        return fa;
                    }
                }
            }
        }
        catch { }

        // 2. 复用本插件 UI 已验证可用的中文字体（若 CustomGameplayUI 已初始化）
        try
        {
            var uiFont = CustomGameplayUI.Instance?.GetActiveUiFont();
            if (uiFont != null && FontSupportsAllCjkChars(uiFont, probeText, tryAdd: true))
                return uiFont;
        }
        catch { }

        // 3. 若原版默认字体支持中文则直接复用
        try
        {
            var def = TMP_Settings.defaultFontAsset;
            if (def != null && FontSupportsAllCjkChars(def, probeText, tryAdd: true))
                return def;
        }
        catch { }

        // 4. 隔离私有 OS 动态中文字体兜底（完整配置 Dynamic + 多图集 + 材质着色器 + 实测字形探测，绝不污染全局 TMP 回退表）
        if (_gmcPrivateOsCjkFont != null)
            return _gmcPrivateOsCjkFont;
        if (_gmcOsFontAttempted)
            return null;
        _gmcOsFontAttempted = true;

        try
        {
            string winFonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
            string[] candidates =
            {
                Path.Combine(winFonts, "msyh.ttc"),
                Path.Combine(winFonts, "msyhbd.ttc"),
                Path.Combine(winFonts, "simhei.ttf"),
                Path.Combine(winFonts, "simsun.ttc"),
            };
            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                TMP_FontAsset fa = null;
                try
                {
                    fa = TMP_FontAsset.CreateFontAsset(path, 0, 36, 4, GlyphRenderMode.SDFAA, 1024, 1024);
                    if (fa == null) continue;
                    fa.name = "BazaarLauncher_GameplayMsg_CJK";
                    fa.hideFlags = HideFlags.HideAndDontSave;
                    fa.atlasPopulationMode = AtlasPopulationMode.Dynamic;
                    fa.isMultiAtlasTexturesEnabled = true;

                    if (fa.material == null || fa.material.shader == null)
                    {
                        Shader shader = TMP_Settings.defaultFontAsset?.material?.shader
                            ?? Shader.Find("TextMeshPro/Mobile/Distance Field")
                            ?? Shader.Find("TextMeshPro/Distance Field");
                        if (shader != null)
                        {
                            var mat = new Material(shader)
                            {
                                name = "BazaarLauncher_GameplayMsg_CJK_Mat",
                                hideFlags = HideFlags.HideAndDontSave,
                            };
                            if (fa.atlasTexture != null)
                                mat.SetTexture(ShaderUtilities.ID_MainTex, fa.atlasTexture);
                            fa.material = mat;
                        }
                    }
                    else
                    {
                        fa.material.hideFlags = HideFlags.HideAndDontSave;
                        if (fa.atlasTexture != null && fa.material.GetTexture(ShaderUtilities.ID_MainTex) == null)
                            fa.material.SetTexture(ShaderUtilities.ID_MainTex, fa.atlasTexture);
                    }

                    if (fa.HasCharacter('空', searchFallbacks: false, tryAddCharacter: true)
                        && fa.HasCharacter('放', searchFallbacks: false, tryAddCharacter: true))
                    {
                        UnityEngine.Object.DontDestroyOnLoad(fa);
                        _gmcPrivateOsCjkFont = fa;
                        return fa;
                    }
                    DestroyTmpFontAssetWithGpuResources(ref fa);
                }
                catch
                {
                    DestroyTmpFontAssetWithGpuResources(ref fa);
                }
            }
        }
        catch { }

        return null;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  2. 问题 1：BoardManager 待删卡前置清理 + 禁用碰撞体防错位 + 通用看门狗
    // ════════════════════════════════════════════════════════════════════════

    private static bool ProcessPendingRemovalBeforeLayoutPrefix(object __instance, bool repositionExistingCards, ref Task __result)
    {
        try
        {
            if (!repositionExistingCards || __instance == null) return true;
            if (_bmCurrentStateProp?.GetValue(__instance) is not ERunState state) return true;

            // 原版仅对 Choice/TournamentPvpChoice 清理待删卡，此处补齐 Encounter / LevelUp / Loot / Pedestal
            if (state is not (ERunState.Encounter or ERunState.LevelUp or ERunState.Loot or ERunState.Pedestal))
                return true;

            var cardRemoval = GameInspector.GetDataCardRemoval();
            if (cardRemoval == null) return true;
            _cardRemovalHasPendingMethod ??= cardRemoval.GetType().GetMethod("HasCardsPendingRemoval", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_cardRemovalHasPendingMethod?.Invoke(cardRemoval, null) is not bool hasPending || !hasPending)
                return true;

            var ti = GameInspector.GetDataTransitionIn();
            if (!IsUnityObjectAlive(ti)) return true;
            _tiTryProcessPendingRemovalMethod ??= ti.GetType().GetMethod("TryProcessCardsPendingRemoval",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(bool), typeof(bool) }, null);
            if (_tiTryProcessPendingRemovalMethod == null) return true;

            if (_tiTryProcessPendingRemovalMethod.Invoke(ti, new object[] { false, false }) is Task task)
            {
                __result = task;
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ProcessPendingRemovalBeforeLayoutPrefix: " + ex.Message);
        }
        return true;
    }

    private static bool EnsureColliderLayoutGuardDelegates()
    {
        if (_ufColliderGetEnabledDelegate != null && _ufColliderSetEnabledDelegate != null)
            return true;

        _ufUnityColliderType ??= GameInspector.FindTypeSafe("UnityEngine.Collider");
        if (_ufUnityColliderType == null) return false;
        _ufColliderEnabledProp ??= _ufUnityColliderType.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
        if (_ufColliderEnabledProp == null) return false;

        try
        {
            var pCol = Expression.Parameter(typeof(object), "col");
            var pVal = Expression.Parameter(typeof(bool), "en");
            var propAcc = Expression.Property(Expression.Convert(pCol, _ufUnityColliderType), _ufColliderEnabledProp);
            _ufColliderGetEnabledDelegate = Expression.Lambda<Func<object, bool>>(propAcc, pCol).Compile();
            _ufColliderSetEnabledDelegate = Expression.Lambda<Action<object, bool>>(Expression.Assign(propAcc, pVal), pCol, pVal).Compile();
        }
        catch
        {
            _ufColliderGetEnabledDelegate = c => _ufColliderEnabledProp.GetValue(c) is bool b && b;
            _ufColliderSetEnabledDelegate = (c, v) => _ufColliderEnabledProp.SetValue(c, v);
        }

        if (_ufPhysicsSyncTransformsDelegate == null)
        {
            var physType = GameInspector.FindTypeSafe("UnityEngine.Physics");
            _ufPhysicsSyncTransformsMethod = physType?.GetMethod("SyncTransforms", BindingFlags.Public | BindingFlags.Static);
            if (_ufPhysicsSyncTransformsMethod != null)
            {
                try
                {
                    _ufPhysicsSyncTransformsDelegate = Expression.Lambda<Action>(Expression.Call(_ufPhysicsSyncTransformsMethod)).Compile();
                }
                catch
                {
                    _ufPhysicsSyncTransformsDelegate = () => _ufPhysicsSyncTransformsMethod.Invoke(null, null);
                }
            }
        }

        return true;
    }

    private static void LayoutGuardCardsCore(IEnumerable list, out List<object> state)
    {
        state = null;
        if (list == null) return;
        var lookup = GameInspector.GetDataLookup();
        if (lookup == null || !EnsureColliderLayoutGuardDelegates()) return;

        bool anyEnabled = false;
        foreach (var cardObj in list)
        {
            if (cardObj == null) continue;
            // 仅处理无主货架/选项卡（LeftSocketId == null），直接强类型读取 ICard.LeftSocketId 零反射零装箱
            if (cardObj is ICard ic)
            {
                if (ic.LeftSocketId.HasValue) continue;
            }
            else if (GameInspector.GetMember(cardObj, "LeftSocketId") != null)
            {
                continue;
            }

            var ctrlObj = GameInspector.GetCardControllerFast(lookup, cardObj);
            if (ctrlObj == null)
            {
                _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                ctrlObj = _getCardControllerMethod?.Invoke(lookup, new[] { cardObj });
            }
            if (ctrlObj is not Component comp || comp == null) continue;
            var col = comp.gameObject.GetComponent(_ufUnityColliderType);
            if (col != null && !_ufColliderGetEnabledDelegate(col))
            {
                _ufColliderSetEnabledDelegate(col, true);
                state ??= new List<object>(8);
                state.Add(col);
                anyEnabled = true;
            }
        }
        if (anyEnabled)
        {
            _ufPhysicsSyncTransformsDelegate?.Invoke();
            Interlocked.Increment(ref _layoutColliderGuardCount);
        }
    }

    private static void LayoutGuardCardsPrefixTyped(IEnumerable __0, out List<object> __state)
    {
        __state = null;
        try
        {
            LayoutGuardCardsCore(__0, out __state);
        }
        catch { }
    }

    private static void LayoutGuardCardsPrefix(object __instance, object[] __args, out List<object> __state)
    {
        __state = null;
        try
        {
            if (__args == null || __args.Length == 0 || __args[0] is not IEnumerable list) return;
            LayoutGuardCardsCore(list, out __state);
        }
        catch { }
    }

    private static void LayoutGuardCardsPostfix(List<object> __state)
    {
        // D4-P1-12：不依赖 IsStorageOpen，无条件成对还原 Prefix 临时启用的碰撞体，防止货架/选牌卡片在非储物箱态仍残留误开启碰撞体
        try
        {
            if (__state == null || __state.Count == 0 || _ufColliderSetEnabledDelegate == null) return;
            for (int i = 0; i < __state.Count; i++)
            {
                var col = __state[i];
                if (IsUnityObjectAlive(col))
                {
                    _ufColliderSetEnabledDelegate(col, false);
                }
            }
        }
        catch { }
    }

    private static void ProcessCardDealtGeneralWatchdogPostfix()
    {
        ScheduleGeneralShelfRevealWatchdog();
    }

    private static void ScheduleGeneralShelfRevealWatchdog()
    {
        try
        {
            int seq = Interlocked.Increment(ref _generalShelfWatchdogSeq);
            _ = Task.Delay(1350).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _generalShelfWatchdogSeq) != seq) return;
                MainThreadDispatcher.Enqueue(() => RunGeneralShelfRevealWatchdogOnMain(seq));
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void RunGeneralShelfRevealWatchdogOnMain(int expectedSeq)
    {
        try
        {
            if (Volatile.Read(ref _generalShelfWatchdogSeq) != expectedSeq) return;
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState) return;
            if (runState is not (ERunState.Choice or ERunState.TournamentPvpChoice or ERunState.Encounter or ERunState.LevelUp or ERunState.Loot))
                return;

            if (IsNewDayTransitionActiveOrPending()) return;
            if (_dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool canDisp && !canDisp) return;

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm) || _bmHasCardsToRevealMethod == null) return;
            if (IsBoardManagerBusy(bm)) return;
            if (_bmHasCardsToRevealMethod.Invoke(bm, null) is not bool hasToReveal || !hasToReveal) return;

            var ti = GetStaticDataMember("TransitionIn");
            if (!IsUnityObjectAlive(ti)) return;
            if (_tiIsProcessingProp != null && _tiIsProcessingProp.DeclaringType.IsInstanceOfType(ti)
                && _tiIsProcessingProp.GetValue(ti) is bool proc && proc)
                return;

            if (_tiTryRevealCardsMethod != null && _tiTryRevealCardsMethod.DeclaringType.IsInstanceOfType(ti))
            {
                _ = _tiTryRevealCardsMethod.Invoke(ti, null);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] General shelf reveal watchdog nudged TryRevealCards in state={runState}");
            }
        }
        catch { }
    }

    private static bool IsBoardManagerBusy(object bm)
    {
        try
        {
            if (_bmCardsBeingSpawnedField?.GetValue(bm) is bool bs && bs) return true;
            if (_bmCardsBeingDealtField?.GetValue(bm) is bool bd && bd) return true;
            if (_bmIsUpdatingBoardProp?.GetValue(bm) is bool ub && ub) return true;
            if (_bmIsRevealingField?.GetValue(bm) is bool rvf && rvf) return true;
            if (_bmIsRevealingField == null && _bmIsRevealingProp?.GetValue(bm) is bool rvp && rvp) return true;
            if (_bmIsLoadingCollectiblesField?.GetValue(bm) is bool lc && lc) return true;
        }
        catch { }
        return false;
    }

    // ════════════════════════════════════════════════════════════════════════
    //  3. 问题 5B & 6：槽位掩码前置解锁 + 对手物品必显 + Resume 物品技能自愈
    // ════════════════════════════════════════════════════════════════════════

    private static void ProcessCardSpawnedEventsUnlockPrefix(ref IEnumerable<GameSimEventCardSpawned> events)
    {
        try
        {
            var run = GameInspector.GetDataRun();
            if (run == null) return;

            // 1. 确保 Opponent 的 Hand / Socket 容器始终处于全解锁状态（防止客户端未初始化 UnlockedSockets 导致对手物品被 PlaceOnSocket 拒放）
            var opponent = GameInspector.GetMember(run, "Opponent");
            EnsurePlayerContainerSocketsUnlocked(opponent, 1023);

            // 2. 扫描本批次即将生成的玩家手牌槽位，按物品真实 Size (Small=1/Medium=2/Large=3) 前置补齐全部占用槽位掩码
            if (events != null)
            {
                var materialized = events as IList<GameSimEventCardSpawned> ?? events.ToList();
                events = materialized;

                int neededPlayerHandMask = 0;
                bool hasOpponentSpawn = false;
                bool hasPlayerItemSpawn = false;
                for (int i = 0; i < materialized.Count; i++)
                {
                    var ev = materialized[i];
                    if (ev == null) continue;
                    if (ev.CombatantId == ECombatantId.Opponent)
                    {
                        hasOpponentSpawn = true;
                    }
                    else if (ev.CombatantId == ECombatantId.Player)
                    {
                        if (ev.Type == ECardType.Item)
                        {
                            hasPlayerItemSpawn = true;
                        }
                        if (ev.Section == EInventorySection.Hand && ev.Socket.HasValue)
                        {
                            int sock = (int)ev.Socket.Value;
                            int width = ResolveSpawnedCardSlotWidth(ev.TemplateId);
                            int endSock = Math.Min(10, sock + width);
                            for (int s = Math.Max(0, sock); s < endSock; s++)
                            {
                                neededPlayerHandMask |= (1 << s);
                            }
                        }
                    }
                }

                if (neededPlayerHandMask != 0)
                {
                    var player = GameInspector.GetMember(run, "Player");
                    EnsurePlayerContainerSocketsUnlocked(player, neededPlayerHandMask, unionOnly: true, socketMaskOverride: neededPlayerHandMask);
                }

                if (hasOpponentSpawn)
                {
                    ScheduleOpponentCardsVisibilitySweep();
                }

                if (hasPlayerItemSpawn)
                {
                    _playerSpawnSweepWindowUntil = Time.unscaledTime + 8f;
                    SchedulePlayerSpawnedCardsVisibilitySweep(450, 1250, 2400, 3800);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ProcessCardSpawnedEventsUnlockPrefix: " + ex.Message);
        }
    }

    private static int ResolveSpawnedCardSlotWidth(string templateId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(templateId) || !Guid.TryParse(templateId, out Guid parsedId))
                return 1;
            var tpl = ResolveCardTemplateById(parsedId);
            if (tpl != null)
            {
                int sz = (int)tpl.Size;
                if (sz >= 1 && sz <= 3) return sz;
            }
        }
        catch { }
        return 1;
    }

    private static void ProcessCardSpawnedEventsSweepPostfix()
    {
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState &&
                runState is ERunState.PVPCombat or ERunState.Combat)
            {
                ScheduleOpponentCardsVisibilitySweep();
            }
        }
        catch { }
    }

    private static void EnsurePlayerContainerSocketsUnlocked(object playerObj, int requiredMask, bool unionOnly = false, int socketMaskOverride = 1023)
    {
        if (playerObj == null) return;
        try
        {
            if (requiredMask != 0)
            {
                var hand = GameInspector.GetMember(playerObj, "Hand");
                TryUnlockContainerObject(hand, requiredMask, unionOnly);
            }
            if (socketMaskOverride != 0)
            {
                var socket = GameInspector.GetMember(playerObj, "Socket");
                if (socket != null)
                    TryUnlockContainerObject(socket, socketMaskOverride, unionOnly: true);
            }
        }
        catch { }
    }

    private static void TryUnlockContainerObject(object inventoryObj, int requiredMask, bool unionOnly)
    {
        if (inventoryObj == null || requiredMask == 0) return;
        var container = GameInspector.GetMember(inventoryObj, "Container") ?? inventoryObj;
        if (container == null) return;

        // SocketedContainer.UnlockedSockets 在 BazaarGameShared.dll 中是 public ushort 字段（非属性），直接强类型读写零反射损耗
        if (container is SocketedContainer sc)
        {
            ushort cur = sc.UnlockedSockets;
            ushort target = (ushort)(unionOnly ? (cur | requiredMask) : (cur == 0 ? requiredMask : (cur | requiredMask)));
            if (target != cur)
            {
                sc.UnlockedSockets = target;
            }
            return;
        }

        // 兜底：若出现自定义派生容器类型，依次兼容 Field / Property / UnlockSocket(int)
        var t = container.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        var field = t.GetField("UnlockedSockets", flags);
        if (field != null)
        {
            object curObj = field.GetValue(container);
            int cur = curObj != null ? Convert.ToInt32(curObj) : 0;
            int target = unionOnly ? (cur | requiredMask) : (cur == 0 ? requiredMask : (cur | requiredMask));
            if (target != cur)
            {
                object converted = field.FieldType.IsEnum
                    ? Enum.ToObject(field.FieldType, target)
                    : Convert.ChangeType(target, field.FieldType);
                field.SetValue(container, converted);
            }
            return;
        }

        var prop = t.GetProperty("UnlockedSockets", flags);
        if (prop != null && prop.CanRead && prop.CanWrite)
        {
            object curObj = prop.GetValue(container);
            int cur = curObj != null ? Convert.ToInt32(curObj) : 0;
            int target = unionOnly ? (cur | requiredMask) : (cur == 0 ? requiredMask : (cur | requiredMask));
            if (target != cur)
            {
                object converted = prop.PropertyType.IsEnum
                    ? Enum.ToObject(prop.PropertyType, target)
                    : Convert.ChangeType(target, prop.PropertyType);
                prop.SetValue(container, converted);
            }
        }
    }

    private static void BoardManagerSpawnCardsPrefix(object __instance, object cards, ref bool rebuildSkillPresentationsFromSnapshot)
    {
        try
        {
            if (rebuildSkillPresentationsFromSnapshot || cards is not IEnumerable list) return;

            // 仅在加载/Resume 初期（CanWeDisplaySequenceNodes == false）且非战斗态、本批含玩家技能时，
            // 确认双侧 SkillPresentationManager 均存活且当前尚未渲染任何玩家技能代理，才强制走 Initialize 批量重建，
            // 既规避逐个 Add() 播放时间轴中断导致技能与后续物品丢失，又避免二次局部批次清空已有技能或触发 OpponentSPM 空引用
            bool canDisplay = _dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool cd && cd;
            if (canDisplay) return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState &&
                runState is ERunState.Combat or ERunState.PVPCombat)
            {
                return;
            }

            if (!IsUnityObjectAlive(GetStaticDataMember("PlayerSkillPresentationManager"))
                || !IsUnityObjectAlive(GetStaticDataMember("OpponentSkillPresenationManager")))
            {
                return;
            }

            var run = GameInspector.GetDataRun();
            var player = GameInspector.GetMember(run, "Player");
            if (player == null) return;

            bool hasPlayerSkill = false;
            foreach (var cardObj in list)
            {
                if (cardObj is ICard ic && ic.Type == ECardType.Skill)
                {
                    var owner = GameInspector.GetMember(cardObj, "Owner");
                    if (ReferenceEquals(owner, player))
                    {
                        hasPlayerSkill = true;
                        break;
                    }
                }
            }

            if (!hasPlayerSkill) return;

            // 若当前已存在已渲染的玩家技能代理，交由 RunResumeIntegritySweepOnMain 按全量实体列表增量校验，避免局部 Initialize 冲掉已有技能
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (lookup != null)
            {
                _lookupGetSkillProxiesMethod ??= lookup.GetType().GetMethod("GetSkillProxyRendererCollection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_lookupGetSkillProxiesMethod?.Invoke(lookup, null) is IEnumerable proxies)
                {
                    foreach (var proxy in proxies)
                    {
                        var c = GameInspector.GetMember(proxy, "Card");
                        if (c != null && ReferenceEquals(GameInspector.GetMember(c, "Owner"), player))
                            return;
                    }
                }
            }

            rebuildSkillPresentationsFromSnapshot = true;
            BazaarLauncherPlugin.Log?.LogInfo("[UserFix] Resume SpawnCards: forced rebuildSkillPresentationsFromSnapshot=true for player skills");
        }
        catch { }
    }

    private static Exception BoardManagerSpawnCardsFinalizer(object __instance, Exception __exception, ref Task __result)
    {
        try
        {
            if (__exception != null)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: BoardManager.SpawnCards 同步异常，兜底清理技能待展现队列并复位 IsUpdatingSkillBoard: {__exception.Message}");
                CleanupSpawnCardsSkillQueuesOnMain(__instance, forceResetSkillUpdating: true);
                __result = Task.CompletedTask;
                return null;
            }

            if (__result == null || __result.IsCompleted)
            {
                bool faulted = __result != null && (__result.IsFaulted || __result.IsCanceled);
                CleanupSpawnCardsSkillQueuesOnMain(__instance, forceResetSkillUpdating: faulted);
                RunPostSpawnCardsCombatOpponentSweep();
                return null;
            }

            __result = WrapBoardManagerSpawnCardsTask(__result, __instance);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardManagerSpawnCardsFinalizer: " + ex.Message);
        }
        return __exception;
    }

    private static async Task WrapBoardManagerSpawnCardsTask(Task inner, object bm)
    {
        bool hadError = false;
        try
        {
            await inner;
        }
        catch (OperationCanceledException)
        {
            hadError = true;
            throw;
        }
        catch (Exception ex)
        {
            hadError = true;
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: BoardManager.SpawnCards 异步异常，兜底清理技能队列: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            MainThreadDispatcher.Enqueue(() =>
            {
                CleanupSpawnCardsSkillQueuesOnMain(bm, forceResetSkillUpdating: hadError);
                RunPostSpawnCardsCombatOpponentSweep();
            });
        }
    }

    private static void RunPostSpawnCardsCombatOpponentSweep()
    {
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState
                && runState is ERunState.PVPCombat or ERunState.Combat)
            {
                EnsureOpponentCardsVisibleOnMain();
            }
        }
        catch { }
    }

    /// <summary>
    /// P1-11 根治：确保 BoardManager.SpawnCards 异常或提前退出后必定清空 skillsForPlayerPresentation / skillsForOpponentPresentation
    /// 并复位 IsUpdatingSkillBoard = false，彻底切断“遗留队列触发滚雪球克隆 7 个钻石技能分身”的恶性循环。
    /// </summary>
    private static void CleanupSpawnCardsSkillQueuesOnMain(object bm, bool forceResetSkillUpdating)
    {
        try
        {
            if (IsUnityObjectAlive(bm))
            {
                bool stillUpdating = _bmIsUpdatingBoardProp?.GetValue(bm) is bool ub && ub;
                if (!stillUpdating || forceResetSkillUpdating)
                {
                    if (_bmSkillsForPlayerPresField?.GetValue(bm) is IList playerSkills && playerSkills.Count > 0)
                    {
                        int staleCount = playerSkills.Count;
                        playerSkills.Clear();
                        int cnt = Interlocked.Increment(ref _spawnCardsQueueCleanedCount);
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"CompatAuditPatch[P1-11]: SpawnCards 退出后残留 skillsForPlayerPresentation={staleCount}，已兜底清空防技能克隆爆炸 (count={cnt})");
                    }
                    if (_bmSkillsForOpponentPresField?.GetValue(bm) is IList oppSkills && oppSkills.Count > 0)
                    {
                        oppSkills.Clear();
                    }
                }
            }

            if (forceResetSkillUpdating || Volatile.Read(ref _activeSkillAddCount) <= 0)
            {
                ResetSkillBoardUpdatingFlag(GetStaticDataMember("PlayerSkillPresentationManager"));
                ResetSkillBoardUpdatingFlag(GetStaticDataMember("OpponentSkillPresenationManager"));
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CleanupSpawnCardsSkillQueuesOnMain: " + ex.Message);
        }
    }

    private static void BoardManagerPlayRevealPostfix(Task __result)
    {
        // 性能优化：仅在开局/Resume 启动窗口或近期玩家衍生/跨天物品生成窗口内触发巡检，日常局内翻牌零开销早退！
        bool inResumeWindow = Time.unscaledTime <= _resumeIntegritySweepWindowUntil;
        bool inPlayerSpawnWindow = Time.unscaledTime <= _playerSpawnSweepWindowUntil;
        bool inJs01Window = Time.unscaledTime <= _js01StartupWindowUntil;
        if (!inResumeWindow && !inPlayerSpawnWindow && !inJs01Window)
            return;

        try
        {
            if (__result == null || __result.IsCompleted)
            {
                if (GameInspector.GetDataCanWeDisplaySeqNodes())
                {
                    if (inJs01Window) TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
                    if (inResumeWindow) ScheduleResumeIntegritySweep(350);
                    if (inPlayerSpawnWindow) SchedulePlayerSpawnedCardsVisibilitySweep(200);
                }
                return;
            }

            // PlayRevealAnimations 为 async Task，必须在完整动画结束后再安排巡检，避免 _isRevealing 仍为 true 时过早退出
            __result.ContinueWith(_ =>
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        if (!GameInspector.GetDataCanWeDisplaySeqNodes()) return;
                        if (Time.unscaledTime <= _js01StartupWindowUntil)
                        {
                            TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
                        }
                        if (Time.unscaledTime <= _resumeIntegritySweepWindowUntil)
                        {
                            ScheduleResumeIntegritySweep(250);
                        }
                        if (Time.unscaledTime <= _playerSpawnSweepWindowUntil)
                        {
                            SchedulePlayerSpawnedCardsVisibilitySweep(200);
                        }
                    }
                    catch { }
                });
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void NewDayTransitionClosePostfix()
    {
        try
        {
            if (Time.unscaledTime <= _playerSpawnSweepWindowUntil)
            {
                SchedulePlayerSpawnedCardsVisibilitySweep(200, 900);
            }
        }
        catch { }
    }

    private static void StartRunFinalizePostfix(Task __result)
    {
        _resumeIntegritySweepWindowUntil = Time.unscaledTime + 8f;
        bool alreadyReconciled = IsCurrentRunAlreadyReconciledForJs01();
        if (alreadyReconciled)
        {
            _js01StartupWindowUntil = 0f;
        }
        else
        {
            _js01StartupWindowUntil = Time.unscaledTime + 10f;
        }

        if (__result == null)
        {
            if (!alreadyReconciled)
            {
                ScheduleStartingEntitiesReconcile(120, 350, 750, 1300, 2100, 3200);
            }
            ScheduleResumeIntegritySweep(450, 1300);
            return;
        }
        try
        {
            __result.ContinueWith(_ =>
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    _resumeIntegritySweepWindowUntil = Time.unscaledTime + 8f;
                    if (IsCurrentRunAlreadyReconciledForJs01())
                    {
                        _js01StartupWindowUntil = 0f;
                        return;
                    }
                    _js01StartupWindowUntil = Time.unscaledTime + 10f;
                    // 若首帧揭示已提前结束，立刻尝试执行开局预生成实体差量补建；否则由后续重试或 PlayRevealAnimations 收尾无缝接管
                    TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
                    if (!IsCurrentRunAlreadyReconciledForJs01())
                    {
                        ScheduleStartingEntitiesReconcile(120, 350, 750, 1300, 2100, 3200);
                    }
                });
                ScheduleResumeIntegritySweep(250, 1100);
            }, TaskScheduler.Default);
        }
        catch { }
    }

    private static void ScheduleOpponentCardsVisibilitySweep()
    {
        try
        {
            int seq = Interlocked.Increment(ref _opponentRevealSweepSeq);
            foreach (int delay in new[] { 250, 750, 1400 })
            {
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _opponentRevealSweepSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(EnsureOpponentCardsVisibleOnMain);
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void EnsureOpponentCardsVisibleOnMain()
    {
        try
        {
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState ||
                runState is not (ERunState.PVPCombat or ERunState.Combat))
            {
                return;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm)) return;

            var run = GameInspector.GetDataRun();
            var opponent = GameInspector.GetMember(run, "Opponent");
            if (opponent == null) return;

            var entities = GameInspector.GetDataEntities();
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (entities == null || lookup == null) return;

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null) return;

            var hiddenOppCtrls = new List<object>();
            var missingOppCards = new List<object>();

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic || ic.Type != ECardType.Item) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, opponent)) continue;

                var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                if (!IsUnityObjectAlive(ctrl))
                {
                    missingOppCards.Add(cardObj);
                    continue;
                }

                EnsureCardControllerVisibleCache(ctrl);
                bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                if (!visible)
                {
                    hiddenOppCtrls.Add(ctrl);
                }
            }

            if (hiddenOppCtrls.Count > 0)
            {
                // 先调原生 ShowOpponentCards()（其内部按 !IsCardVisible 过滤并同步刷新 Heated/Chilled VFX），再补翻面 Animator 参数
                if (_bmShowOpponentCardsMethod != null)
                {
                    try { _bmShowOpponentCardsMethod.Invoke(bm, null); } catch { }
                }
                for (int i = 0; i < hiddenOppCtrls.Count; i++)
                {
                    ForceShowCardController(hiddenOppCtrls[i]);
                }
                Interlocked.Increment(ref _opponentCardsForceShownCount);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Forced ShowOpponentCards() for {hiddenOppCtrls.Count} late-spawned opponent item(s)");
            }

            if (missingOppCards.Count > 0 && !IsBoardManagerBusy(bm))
            {
                TryRespawnMissingCards(bm, missingOppCards, rebuildSkills: false);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsureOpponentCardsVisibleOnMain: " + ex.Message);
        }
    }

    private static void SchedulePlayerSpawnedCardsVisibilitySweep(params int[] delaysMs)
    {
        try
        {
            int[] delays = (delaysMs != null && delaysMs.Length > 0)
                ? delaysMs
                : new[] { 450, 1250, 2400, 3800 };
            int seq = Interlocked.Increment(ref _playerSpawnSweepSeq);
            foreach (int delay in delays)
            {
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _playerSpawnSweepSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => EnsurePlayerSpawnedCardsVisibleOnMain(seq));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void EnsurePlayerSpawnedCardsVisibleOnMain(int expectedSeq)
    {
        try
        {
            if (Volatile.Read(ref _playerSpawnSweepSeq) != expectedSeq) return;
            if (IsNewDayTransitionActiveOrPending()) return;
            if (_dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool canDisp && !canDisp) return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState &&
                runState is ERunState.PVPCombat or ERunState.Combat or ERunState.EndRunVictory or ERunState.EndRunDefeat)
            {
                return;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm) || IsBoardManagerBusy(bm)) return;

            var run = GameInspector.GetDataRun();
            var player = GameInspector.GetMember(run, "Player");
            var entities = GameInspector.GetDataEntities();
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (player == null || entities == null || lookup == null) return;

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null) return;

            bool storageOpen = _dataIsStorageOpenProp?.GetValue(null) is bool so && so;
            var missingPlayerItems = new List<object>();
            int revealedCount = 0;

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic || ic.Type != ECardType.Item) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, player)) continue;

                var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                if (!IsUnityObjectAlive(ctrl))
                {
                    missingPlayerItems.Add(cardObj);
                    continue;
                }

                var secObj = GameInspector.GetMember(cardObj, "Section");
                if (secObj is EInventorySection sec
                    && (sec == EInventorySection.Hand || (sec == EInventorySection.Stash && storageOpen))
                    && ctrl is Component comp && comp.gameObject.activeInHierarchy)
                {
                    EnsureCardControllerVisibleCache(ctrl);
                    bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                    if (!visible)
                    {
                        ForceShowCardController(ctrl);
                        revealedCount++;
                    }
                }
            }

            if (revealedCount > 0)
            {
                Interlocked.Add(ref _resumeCardsRecoveredCount, revealedCount);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Post-spawn sweep revealed {revealedCount} hidden player item(s)");
            }

            if (missingPlayerItems.Count > 0 && !IsBoardManagerBusy(bm))
            {
                Interlocked.Add(ref _resumeCardsRecoveredCount, missingPlayerItems.Count);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Post-spawn sweep respawning {missingPlayerItems.Count} missing player item controller(s)");
                TryRespawnMissingCards(bm, missingPlayerItems, rebuildSkills: false);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsurePlayerSpawnedCardsVisibleOnMain: " + ex.Message);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  4. JS-01（方案 A1）：开局预生成实体差量补建（SocketEffect / 预设 Item / 预设 Skill）
    //     根治 P1-10 拆包 + StartRunAppState 跳过 GameStateHandler.SyncItems 导致的
    //     厨师 Jules 冰火位、Hero8 音符及自定义开局预设物品/技能开局隐形与容器未落盘问题。
    // ════════════════════════════════════════════════════════════════════════

    private static bool IsSimHandlersProcessing()
    {
        try
        {
            if (_appStateSimHandlersProcessingProp?.GetValue(null) is bool simProc && simProc)
                return true;
            if (_appStateGameSimHandlerProcessingProp?.GetValue(null) is bool gsProc && gsProc)
                return true;
        }
        catch { }
        return false;
    }

    private static bool IsBoardReadyAndSettledForStartingReconcile(object bm, bool allowCardsToReveal)
    {
        try
        {
            if (!IsUnityObjectAlive(bm)) return false;
            if (_bmIsInitializedProp?.GetValue(bm) is bool isInit && !isInit) return false;
            if (IsSimHandlersProcessing()) return false;
            if (!GameInspector.GetDataCanWeDisplaySeqNodes()) return false;
            if (IsBoardManagerBusy(bm)) return false;
            if (_bmIsCarpetUnrollingProp?.GetValue(bm) is bool unrolling && unrolling) return false;
            if (_bmIsUpdatingSkillBoardProp?.GetValue(bm) is bool updSkill && updSkill) return false;
            if (!allowCardsToReveal && _bmHasCardsToRevealMethod != null
                && _bmHasCardsToRevealMethod.Invoke(bm, null) is bool hasToReveal && hasToReveal)
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveCurrentRunReconcileKey(object run)
    {
        if (run == null) return string.Empty;
        try
        {
            if (_appStateCachedRunInitializedField?.GetValue(null) is NetMessageRunInitialized ri
                && !string.IsNullOrWhiteSpace(ri.RunId))
            {
                return ri.RunId.Trim();
            }

            string id = GameInspector.GetMember(run, "RunId")?.ToString()
                ?? GameInspector.GetMember(run, "Id")?.ToString();
            if (!string.IsNullOrWhiteSpace(id))
                return id.Trim();

            return $"runobj:{RuntimeHelpers.GetHashCode(run)}|{GameInspector.GetMember(run, "GameModeId")}";
        }
        catch
        {
            return $"runobj:{RuntimeHelpers.GetHashCode(run)}";
        }
    }

    private static bool IsRunAlreadyReconciledForStartingEntities(string runKey)
    {
        if (string.IsNullOrEmpty(runKey)) return false;
        lock (_js01ReconcileLock)
        {
            return _js01ReconciledRunKeys.Contains(runKey);
        }
    }

    private static bool TryMarkRunReconciledForStartingEntities(string runKey)
    {
        if (string.IsNullOrEmpty(runKey)) return false;
        lock (_js01ReconcileLock)
        {
            return _js01ReconciledRunKeys.Add(runKey);
        }
    }

    private static void UnmarkRunReconciledForStartingEntities(string runKey)
    {
        if (string.IsNullOrEmpty(runKey)) return;
        lock (_js01ReconcileLock)
        {
            _js01ReconciledRunKeys.Remove(runKey);
        }
    }

    private static bool IsCurrentRunAlreadyReconciledForJs01()
    {
        try
        {
            var run = GameInspector.GetDataRun();
            if (run == null) return false;
            string runKey = ResolveCurrentRunReconcileKey(run);
            return !string.IsNullOrEmpty(runKey) && IsRunAlreadyReconciledForStartingEntities(runKey);
        }
        catch
        {
            return false;
        }
    }

    private static void ScheduleStartingEntitiesReconcile(params int[] delaysMs)
    {
        if (delaysMs == null || delaysMs.Length == 0) return;
        try
        {
            int seq = Interlocked.Increment(ref _js01ReconcileSeq);
            for (int i = 0; i < delaysMs.Length; i++)
            {
                int delay = delaysMs[i];
                bool allowFallback = delay >= 2500;
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _js01ReconcileSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => TryReconcileStartingEntitiesOnMain(seq, allowFallback));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void TryReconcileStartingEntitiesOnMain(int? expectedSeq, bool allowFallbackWhileCardsToReveal)
    {
        if (expectedSeq.HasValue && Volatile.Read(ref _js01ReconcileSeq) != expectedSeq.Value)
            return;

        object run;
        object playerObj;
        IDictionary entities;
        object lookup;
        object bm;
        string runKey;

        try
        {
            string appStateName = GameInspector.GetAppStateName();
            if (string.IsNullOrEmpty(appStateName)
                || appStateName is "null" or "err" or "EmptyState" or "StartRunAppState" or "StartTournamentSpectateAppState" or "ReplayState")
            {
                return;
            }

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState
                && runState is ERunState.EndRunVictory or ERunState.EndRunDefeat)
            {
                return;
            }

            run = GameInspector.GetDataRun();
            if (run == null) return;

            runKey = ResolveCurrentRunReconcileKey(run);
            if (string.IsNullOrEmpty(runKey)) return;
            if (IsRunAlreadyReconciledForStartingEntities(runKey))
            {
                _js01StartupWindowUntil = 0f;
                return;
            }

            bm = GameInspector.GetBoardManagerCached();
            if (!IsBoardReadyAndSettledForStartingReconcile(bm, allowFallbackWhileCardsToReveal))
                return;

            playerObj = GameInspector.GetMember(run, "Player");
            entities = GameInspector.GetDataEntities();
            lookup = GameInspector.GetDataLookup();
            if (playerObj == null || entities == null || lookup == null)
                return;
        }
        catch
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _js01ReconcileInFlight, 1, 0) != 0)
            return;

        bool asyncContinuationOwnsRelease = false;
        try
        {
            if (IsRunAlreadyReconciledForStartingEntities(runKey))
            {
                _js01StartupWindowUntil = 0f;
                return;
            }

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _lookupGetSkillProxiesMethod ??= lookup.GetType().GetMethod("GetSkillProxyRendererCollection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null)
                return;

            var missingSocketEffects = new List<object>();
            var missingItems = new List<object>();
            var allPlayerSkills = new List<object>();

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, playerObj)) continue;

                if (IsSocketEffectCardObject(cardObj))
                {
                    if (!ic.LeftSocketId.HasValue) continue;
                    int sockIdx = (int)ic.LeftSocketId.Value;
                    if (sockIdx < 0 || sockIdx >= 10) continue;

                    // 防御性对齐：DTOUtils.GetSection 依赖 Section == Hand 将玩家插座映射至 BazaarBoard.ESections.Player
                    if (!ic.Section.HasValue && _cardSectionProp != null && _cardSectionProp.CanWrite)
                    {
                        try { _cardSectionProp.SetValue(cardObj, (EInventorySection?)EInventorySection.Hand); } catch { }
                    }

                    var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                    if (!IsUnityObjectAlive(ctrl))
                    {
                        missingSocketEffects.Add(cardObj);
                    }
                    continue;
                }

                if (ic.Type == ECardType.Item)
                {
                    if (!ic.LeftSocketId.HasValue || !ic.Section.HasValue) continue;
                    if (ic.Section.Value is not (EInventorySection.Hand or EInventorySection.Stash)) continue;

                    var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                    if (!IsUnityObjectAlive(ctrl))
                    {
                        missingItems.Add(cardObj);
                    }
                    continue;
                }

                if (ic.Type == ECardType.Skill)
                {
                    allPlayerSkills.Add(cardObj);
                }
            }

            // 核查玩家技能表现代理（PlayerSkillPresentationManager）是否齐全
            int missingSkillsCount = 0;
            if (allPlayerSkills.Count > 0)
            {
                var existingSkillIds = CollectAliveSkillProxyInstanceIds(lookup);
                for (int i = 0; i < allPlayerSkills.Count; i++)
                {
                    if (allPlayerSkills[i] is ICard sic && !existingSkillIds.Contains(sic.GetInstanceId()))
                    {
                        missingSkillsCount++;
                    }
                }
            }

            // 快路径：Resume Run 或无开局预生成实体时所有控制器/技能代理已就绪，标记本局已幂等收口后零额外开销直接返回
            if (missingSocketEffects.Count == 0 && missingItems.Count == 0 && missingSkillsCount == 0)
            {
                TryMarkRunReconciledForStartingEntities(runKey);
                _js01StartupWindowUntil = 0f;
                return;
            }

            // 若存在缺失技能但 PlayerSkillPresentationManager 尚未初始化或正在刷新，延后到下一次重试而不提前标为已收口
            if (missingSkillsCount > 0)
            {
                var spm = GetStaticDataMember("PlayerSkillPresentationManager");
                if (!IsUnityObjectAlive(spm) || IsSkillBoardUpdating(spm))
                {
                    return;
                }
            }

            // 1. 容器真源对齐（仅在存在缺失实体时执行）：
            //    - SocketEffect：复用 P2-39 逻辑，同时安全写入 Player.Socket.Container 并对齐 Player.SocketEffects.Container
            //    - Item：按 Section/LeftSocketId/Size 解锁掩码并检查占位后安全写入 Hand/Stash 容器
            //    - Skill：幂等同步至 Player.Skills 集合（供融合/光环检索）
            var iPlayer = playerObj as IPlayer;
            if (missingSocketEffects.Count > 0 && iPlayer != null)
            {
                SyncPlayerSocketEffectContainers(iPlayer, entities, syncLegacySocketEffectsContainer: true);
            }
            if (missingItems.Count > 0 && iPlayer != null)
            {
                EnsurePlayerItemsInContainersSafe(iPlayer, missingItems, entities);
            }
            if (missingSkillsCount > 0)
            {
                EnsurePlayerSkillsListSynced(playerObj, allPlayerSkills);
            }

            // 2. 合并 SocketEffect + Item 执行单次受 P1-11 Finalizer 保护的 BoardManager.SpawnCards 差量补建；
            //    Skill 走独立的 PlayerSkillPresentationManager.Initialize(allPlayerSkills) 批量重建，避免触碰 OpponentSPM 或触发 P1-11 Add 克隆。
            //    严格遵循“确认有效发起/完成后再标记收口并累加统计”，避免反射失败或未实际补建时锁死重试与虚增计数。
            var missingBoardCards = new List<object>(missingSocketEffects.Count + missingItems.Count);
            missingBoardCards.AddRange(missingSocketEffects);
            missingBoardCards.AddRange(missingItems);

            if (missingBoardCards.Count > 0)
            {
                Task spawnTask = TryRespawnMissingCardsTask(bm, missingBoardCards, rebuildSkills: false);
                if (spawnTask == null)
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"[JS-01] BoardManager.SpawnCards did not launch for run={runKey} " +
                        $"(socketEffects={missingSocketEffects.Count}, items={missingItems.Count}); keeping unreconciled for retry.");
                    return;
                }

                if (!spawnTask.IsCompleted)
                {
                    // 异步补建已有效启动：先标记本 RunId 防止期间其它定时回调重入；若异步异常或后续技能重建未就绪则回退标记允许重试
                    TryMarkRunReconciledForStartingEntities(runKey);
                    _js01StartupWindowUntil = 0f;
                    asyncContinuationOwnsRelease = true;
                    int launchEpoch = Volatile.Read(ref _js01RunEpoch);
                    string runKeySnapshot = runKey;
                    var spawnedSocketEffectsSnapshot = missingSocketEffects;
                    var spawnedItemsSnapshot = missingItems;
                    var skillsSnapshot = missingSkillsCount > 0 ? allPlayerSkills : null;
                    int skillsMissingSnapshot = missingSkillsCount;

                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[JS-01] Reconciling starting pre-spawned entities (run={runKeySnapshot}): " +
                        $"socketEffects={spawnedSocketEffectsSnapshot.Count}, items={spawnedItemsSnapshot.Count}, skills={skillsMissingSnapshot}");

                    spawnTask.ContinueWith(completedTask =>
                    {
                        MainThreadDispatcher.Enqueue(() =>
                        {
                            // 若等待异步 SpawnCards 期间发生 Data.ResetRunData / 切场 / 局结束，旧局续体直接静默退出，严禁干扰新局
                            if (Volatile.Read(ref _js01RunEpoch) != launchEpoch)
                                return;
                            try
                            {
                                if (completedTask.IsFaulted || completedTask.IsCanceled)
                                {
                                    UnmarkRunReconciledForStartingEntities(runKeySnapshot);
                                    _js01StartupWindowUntil = Math.Max(_js01StartupWindowUntil, Time.unscaledTime + 4f);
                                    ScheduleStartingEntitiesReconcile(400, 1200);
                                    BazaarLauncherPlugin.Log?.LogWarning(
                                        $"[JS-01] Async SpawnCards faulted/canceled for run={runKeySnapshot}; unmarked reconciled for retry.");
                                    return;
                                }

                                if (spawnedSocketEffectsSnapshot.Count > 0)
                                    Interlocked.Add(ref _js01StartingSocketEffectsRecoveredCount, spawnedSocketEffectsSnapshot.Count);
                                if (spawnedItemsSnapshot.Count > 0)
                                    Interlocked.Add(ref _js01StartingItemsRecoveredCount, spawnedItemsSnapshot.Count);

                                FinalizeStartingBoardSpawnOnMain(bm, lookup, spawnedSocketEffectsSnapshot, spawnedItemsSnapshot);
                                if (skillsSnapshot != null && skillsSnapshot.Count > 0)
                                {
                                    if (!TryRebuildPlayerSkillPresentation(skillsSnapshot, skillsMissingSnapshot, isJs01Starting: true))
                                    {
                                        UnmarkRunReconciledForStartingEntities(runKeySnapshot);
                                        _js01StartupWindowUntil = Math.Max(_js01StartupWindowUntil, Time.unscaledTime + 4f);
                                        ScheduleStartingEntitiesReconcile(400, 1200);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.FinalizeStartingBoardSpawnOnMain: " + ex.Message);
                            }
                            finally
                            {
                                if (Volatile.Read(ref _js01RunEpoch) == launchEpoch)
                                {
                                    Interlocked.Exchange(ref _js01ReconcileInFlight, 0);
                                }
                            }
                        });
                    }, TaskScheduler.Default);
                }
                else
                {
                    if (spawnTask.IsFaulted || spawnTask.IsCanceled)
                    {
                        BazaarLauncherPlugin.Log?.LogWarning(
                            $"[JS-01] Sync SpawnCards faulted/canceled for run={runKey}; keeping unreconciled for retry.");
                        return;
                    }

                    if (missingSocketEffects.Count > 0)
                        Interlocked.Add(ref _js01StartingSocketEffectsRecoveredCount, missingSocketEffects.Count);
                    if (missingItems.Count > 0)
                        Interlocked.Add(ref _js01StartingItemsRecoveredCount, missingItems.Count);

                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[JS-01] Reconciled starting pre-spawned entities (run={runKey}): " +
                        $"socketEffects={missingSocketEffects.Count}, items={missingItems.Count}, skills={missingSkillsCount}");

                    FinalizeStartingBoardSpawnOnMain(bm, lookup, missingSocketEffects, missingItems);

                    bool skillsOk = missingSkillsCount == 0
                        || TryRebuildPlayerSkillPresentation(allPlayerSkills, missingSkillsCount, isJs01Starting: true);
                    if (skillsOk)
                    {
                        TryMarkRunReconciledForStartingEntities(runKey);
                        _js01StartupWindowUntil = 0f;
                    }
                }
            }
            else if (missingSkillsCount > 0)
            {
                if (TryRebuildPlayerSkillPresentation(allPlayerSkills, missingSkillsCount, isJs01Starting: true))
                {
                    TryMarkRunReconciledForStartingEntities(runKey);
                    _js01StartupWindowUntil = 0f;
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"[JS-01] Reconciled starting pre-spawned skills (run={runKey}): skills={missingSkillsCount}");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryReconcileStartingEntitiesOnMain: " + ex.Message);
        }
        finally
        {
            if (!asyncContinuationOwnsRelease)
            {
                Interlocked.Exchange(ref _js01ReconcileInFlight, 0);
            }
        }
    }

    private static void FinalizeStartingBoardSpawnOnMain(
        object bm,
        object lookup,
        List<object> spawnedSocketEffects,
        List<object> spawnedItems)
    {
        if (!IsUnityObjectAlive(bm) || lookup == null) return;

        // 1. 若补建了手牌/背包物品，调用原生 MarkBoardAsDirty() 让 UpdateBoard() 消费 cardItemBoardAnimationController._cardsForMovement，
        //    同时兜底确保手牌可见（背包未打开时保留原生 hideOnSpawn 隐藏态）
        if (spawnedItems != null && spawnedItems.Count > 0)
        {
            try { _bmMarkBoardAsDirtyMethod?.Invoke(bm, null); } catch { }

            for (int i = 0; i < spawnedItems.Count; i++)
            {
                var itemObj = spawnedItems[i];
                if (itemObj is not ICard ic || ic.Section != EInventorySection.Hand) continue;
                var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { itemObj });
                if (!IsUnityObjectAlive(ctrl)) continue;

                EnsureCardControllerVisibleCache(ctrl);
                bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                if (!visible)
                {
                    ForceShowCardController(ctrl);
                }
            }
        }

        // 2. 补建的 SocketEffect 在非翻牌稳态下兜底执行一次幂等 CheckInitialSocketState()，
        //    确保空槽位立即激活冰火/音符 3D 特效与悬停碰撞体，已占位槽位自动退活并交由物品卡面展示 Heated/Chilled VFX
        if (spawnedSocketEffects != null && spawnedSocketEffects.Count > 0 && _seCheckInitialSocketStateMethod != null)
        {
            bool isRevealing = (_bmIsRevealingField?.GetValue(bm) is bool rf && rf)
                || (_bmIsRevealingField == null && _bmIsRevealingProp?.GetValue(bm) is bool rp && rp);
            if (!isRevealing)
            {
                for (int i = 0; i < spawnedSocketEffects.Count; i++)
                {
                    var ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { spawnedSocketEffects[i] });
                    if (IsUnityObjectAlive(ctrl) && _seCheckInitialSocketStateMethod.DeclaringType.IsInstanceOfType(ctrl))
                    {
                        try { _seCheckInitialSocketStateMethod.Invoke(ctrl, null); } catch { }
                    }
                }
            }
        }
    }

    private static HashSet<InstanceId> CollectAliveSkillProxyInstanceIds(object lookup)
    {
        var existingSkillIds = new HashSet<InstanceId>();
        if (lookup == null) return existingSkillIds;

        _lookupGetSkillProxiesMethod ??= lookup.GetType().GetMethod("GetSkillProxyRendererCollection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_lookupGetSkillProxiesMethod?.Invoke(lookup, null) is IEnumerable proxies)
        {
            foreach (var proxy in proxies)
            {
                if (!IsUnityObjectAlive(proxy)) continue;
                var c = GameInspector.GetMember(proxy, "Card");
                if (c is ICard pic)
                {
                    existingSkillIds.Add(pic.GetInstanceId());
                }
            }
        }
        return existingSkillIds;
    }

    /// <summary>
    /// JS-01：安全检查占位并将开局缺失的预设 Item 写入 Player.Hand.Container / Player.Stash.Container。
    /// 若目标槽位被过期/脏引用占据则先清理，若被其它合法在场玩家物品占据则绝不强行覆盖。
    /// </summary>
    private static void EnsurePlayerItemsInContainersSafe(IPlayer player, List<object> items, IDictionary entities)
    {
        if (player == null || items == null || items.Count == 0) return;

        for (int i = 0; i < items.Count; i++)
        {
            var itemObj = items[i];
            if (itemObj is not ICard ic || itemObj is not ISocketable socketable) continue;
            if (!ReferenceEquals(ic.Owner, player) || !ic.Section.HasValue || !ic.LeftSocketId.HasValue) continue;

            EInventorySection section = ic.Section.Value;
            SocketedContainer container = section switch
            {
                EInventorySection.Hand => player.Hand?.Container,
                EInventorySection.Stash => player.Stash?.Container,
                _ => null,
            };
            SocketedContainer oppositeContainer = section switch
            {
                EInventorySection.Hand => player.Stash?.Container,
                EInventorySection.Stash => player.Hand?.Container,
                _ => null,
            };
            if (container?.Sockets == null) continue;

            int left = (int)ic.LeftSocketId.Value;
            int width = Math.Clamp((int)ic.Size, 1, 3);
            if (left < 0 || left + width > container.Sockets.Length) continue;

            InstanceId itemId = ic.GetInstanceId();

            // 问题 7：无论目标容器是否已落位，先摘除对侧容器中的残留双占（彻底防止 Hand/Stash 双容器同时持有同一物品）
            RemoveSocketableCompletely(oppositeContainer, socketable, itemId);

            // 若目标区间已全部准确指向同一实例且容器内无区外残影槽位，则无需改动
            bool alreadyPlaced = true;
            for (int s = left; s < left + width; s++)
            {
                if (!ReferenceEquals(container.Sockets[s], socketable))
                {
                    alreadyPlaced = false;
                    break;
                }
            }
            if (alreadyPlaced)
            {
                // 清理目标区间之外可能残留的同实例/同 InstanceId 重复槽位
                ClearStraySocketableOutsideRange(container, socketable, itemId, left, width);
                continue;
            }

            // 校验目标槽位占用：仅允许清理过期脏引用；若存在合法在场的不同玩家物品则跳过，严禁覆盖破坏棋盘
            bool blockedByLiveItem = false;
            List<ISocketable> staleOccupants = null;
            for (int s = left; s < left + width; s++)
            {
                var occ = container.Sockets[s];
                if (occ == null || ReferenceEquals(occ, socketable)) continue;

                bool isLiveValidOccupant = false;
                if (occ is ICard occCard && ReferenceEquals(occCard.Owner, player)
                    && occCard.Section == section && occCard.LeftSocketId.HasValue
                    && entities != null && entities.Contains(occCard.GetInstanceId()))
                {
                    int occLeft = (int)occCard.LeftSocketId.Value;
                    int occWidth = Math.Clamp((int)occCard.Size, 1, 3);
                    if (s >= occLeft && s < occLeft + occWidth)
                    {
                        isLiveValidOccupant = true;
                    }
                }

                if (isLiveValidOccupant)
                {
                    blockedByLiveItem = true;
                    break;
                }

                staleOccupants ??= new List<ISocketable>(2);
                if (!staleOccupants.Contains(occ))
                {
                    staleOccupants.Add(occ);
                }
            }

            if (blockedByLiveItem)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[JS-01] Skipping container placement for item {ic.GetInstanceId()} at {section}:{ic.LeftSocketId} because target slot is occupied by another live item.");
                continue;
            }

            if (staleOccupants != null)
            {
                for (int r = 0; r < staleOccupants.Count; r++)
                {
                    container.Remove(staleOccupants[r]);
                }
            }

            // 若该物品此前残留在对侧或当前容器其它槽位，彻底摘除后再放置，防止跨容器双占与容器内自我克隆
            RemoveSocketableCompletely(oppositeContainer, socketable, itemId);
            RemoveSocketableCompletely(container, socketable, itemId);

            // 确保目标槽位在容器掩码中处于已解锁态（防 PlaceOnSocket 静默拒放）
            int neededMask = 0;
            for (int s = left; s < left + width; s++)
            {
                neededMask |= (1 << s);
            }
            ushort curMask = container.UnlockedSockets;
            ushort nextMask = (ushort)(curMask | neededMask);
            if (nextMask != curMask)
            {
                container.UnlockedSockets = nextMask;
            }

            container.PlaceOnSocket(socketable, ic.LeftSocketId.Value);
        }
    }

    /// <summary>JS-01：幂等同步玩家开局技能至 Data.Run.Player.Skills，避免缺失 PlayerSkillEquipped 事件导致融合/光环检测漏判。</summary>
    private static void EnsurePlayerSkillsListSynced(object playerObj, List<object> allPlayerSkills)
    {
        if (playerObj == null || allPlayerSkills == null || allPlayerSkills.Count == 0) return;
        try
        {
            if (GameInspector.GetMember(playerObj, "Skills") is not IList skillsList) return;
            var listType = skillsList.GetType();
            Type elemType = listType.IsGenericType ? listType.GetGenericArguments()[0] : null;

            var existingIds = new HashSet<InstanceId>();
            for (int i = 0; i < skillsList.Count; i++)
            {
                if (skillsList[i] is ICard existing)
                {
                    existingIds.Add(existing.GetInstanceId());
                }
            }

            for (int i = 0; i < allPlayerSkills.Count; i++)
            {
                var sk = allPlayerSkills[i];
                if (sk is not ICard sic) continue;
                if (elemType != null && !elemType.IsInstanceOfType(sk)) continue;
                if (existingIds.Add(sic.GetInstanceId()))
                {
                    skillsList.Add(sk);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsurePlayerSkillsListSynced: " + ex.Message);
        }
    }

    /// <summary>
    /// 通过 PlayerSkillPresentationManager.Initialize 批量重建玩家技能代理（已挂载 P1-44 去重与索引复位补丁），
    /// 彻底规避逐个 Add() 导致的 P1-11 技能栏克隆爆炸与 OpponentSkillPresenationManager 误触风险。
    /// </summary>
    private static bool TryRebuildPlayerSkillPresentation(List<object> allPlayerSkills, int missingSkills, bool isJs01Starting)
    {
        if (allPlayerSkills == null || allPlayerSkills.Count == 0) return false;
        try
        {
            var spm = GetStaticDataMember("PlayerSkillPresentationManager");
            if (!IsUnityObjectAlive(spm) || IsSkillBoardUpdating(spm)) return false;

            _playerSpmInitMethod ??= spm.GetType().GetMethod("Initialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_playerSpmInitMethod == null) return false;

            var ps = _playerSpmInitMethod.GetParameters();
            if (ps.Length != 1 || !ps[0].ParameterType.IsGenericType) return false;

            var elemType = ps[0].ParameterType.GetGenericArguments()[0];
            var typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elemType));
            for (int i = 0; i < allPlayerSkills.Count; i++)
            {
                if (elemType.IsInstanceOfType(allPlayerSkills[i]))
                {
                    typedList.Add(allPlayerSkills[i]);
                }
            }
            if (typedList.Count == 0) return false;

            _ = _playerSpmInitMethod.Invoke(spm, new object[] { typedList });
            if (isJs01Starting)
            {
                Interlocked.Add(ref _js01StartingSkillsRecoveredCount, Math.Max(1, missingSkills));
                BazaarLauncherPlugin.Log?.LogInfo($"[JS-01] Rebuilt {typedList.Count} starting player skill(s) via Initialize (missing={missingSkills})");
            }
            else
            {
                Interlocked.Add(ref _resumeSkillsRecoveredCount, Math.Max(1, missingSkills));
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Resume sweep rebuilt {typedList.Count} player skill(s) (missing={missingSkills})");
            }
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryRebuildPlayerSkillPresentation: " + ex.Message);
            return false;
        }
    }

    private static void ScheduleResumeIntegritySweep(params int[] delaysMs)
    {
        if (delaysMs == null || delaysMs.Length == 0) return;
        try
        {
            int seq = Interlocked.Increment(ref _resumeReconcileSeq);
            for (int i = 0; i < delaysMs.Length; i++)
            {
                int delay = delaysMs[i];
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _resumeReconcileSeq) != seq) return;
                    MainThreadDispatcher.Enqueue(() => RunResumeIntegritySweepOnMain(seq));
                }, TaskScheduler.Default);
            }
        }
        catch { }
    }

    private static void RunResumeIntegritySweepOnMain(int expectedSeq)
    {
        try
        {
            if (Volatile.Read(ref _resumeReconcileSeq) != expectedSeq) return;
            if (_dataCanWeDisplaySeqNodesProp?.GetValue(null) is bool canDisp && !canDisp) return;
            if (IsSimHandlersProcessing()) return;

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm) || IsBoardManagerBusy(bm)) return;

            // 若仍处于开局启动窗口且首帧待揭示卡尚未播完，暂缓巡检以免抢在 JS-01 前提前补建漏写容器
            if (Time.unscaledTime <= _js01StartupWindowUntil
                && _bmHasCardsToRevealMethod != null
                && _bmHasCardsToRevealMethod.Invoke(bm, null) is bool stillHasReveal && stillHasReveal)
            {
                return;
            }

            // 先由 JS-01 统一完成一次开局预生成实体（含 SocketEffect / 预设 Item / 预设 Skill）的容器对齐与差量补建；
            // 在开局启动窗口内，只要 JS-01 正在异步执行或当前局尚未通过 JS-01 全门控收口（如地毯展开/技能栏更新/SPM 未就绪等），
            // 均直接让行给 JS-01，严禁绕过 JS-01 门控抢跑导致并发重入、漏同步 SocketEffect 或误计 Resume 计数
            TryReconcileStartingEntitiesOnMain(expectedSeq: null, allowFallbackWhileCardsToReveal: false);
            if (Volatile.Read(ref _js01ReconcileInFlight) != 0) return;

            var run = GameInspector.GetDataRun();
            if (run == null) return;
            if (Time.unscaledTime <= _js01StartupWindowUntil)
            {
                string runKey = ResolveCurrentRunReconcileKey(run);
                if (string.IsNullOrEmpty(runKey) || !IsRunAlreadyReconciledForStartingEntities(runKey))
                {
                    return;
                }
            }

            var player = GameInspector.GetMember(run, "Player");
            var entities = GameInspector.GetDataEntities();
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (player == null || entities == null || lookup == null) return;

            _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_getCardControllerMethod == null) return;

            var missingPlayerItems = new List<object>();
            var allPlayerSkills = new List<object>();
            int revealedHiddenHand = 0;

            foreach (DictionaryEntry kv in entities)
            {
                var cardObj = kv.Value;
                if (cardObj is not ICard ic) continue;
                var owner = GameInspector.GetMember(cardObj, "Owner");
                if (!ReferenceEquals(owner, player)) continue;

                if (ic.Type == ECardType.Skill)
                {
                    allPlayerSkills.Add(cardObj);
                    continue;
                }

                if (ic.Type != ECardType.Item) continue;

                var ctrl = _getCardControllerMethod.Invoke(lookup, new[] { cardObj });
                if (!IsUnityObjectAlive(ctrl))
                {
                    missingPlayerItems.Add(cardObj);
                    continue;
                }

                // 修复 Resume 中因 _playerCardsOnBoard.Clear() 或 PlayRevealAnimations 跳过而卡死在 ShowCard(false) 的玩家手牌
                var secObj = GameInspector.GetMember(cardObj, "Section");
                if (secObj is EInventorySection sec && sec == EInventorySection.Hand)
                {
                    EnsureCardControllerVisibleCache(ctrl);
                    bool visible = _ufCardCtrlIsVisibleProp?.GetValue(ctrl) is bool v && v;
                    if (!visible)
                    {
                        ForceShowCardController(ctrl);
                        revealedHiddenHand++;
                    }
                }
            }

            if (revealedHiddenHand > 0)
            {
                Interlocked.Add(ref _resumeCardsRecoveredCount, revealedHiddenHand);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Resume sweep revealed {revealedHiddenHand} hidden player hand item(s)");
            }

            if (missingPlayerItems.Count > 0)
            {
                if (player is IPlayer iPlayer)
                {
                    EnsurePlayerItemsInContainersSafe(iPlayer, missingPlayerItems, entities);
                }
                Interlocked.Add(ref _resumeCardsRecoveredCount, missingPlayerItems.Count);
                BazaarLauncherPlugin.Log?.LogInfo($"[UserFix] Resume sweep respawning {missingPlayerItems.Count} missing player item controller(s)");
                TryRespawnMissingCards(bm, missingPlayerItems, rebuildSkills: false);
            }

            // 核验全部玩家技能在 PlayerSkillPresentationManager 中均有对应代理渲染器，缺失则批量 Initialize 重建
            if (allPlayerSkills.Count > 0)
            {
                var existingSkillIds = CollectAliveSkillProxyInstanceIds(lookup);
                int missingSkills = 0;
                foreach (var sk in allPlayerSkills)
                {
                    if (sk is ICard sic && !existingSkillIds.Contains(sic.GetInstanceId()))
                        missingSkills++;
                }

                if (missingSkills > 0)
                {
                    EnsurePlayerSkillsListSynced(player, allPlayerSkills);
                    TryRebuildPlayerSkillPresentation(allPlayerSkills, missingSkills, isJs01Starting: false);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RunResumeIntegritySweepOnMain: " + ex.Message);
        }
    }

    private static void TryRespawnMissingCards(object bm, List<object> cards, bool rebuildSkills)
    {
        _ = TryRespawnMissingCardsTask(bm, cards, rebuildSkills);
    }

    private static Task TryRespawnMissingCardsTask(object bm, List<object> cards, bool rebuildSkills)
    {
        if (bm == null || cards == null || cards.Count == 0 || _bmSpawnCardsMethod == null) return null;
        try
        {
            var ps = _bmSpawnCardsMethod.GetParameters();
            if (ps.Length != 6 || !ps[0].ParameterType.IsGenericType) return null;
            var elemType = ps[0].ParameterType.GetGenericArguments()[0];
            var typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elemType));
            for (int i = 0; i < cards.Count; i++)
            {
                if (elemType.IsInstanceOfType(cards[i]))
                    typedList.Add(cards[i]);
            }
            if (typedList.Count == 0) return null;

            return _bmSpawnCardsMethod.Invoke(bm, new object[] { typedList, false, false, true, true, rebuildSkills }) as Task;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryRespawnMissingCardsTask: " + ex.Message);
            return null;
        }
    }

    private static void EnsureCardControllerVisibleCache(object ctrl)
    {
        if (ctrl == null) return;
        var t = ctrl.GetType();
        if (_ufCardCtrlIsVisibleProp == null || !_ufCardCtrlIsVisibleProp.DeclaringType.IsInstanceOfType(ctrl))
            _ufCardCtrlIsVisibleProp = t.GetProperty("IsCardVisible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_ufCardCtrlShowCardMethod == null || !_ufCardCtrlShowCardMethod.DeclaringType.IsInstanceOfType(ctrl))
            _ufCardCtrlShowCardMethod = t.GetMethod("ShowCard", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
        // CardController.Animator 为 public Animator 字段（CardController.cs:61），优先按继承链查找字段并保留属性兜底
        if (_ufCardCtrlAnimatorField == null || !_ufCardCtrlAnimatorField.DeclaringType.IsInstanceOfType(ctrl))
            _ufCardCtrlAnimatorField = FindFieldInHierarchy(t, "Animator");
        if (_ufCardCtrlAnimatorField == null && (_ufCardCtrlAnimatorProp == null || !_ufCardCtrlAnimatorProp.DeclaringType.IsInstanceOfType(ctrl)))
            _ufCardCtrlAnimatorProp = t.GetProperty("Animator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
    }

    private static void ForceShowCardController(object ctrl)
    {
        if (ctrl == null) return;
        try
        {
            _ufCardCtrlShowCardMethod?.Invoke(ctrl, new object[] { true });
            if (ctrl is Component ctrlComp && !ctrlComp.gameObject.activeInHierarchy)
            {
                return;
            }
            var anim = _ufCardCtrlAnimatorField != null
                ? _ufCardCtrlAnimatorField.GetValue(ctrl)
                : _ufCardCtrlAnimatorProp?.GetValue(ctrl);
            if (IsUnityObjectAlive(anim) && (anim is not Behaviour animBeh || animBeh.isActiveAndEnabled))
            {
                if (_ufAnimCardFaceUpParamField == null)
                {
                    var defType = AccessTools.TypeByName("TheBazaar.AnimationParameterDefinitions") ?? GameInspector.FindTypeSafe("AnimationParameterDefinitions");
                    _ufAnimCardFaceUpParamField = defType?.GetField("CardFaceUpParam", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }
                var paramVal = _ufAnimCardFaceUpParamField?.GetValue(null);
                if (paramVal is int hash)
                {
                    _ufAnimatorSetBoolHashMethod ??= anim.GetType().GetMethod("SetBool", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(bool) }, null);
                    _ufAnimatorSetBoolHashMethod?.Invoke(anim, new object[] { hash, true });
                }
                else if (paramVal is string name && !string.IsNullOrEmpty(name))
                {
                    _ufAnimatorSetBoolStrMethod ??= anim.GetType().GetMethod("SetBool", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string), typeof(bool) }, null);
                    _ufAnimatorSetBoolStrMethod?.Invoke(anim, new object[] { name, true });
                }
            }
        }
        catch { }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  5. 问题 3（StartRunAppState.OnEnter 静态锁强清）& 问题 7/7+（商店融合早退清残影 + 跨区落槽去重）
    // ════════════════════════════════════════════════════════════════════════

    private static void StartRunOnEnterResetStaticLocksPrefix()
    {
        // 进入新局或重进对局时先强清官方未复位的 4 项静态拖拽/选卡锁，防止跨局残留锁死交互
        ResetVanillaStaticInteractionLocks("StartRunAppState.OnEnter");
    }

    private static void RemoveSocketableCompletely(SocketedContainer container, ISocketable socketable, InstanceId itemId)
    {
        if (container?.Sockets == null || socketable == null) return;
        container.Remove(socketable);
        ClearSocketableMatchesFromSockets(container.Sockets, socketable, itemId);
    }

    private static void ClearStraySocketableOutsideRange(SocketedContainer container, ISocketable socketable, InstanceId itemId, int keepLeft, int keepWidth)
    {
        var sockets = container?.Sockets;
        if (sockets == null || socketable == null) return;
        bool hasValidId = !EqualityComparer<InstanceId>.Default.Equals(itemId, default);
        for (int i = 0; i < sockets.Length; i++)
        {
            if (i >= keepLeft && i < keepLeft + keepWidth) continue;
            var slot = sockets[i];
            if (slot == null) continue;
            if (ReferenceEquals(slot, socketable)
                || (hasValidId && slot is ICard sc && EqualityComparer<InstanceId>.Default.Equals(sc.GetInstanceId(), itemId)))
            {
                sockets[i] = null;
            }
        }
    }

    private static bool ClearSocketableMatchesFromSockets(ISocketable[] sockets, ISocketable item, InstanceId itemId)
    {
        if (sockets == null || item == null) return false;
        bool hasValidId = !EqualityComparer<InstanceId>.Default.Equals(itemId, default);
        bool removed = false;
        for (int i = 0; i < sockets.Length; i++)
        {
            var slot = sockets[i];
            if (slot == null) continue;
            if (ReferenceEquals(slot, item)
                || (hasValidId && slot is ICard sc && EqualityComparer<InstanceId>.Default.Equals(sc.GetInstanceId(), itemId)))
            {
                sockets[i] = null;
                removed = true;
            }
        }
        return removed;
    }

    /// <summary>
    /// 问题 7 & 7+：跨区移动（Hand &lt;-&gt; Stash 或换毯）前对目标容器执行去重，
    /// 防止因既往双占导致 BuildToLinkedList / SwapItemsOnToBoard 将同一物品自我克隆成两份。
    /// </summary>
    private static void SocketOpsMoveDifferentCarpetPrefix(ISocketable item, IPlayerInventory toInventory, IPlayerInventory fromInventory)
    {
        try
        {
            if (item == null || toInventory?.Container?.Sockets == null) return;
            if (ReferenceEquals(toInventory, fromInventory)) return;

            InstanceId itemId = item is ICard ic ? ic.GetInstanceId() : default;
            if (ClearSocketableMatchesFromSockets(toInventory.Container.Sockets, item, itemId))
            {
                int cnt = Interlocked.Increment(ref _socketOpsDifferentCarpetDedupedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[UserFix] SocketOperations.MoveCardToSocketOnDifferentCarpet 目标容器去重：已摘除残留重复项 (id={itemId}, count={cnt})");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SocketOpsMoveDifferentCarpetPrefix: " + ex.Message);
        }
    }

    /// <summary>
    /// 问题 7 & 7+：跨区移动成功后核验源容器，摘除可能因同 InstanceId 不同对象引用而漏删的残影项。
    /// </summary>
    private static void SocketOpsMoveDifferentCarpetPostfix(ISocketable item, IPlayerInventory toInventory, IPlayerInventory fromInventory, (bool, List<ISocketable>) __result)
    {
        try
        {
            if (!__result.Item1 || item == null || fromInventory?.Container?.Sockets == null) return;
            if (ReferenceEquals(toInventory, fromInventory)) return;

            InstanceId itemId = item is ICard ic ? ic.GetInstanceId() : default;
            if (ClearSocketableMatchesFromSockets(fromInventory.Container.Sockets, item, itemId))
            {
                Interlocked.Increment(ref _socketOpsDifferentCarpetDedupedCount);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SocketOpsMoveDifferentCarpetPostfix: " + ex.Message);
        }
    }

    /// <summary>
    /// 问题 7+：商店二合一融合仅发 [CardFused, CardDisposed]，一旦 BoardManager.OnCardFusedHandler 命中早退分支，
    /// 源卡未进入 cardsForFuse 而在紧随其后的 ProcessCardDisposedEvents 被送入 CardsPendingRemoval 却永不触发清理。
    /// 此处检测未进入 cardsForFuse 的早退场景，延后在主线程补调 TryProcessCardsPendingRemoval 清除 3D 源卡残影并刷新目标卡。
    /// </summary>
    private static void BoardManagerOnCardFusedEarlyReturnPostfix(object __instance, GameSimEventCardFused data)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance) || data == null || string.IsNullOrEmpty(data.SelectedInstanceId))
                return;

            InstanceId selectedId = InstanceId.TryParse(data.SelectedInstanceId);
            if (EqualityComparer<InstanceId>.Default.Equals(selectedId, default))
                return;

            InstanceId fusedId = !string.IsNullOrEmpty(data.FusedInstanceId)
                ? InstanceId.TryParse(data.FusedInstanceId)
                : default;

            // 正常异步融合路径会在首个 await 前同步执行 cardsForFuse.Add(selectedCard)；若已在队列中则放行原生动画收尾
            if (IsCardInBoardCardsForFuse(__instance, selectedId))
                return;

            // 使用局级 epoch 而非单次自增，避免连续两次商店融合互相取消前一次的早退残影清理
            int epoch = Volatile.Read(ref _fusedEarlyReturnSweepSeq);
            var capturedBm = __instance;
            MainThreadDispatcher.Enqueue(() => CleanupStrandedFusedCardPendingRemovalOnMain(epoch, capturedBm, selectedId, fusedId, "NextFrame"));
            foreach (int delayMs in new[] { 120, 450 })
            {
                _ = Task.Delay(delayMs).ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _fusedEarlyReturnSweepSeq) != epoch) return;
                    MainThreadDispatcher.Enqueue(() => CleanupStrandedFusedCardPendingRemovalOnMain(epoch, capturedBm, selectedId, fusedId, $"{delayMs}ms"));
                }, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BoardManagerOnCardFusedEarlyReturnPostfix: " + ex.Message);
        }
    }

    private static bool IsCardInBoardCardsForFuse(object bm, InstanceId targetId)
    {
        if (bm == null || EqualityComparer<InstanceId>.Default.Equals(targetId, default)) return false;
        _bmCardsForFuseField ??= bm.GetType().GetField("cardsForFuse", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_bmCardsForFuseField?.GetValue(bm) is not IEnumerable list) return false;

        foreach (var entry in list)
        {
            if (entry is ICard ic && EqualityComparer<InstanceId>.Default.Equals(ic.GetInstanceId(), targetId))
            {
                return true;
            }
        }
        return false;
    }

    private static void CleanupStrandedFusedCardPendingRemovalOnMain(int expectedSeq, object bm, InstanceId selectedId, InstanceId fusedId, string reason)
    {
        try
        {
            if (Volatile.Read(ref _fusedEarlyReturnSweepSeq) != expectedSeq) return;
            if (!IsUnityObjectAlive(bm)) return;
            if (IsSimHandlersProcessing()) return;
            if (IsCardInBoardCardsForFuse(bm, selectedId)) return;

            var entities = GameInspector.GetDataEntities();
            // 若源卡仍在 Data.Entities 中（尚未进入 ProcessCardDisposedEvents），等待下一次延迟复核
            if (entities != null && entities.Contains(selectedId)) return;

            var cardRemoval = GameInspector.GetDataCardRemoval();
            if (cardRemoval == null) return;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var crType = cardRemoval.GetType();
            _cardRemovalHasPendingMethod ??= crType.GetMethod("HasCardsPendingRemoval", anyInst, null, Type.EmptyTypes, null);
            _cardRemovalGetPendingMethod ??= crType.GetMethod("GetCardsPendingRemoval", anyInst, null, Type.EmptyTypes, null);
            _cardRemovalAddCardPendingMethod ??= crType.GetMethod("AddCardPendingRemoval", anyInst);

            bool selectedInPending = false;
            if (_cardRemovalGetPendingMethod?.Invoke(cardRemoval, null) is IEnumerable pendingList)
            {
                foreach (var pendingCard in pendingList)
                {
                    if (pendingCard is ICard pic && EqualityComparer<InstanceId>.Default.Equals(pic.GetInstanceId(), selectedId))
                    {
                        selectedInPending = true;
                        break;
                    }
                }
            }

            // 若源卡已被移出 Data.Entities、不在 cardsForFuse、也未在待删队列，但 3D 控制器仍残留于查找表，则补入待删队列一并清理
            var lookup = GetStaticDataMember("CardAndSkillLookup");
            if (!selectedInPending && lookup != null && GameInspector.GetMember(lookup, "CardControllerDictionary") is IDictionary ctrlDict)
            {
                object lingeringCard = null;
                foreach (DictionaryEntry kv in ctrlDict)
                {
                    if (kv.Key is ICard kc
                        && EqualityComparer<InstanceId>.Default.Equals(kc.GetInstanceId(), selectedId)
                        && IsUnityObjectAlive(kv.Value))
                    {
                        lingeringCard = kv.Key;
                        break;
                    }
                }

                if (lingeringCard != null && _cardRemovalAddCardPendingMethod != null)
                {
                    var addPs = _cardRemovalAddCardPendingMethod.GetParameters();
                    if (addPs.Length == 1 && addPs[0].ParameterType.IsInstanceOfType(lingeringCard))
                    {
                        _cardRemovalAddCardPendingMethod.Invoke(cardRemoval, new[] { lingeringCard });
                        selectedInPending = true;
                    }
                }
            }

            if (!selectedInPending)
                return;

            var ti = GameInspector.GetDataTransitionIn();
            if (IsUnityObjectAlive(ti))
            {
                _tiTryProcessPendingRemovalMethod ??= ti.GetType().GetMethod(
                    "TryProcessCardsPendingRemoval",
                    anyInst,
                    null,
                    new[] { typeof(bool), typeof(bool) },
                    null);
                if (_tiTryProcessPendingRemovalMethod?.Invoke(ti, new object[] { false, false }) is Task task)
                {
                    _ = ObserveDeferredPendingRemovalTask(task);
                }
                int cnt = Interlocked.Increment(ref _fusedEarlyReturnCleanedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[UserFix] OnCardFusedHandler 早退残留清理：已触发 TryProcessCardsPendingRemoval (selectedId={selectedId}, reason={reason}, count={cnt})");
            }

            // 仅在确认命中早退残留时补刷融合目标卡 3D 视图（防止早退跳过 fusedItemController.UpdateCard() 导致品阶/数值不更新）
            bool animBusy = _bmIsPlayingUpgradeOrFuseAnimProp != null
                && _bmIsPlayingUpgradeOrFuseAnimProp.DeclaringType.IsInstanceOfType(bm)
                && _bmIsPlayingUpgradeOrFuseAnimProp.GetValue(bm) is bool playing && playing;
            if (!animBusy
                && !EqualityComparer<InstanceId>.Default.Equals(fusedId, default)
                && entities != null && entities.Contains(fusedId)
                && lookup != null)
            {
                var fusedCard = entities[fusedId];
                _getCardControllerMethod ??= lookup.GetType().GetMethod("GetCardController", anyInst);
                if (fusedCard != null && _getCardControllerMethod != null)
                {
                    var fusedCtrl = _getCardControllerMethod.Invoke(lookup, new[] { fusedCard });
                    if (IsUnityObjectAlive(fusedCtrl))
                    {
                        if (_itemCtrlUpdateCardMethod == null || !_itemCtrlUpdateCardMethod.DeclaringType.IsInstanceOfType(fusedCtrl))
                        {
                            _itemCtrlUpdateCardMethod = fusedCtrl.GetType().GetMethod("UpdateCard", anyInst, null, Type.EmptyTypes, null);
                        }
                        if (_itemCtrlUpdateCardMethod != null && _itemCtrlUpdateCardMethod.DeclaringType.IsInstanceOfType(fusedCtrl))
                        {
                            _itemCtrlUpdateCardMethod.Invoke(fusedCtrl, null);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CleanupStrandedFusedCardPendingRemovalOnMain: " + ex.Message);
        }
    }

    private static async Task ObserveDeferredPendingRemovalTask(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ObserveDeferredPendingRemovalTask: " + ex.Message);
        }
    }
}
