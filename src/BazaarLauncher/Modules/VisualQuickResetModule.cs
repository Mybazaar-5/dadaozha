using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using DG.Tweening;
using HarmonyLib;
using Networking;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.Utilities;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

namespace BazaarLauncher.Modules;

/// <summary>
/// 零 Unity 运行时依赖的「画面无感极速重置」策略纯内核：
/// 负责热键名归一化、危险状态枚举判定、防抖冷却与长按判定，便于纯 .NET 单测与双端复用。
/// </summary>
public static class VisualQuickResetPolicy
{
    public const float CooldownSeconds = 1.2f;
    public const float LongPressThresholdSeconds = 1.1f;

    public static string NormalizeHotkey(string raw)
    {
        string trimmed = (raw ?? "F5").Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "F5", StringComparison.OrdinalIgnoreCase))
            return "F5";
        if (string.Equals(trimmed, "F7", StringComparison.OrdinalIgnoreCase))
            return "F7";
        if (string.Equals(trimmed, "F9", StringComparison.OrdinalIgnoreCase))
            return "F9";
        if (string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Disabled", StringComparison.OrdinalIgnoreCase))
            return "None";
        return "F5";
    }

    /// <summary>
    /// 判断 AppState 类名或 ERunState 名称是否属于严禁触发视觉重置的战斗/回放/切场/结算危险态。
    /// </summary>
    public static bool IsBlockedAppOrRunStateName(string stateName, out string reasonZh)
    {
        if (string.IsNullOrWhiteSpace(stateName))
        {
            reasonZh = string.Empty;
            return false;
        }

        if (stateName.IndexOf("Replay", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            reasonZh = "回放中暂不可刷新画面";
            return true;
        }
        if (stateName.IndexOf("Combat", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            reasonZh = "战斗中暂不可刷新画面";
            return true;
        }
        if (stateName.IndexOf("StartRun", StringComparison.OrdinalIgnoreCase) >= 0
            || stateName.IndexOf("Spectate", StringComparison.OrdinalIgnoreCase) >= 0
            || stateName.IndexOf("Loading", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            reasonZh = "对局加载中，请稍候";
            return true;
        }
        if (stateName.IndexOf("EndRun", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            reasonZh = "对局结算中暂不可刷新画面";
            return true;
        }

        reasonZh = string.Empty;
        return false;
    }

    public static bool IsInCooldown(float nowUnscaled, float lastCompletedUnscaled)
    {
        return lastCompletedUnscaled > 0f && (nowUnscaled - lastCompletedUnscaled) < CooldownSeconds;
    }
}

/// <summary>
/// PC 端「无感极速视觉重置（L1）」与「深度无缝重进兜底（L2）」模块：
///   - L1（目标 150~400ms，零黑屏、零断连、零丢卡/不跳小时/不耗刷新次数）：
///     1. 严格安全守卫（拦截战斗/回放/切场/结算/拖拽/动画/在途消息，防抖 + 不可重入锁）；
///     2. 清理 Tooltip、拖拽/悬停态、DOTween、动画队列与 EncounterChoicesToStash；
///     3. 拆除全部活跃 CardController（RewardController 同步脱离直接 Destroy 防 10s 退场竞态）并清扫孤儿子树；
///     4. 精准销毁 AssetLoader.assetPool 中 InRun 作用域的脏池实例，同时完整保留 _assetCache 热模板（0 磁盘 IO）；
///     5. 基于权威 Data.Entities 重建 Hand/Stash/SocketEffects 容器并调用 BoardManager.SpawnCards(..., rebuildSkillPresentationsFromSnapshot: true) 原位实例化全新纯净视图；
///     6. 触发 PlayMovementAnimations、对 Reward/商店技能执行无过场即时现身、调 ReconcilePresentationAfterStateSyncAsync(forceEncounterRefresh: true) 与融合/按钮/背包可见性收尾。
///   - L2（长按侧边按钮 >= 1.1s 或 F8 面板二级按钮）：
///     用于极端原生 3D 底座/场景死锁场景，参考官方 StartTournamentSpectateAsync 跳过主大厅经 GameplayLoading 直接重新拉起 StartRunAppState 续局。
/// </summary>
internal sealed class VisualQuickResetModule : BuiltInModuleBase
{
    internal static VisualQuickResetModule Instance { get; private set; }

    private VisualQuickResetRunner _runner;
    private bool _isResetting;
    private bool _isDeepReentering;
    private float _lastCompletedUnscaled = -999f;
    private int _l1SuccessCount;
    private int _l2TriggerCount;

    // ── 缓存反射句柄（均已对照 docs/recon 原版源码核实精确签名） ──
    private static bool _reflectionInitialized;
    private static FieldInfo _alAssetPoolField;
    private static FieldInfo _bmOpponentBoardAnchorField;
    private static FieldInfo _bmEnchantManagerField;
    private static FieldInfo _bmEncounterChoicesToStashField;
    private static FieldInfo _bmIsRevealingField;
    private static FieldInfo _bmCardsBeingDealtField;
    private static FieldInfo _bmCardsBeingSpawnedField;
    private static FieldInfo _bmIsLoadingCollectiblesField;
    private static FieldInfo _bmIsUnrollingField;
    private static FieldInfo _bmBoardTransitionField;
    private static PropertyInfo _boardTransitionIsTransitioningProp;
    private static MethodInfo _bmRemoveCardFromAnimQueuesMethod;
    private static MethodInfo _bmCleanUpOppSocketsMethod;
    private static MethodInfo _bmPlayMovementAnimsMethod;
    private static MethodInfo _bmRefreshFusionMethod;
    private static MethodInfo _bmRevealBoardButtonsMethod;
    private static PropertyInfo _enchantMgrIsEnchantingProp;
    private static MethodInfo _itemInitiateDestroyMethod;
    private static MethodInfo _cardAudioResetMethod;
    private static MethodInfo _eventsOnBoardChangedTriggerMethod;
    private static FieldInfo _eventsOnBoardChangedField;
    private static MethodInfo _ccIsLockedSetter;
    private static MethodInfo _ccIsHoveringSetter;
    private static MethodInfo _ccIsAnyCardDraggingSetter;
    private static MethodInfo _ccDraggedCardSetter;
    private static FieldInfo _rcWasPurchasedField;
    private static FieldInfo _giSharedVariablesField;
    private static MethodInfo _giGoBackToMainMenuMethod;
    private static MethodInfo _nmGetProcessorMethod;
    private static MethodInfo _appStateInitializeMethod;
    private static MethodInfo _appStateTryPushStartRunMethod;

    internal bool IsBusy => _isResetting || _isDeepReentering;
    internal int L1SuccessCount => _l1SuccessCount;
    internal int L2TriggerCount => _l2TriggerCount;

    public VisualQuickResetModule()
        : base(
            "bazaar.qol.visual_quick_reset",
            "画面无感极速重置（一键刷新兜底）",
            "QoL",
            "提供局内 F5 热键与侧边一键刷新入口：L1 保留热缓存清空脏对象池并原位重建纯净视图（无黑屏/无断连/零副作用），长按支持 L2 跳过大厅无缝重进。",
            defaultEnabled: true,
            supportsHotReload: true)
    {
    }

    protected override void OnEnableWithPatcher(SafeHarmonyPatcher patcher)
    {
        Instance = this;
        EnsureReflectionCached();
        EnsureRunnerInstalled();
    }

    protected override void OnDisableCore()
    {
        if (Instance == this) Instance = null;
        if (_runner != null)
        {
            var go = _runner.gameObject;
            _runner = null;
            if (go != null) UnityEngine.Object.Destroy(go);
        }
        _isResetting = false;
        _isDeepReentering = false;
    }

    private void EnsureRunnerInstalled()
    {
        if (_runner != null) return;
        var go = new GameObject("BazaarVisualQuickResetRunner");
        UnityEngine.Object.DontDestroyOnLoad(go);
        _runner = go.AddComponent<VisualQuickResetRunner>();
        _runner.Bind(this);
    }

    internal static string GetConfiguredHotkey()
    {
        return VisualQuickResetPolicy.NormalizeHotkey(BazaarLauncherPlugin.VisualQuickResetHotkey?.Value);
    }

    internal static void SetConfiguredHotkey(string raw)
    {
        string normalized = VisualQuickResetPolicy.NormalizeHotkey(raw);
        if (BazaarLauncherPlugin.VisualQuickResetHotkey != null)
        {
            BazaarLauncherPlugin.VisualQuickResetHotkey.Value = normalized;
            try { BazaarLauncherPlugin.VisualQuickResetHotkey.ConfigFile?.Save(); } catch { }
        }
    }

    internal static bool IsSideButtonEnabled()
    {
        return BazaarLauncherPlugin.VisualQuickResetShowSideButton?.Value ?? true;
    }

    internal static void SetSideButtonEnabled(bool enabled)
    {
        if (BazaarLauncherPlugin.VisualQuickResetShowSideButton != null)
        {
            BazaarLauncherPlugin.VisualQuickResetShowSideButton.Value = enabled;
            try { BazaarLauncherPlugin.VisualQuickResetShowSideButton.ConfigFile?.Save(); } catch { }
        }
        CustomGameplayUI.Instance?.MarkHudDirty();
    }

    private static void EnsureReflectionCached()
    {
        if (_reflectionInitialized) return;
        _reflectionInitialized = true;

        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        try
        {
            _alAssetPoolField = typeof(AssetLoader).GetField("assetPool", anyInst);

            var bmType = typeof(BoardManager);
            _bmOpponentBoardAnchorField = bmType.GetField("opponentBoardAnchor", anyInst);
            _bmEnchantManagerField = bmType.GetField("_enchantManager", anyInst);
            _bmEncounterChoicesToStashField = bmType.GetField("EncounterChoicesToStash", anyInst);
            _bmIsRevealingField = bmType.GetField("_isRevealing", anyInst);
            _bmCardsBeingDealtField = bmType.GetField("_cardsBeingDealt", anyInst);
            _bmCardsBeingSpawnedField = bmType.GetField("_cardsBeingSpawned", anyInst);
            _bmIsLoadingCollectiblesField = bmType.GetField("_isLoadingCollectibles", anyInst);
            _bmIsUnrollingField = bmType.GetField("_isUnrolling", anyInst);
            _bmBoardTransitionField = bmType.GetField("_boardTransition", anyInst);
            _boardTransitionIsTransitioningProp = _bmBoardTransitionField?.FieldType.GetProperty("IsTransitioning", anyInst);
            _bmRemoveCardFromAnimQueuesMethod = AccessTools.Method(bmType, "RemoveCardFromAnimationQueues", new[] { typeof(CardController) });
            _bmCleanUpOppSocketsMethod = AccessTools.Method(bmType, "CleanUpOpponentBoardAnchorSockets", Type.EmptyTypes);
            _bmPlayMovementAnimsMethod = AccessTools.Method(bmType, "PlayMovementAnimations", Type.EmptyTypes);
            _bmRefreshFusionMethod = AccessTools.Method(bmType, "RefreshFusion", Type.EmptyTypes);
            _bmRevealBoardButtonsMethod = AccessTools.Method(bmType, "RevealBoardButtons", Type.EmptyTypes);
            _enchantMgrIsEnchantingProp = _bmEnchantManagerField?.FieldType.GetProperty("IsEnchanting", anyInst);

            _itemInitiateDestroyMethod = AccessTools.Method(typeof(ItemController), "InitiateDestroy", new[] { typeof(bool) });

            var eventsType = GameInspector.FindTypeSafe("TheBazaar.Events");
            _eventsOnBoardChangedField = eventsType?.GetField("OnBoardChanged", anyStatic);
            _eventsOnBoardChangedTriggerMethod = _eventsOnBoardChangedField?.FieldType.GetMethod("Trigger", anyInst, null, Type.EmptyTypes, null);

            var cardAudioType = GameInspector.FindTypeSafe("CardAudioHandler")
                ?? GameInspector.FindTypeSafe("TheBazaar.CardAudioHandler");
            _cardAudioResetMethod = cardAudioType != null
                ? AccessTools.Method(cardAudioType, "ResetCardAudios", Type.EmptyTypes)
                : null;

            var ccType = typeof(CardController);
            _ccIsLockedSetter = ccType.GetProperty(nameof(CardController.IsLockedToSocket), anyInst)?.GetSetMethod(nonPublic: true);
            _ccIsHoveringSetter = ccType.GetProperty(nameof(CardController.IsHovering), anyInst)?.GetSetMethod(nonPublic: true);
            _ccIsAnyCardDraggingSetter = ccType.GetProperty(nameof(CardController.IsAnyCardDragging), anyStatic)?.GetSetMethod(nonPublic: true);
            _ccDraggedCardSetter = ccType.GetProperty(nameof(CardController.DraggedCard), anyStatic)?.GetSetMethod(nonPublic: true);

            _rcWasPurchasedField = typeof(RewardController).GetField("_wasPurchased", anyInst);

            _giSharedVariablesField = typeof(GameInstance).GetField("_sharedVariablesSo", anyInst);
            _giGoBackToMainMenuMethod = AccessTools.Method(typeof(GameInstance), "GoBackToMainMenu", Type.EmptyTypes);
            _nmGetProcessorMethod = AccessTools.Method(typeof(NetworkManager), "GetProcessor", Type.EmptyTypes);

            var netProcessorType = GameInspector.FindTypeSafe("TheBazaar.NetMessageProcessor");
            if (netProcessorType != null)
            {
                _appStateInitializeMethod = typeof(AppState).GetMethod(
                    "Initialize",
                    anyStatic,
                    null,
                    new[] { typeof(SharedVariablesSO), netProcessorType },
                    null);
            }

            var startRunType = GameInspector.FindTypeSafe("TheBazaar.StartRunAppState");
            var tryPushOpen = typeof(AppState).GetMethod("TryPushState", anyStatic);
            if (startRunType != null && tryPushOpen != null && tryPushOpen.IsGenericMethodDefinition)
            {
                _appStateTryPushStartRunMethod = tryPushOpen.MakeGenericMethod(startRunType);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset] 反射初始化异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 评估当前是否处于可安全执行 L1 无感视觉重置的稳态。
    /// </summary>
    internal bool CanRunL1Now(out string blockReasonZh)
    {
        if (_isDeepReentering)
        {
            blockReasonZh = "正在无缝重进当前对局，请稍候";
            return false;
        }
        if (_isResetting)
        {
            blockReasonZh = "正在刷新画面，请勿重复点击";
            return false;
        }
        if (VisualQuickResetPolicy.IsInCooldown(Time.unscaledTime, _lastCompletedUnscaled))
        {
            blockReasonZh = "刚刚已刷新过画面，请 1 秒后再试";
            return false;
        }

        string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
        if (!GameInspector.IsActiveInRunState(activeScene, GameInspector.GetAppStateName()))
        {
            blockReasonZh = "仅在对局内可用";
            return false;
        }

        var bm = Singleton<BoardManager>.Instance;
        if (bm == null || !bm.IsInitialized)
        {
            blockReasonZh = "棋盘尚未就绪，请稍候";
            return false;
        }

        if (Data.Run == null || Data.Run.Player == null || Data.Entities == null || Data.CardAndSkillLookup == null)
        {
            blockReasonZh = "对局数据尚未就绪，请稍候";
            return false;
        }

        var appState = AppState.CurrentState;
        if (appState == null)
        {
            blockReasonZh = "当前游戏状态未就绪";
            return false;
        }

        if (appState.IsCombatState() || appState is ReplayState)
        {
            blockReasonZh = appState is ReplayState ? "回放中暂不可刷新画面" : "战斗中暂不可刷新画面";
            return false;
        }
        if (appState.IsEndOfRunState())
        {
            blockReasonZh = "对局结算中暂不可刷新画面";
            return false;
        }
        if (VisualQuickResetPolicy.IsBlockedAppOrRunStateName(appState.GetType().Name, out blockReasonZh))
        {
            return false;
        }

        try
        {
            string runStateName = Data.CurrentState != null ? Data.CurrentState.StateName.ToString() : string.Empty;
            if (VisualQuickResetPolicy.IsBlockedAppOrRunStateName(runStateName, out blockReasonZh))
            {
                return false;
            }
        }
        catch { }

        if (CardController.IsAnyCardDragging)
        {
            blockReasonZh = "请松开拖拽中的卡牌后再刷新";
            return false;
        }
        if (bm.IsRecapViewOpen)
        {
            blockReasonZh = "请先关闭战后统计面板后再刷新";
            return false;
        }
        if (bm.DialogOpen)
        {
            blockReasonZh = "请先关闭当前弹窗后再刷新";
            return false;
        }
        if (bm.IsPlayingUpgradeOrFuseAnimation || bm.IsProcessingUpgradeOrFuseOrEnchant)
        {
            blockReasonZh = "升级/融合/附魔演出进行中，请稍候";
            return false;
        }
        if (bm.StorageMoving || bm.IsBoardFlipped)
        {
            blockReasonZh = "背包正在切换动画中，请稍候";
            return false;
        }
        if (bm.IsUpdatingBoard || bm.IsUpdatingSkillBoard || bm.isUpdatingPresentation || bm.IsBoardStatePresentationLoading
            || ReadBoolField(_bmIsRevealingField, bm)
            || ReadBoolField(_bmCardsBeingDealtField, bm)
            || ReadBoolField(_bmCardsBeingSpawnedField, bm)
            || ReadBoolField(_bmIsLoadingCollectiblesField, bm)
            || ReadBoolField(_bmIsUnrollingField, bm))
        {
            blockReasonZh = "棋盘动画正在进行中，请稍候 1 秒";
            return false;
        }

        try
        {
            var boardTransition = _bmBoardTransitionField?.GetValue(bm);
            if (boardTransition != null && _boardTransitionIsTransitioningProp?.GetValue(boardTransition) is bool transitioning && transitioning)
            {
                blockReasonZh = "棋盘切换过渡中，请稍候 1 秒";
                return false;
            }
        }
        catch { }

        try
        {
            var enchantMgr = _bmEnchantManagerField?.GetValue(bm);
            if (enchantMgr != null && _enchantMgrIsEnchantingProp?.GetValue(enchantMgr) is bool enchanting && enchanting)
            {
                blockReasonZh = "附魔演出进行中，请稍候";
                return false;
            }
        }
        catch { }

        if (AppState.IsWaitingForServerResponse
            || AppState.SimHandlersProcessing
            || CompatAuditPatch.IsSerializedNetMessageQueueBusy
            || (Data.TransitionIn != null && Data.TransitionIn.IsProcessing)
            || (Data.TransitionOut != null && Data.TransitionOut.IsProcessing))
        {
            blockReasonZh = "正在同步服务端状态，请稍候 1 秒";
            return false;
        }

        blockReasonZh = string.Empty;
        return true;
    }

    /// <summary>
    /// 评估当前是否可安全执行 L2 深度无缝重进（比 L1 稍宽，允许在界面轻度卡死时解围，但仍严格拦截战斗与回放）。
    /// </summary>
    internal bool CanRunL2Now(out string blockReasonZh)
    {
        if (_isDeepReentering)
        {
            blockReasonZh = "正在无缝重进当前对局，请稍候";
            return false;
        }
        if (_isResetting)
        {
            blockReasonZh = "正在执行无感刷新，请稍候";
            return false;
        }
        string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
        if (!GameInspector.IsActiveInRunState(activeScene, GameInspector.GetAppStateName()))
        {
            blockReasonZh = "仅在对局内可用";
            return false;
        }
        var appState = AppState.CurrentState;
        if (appState != null && (appState.IsCombatState() || appState is ReplayState || appState.IsEndOfRunState()))
        {
            blockReasonZh = "战斗/回放/结算期间不可重进对局";
            return false;
        }
        if (appState != null && VisualQuickResetPolicy.IsBlockedAppOrRunStateName(appState.GetType().Name, out blockReasonZh))
        {
            return false;
        }
        blockReasonZh = string.Empty;
        return true;
    }

    internal void TriggerL1QuickReset(string triggerSource = "ui")
    {
        BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
        {
            if (!CanRunL1Now(out string reason))
            {
                ShowFeedbackToast(reason, isError: true, seconds: 2.2f);
                return;
            }
            _ = ExecuteL1QuickResetAsync(triggerSource);
        });
    }

    internal void TriggerL2DeepReenter(string triggerSource = "ui_longpress")
    {
        BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
        {
            if (!CanRunL2Now(out string reason))
            {
                ShowFeedbackToast(reason, isError: true, seconds: 2.4f);
                return;
            }
            _ = ExecuteL2DeepReenterAsync(triggerSource);
        });
    }

    private async Task ExecuteL1QuickResetAsync(string triggerSource)
    {
        if (_isResetting || _isDeepReentering) return;
        _isResetting = true;
        var sw = Stopwatch.StartNew();
        int tornDownCount = 0;
        int orphanDestroyedCount = 0;
        int purgedPoolCount = 0;
        int rebuiltEntityCount = 0;

        try
        {
            var bm = Singleton<BoardManager>.Instance;
            if (bm == null || !bm.IsInitialized || Data.Run?.Player == null || Data.Entities == null || Data.CardAndSkillLookup == null)
            {
                ShowFeedbackToast("棋盘状态已变化，已取消刷新", isError: true, seconds: 2.0f);
                return;
            }

            bool wasStorageOpen = Data.IsStorageOpen;

            // ── Step 1：清瞬态交互（Tooltip / 拖拽 / 悬停 / Stash 队列 / 当前遭遇立绘）──
            try
            {
                Data.TooltipParentComponent?.HideCardTooltipController();
                Data.TooltipParentComponent?.HideAuxiliaryTooltipController();
            }
            catch { }

            try
            {
                _ccIsAnyCardDraggingSetter?.Invoke(null, new object[] { false });
                _ccDraggedCardSetter?.Invoke(null, new object[] { null });
            }
            catch { }

            ClearEncounterChoicesToStashList(bm);

            try
            {
                Data.CardRemoval?.GetCardsPendingRemoval()?.Clear();
            }
            catch { }

            try
            {
                Data.SetKeepPortraitActive(false);
                bm.ClearPortrait();
                Data.ClearCurrentEncounterController();
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset] ClearPortrait 异常（继续清理）: " + ex.Message);
            }

            // ── Step 2：拆除全部活跃 CardController + 清扫孤儿子树（含 BoardManager.transform 游离遭遇）──
            tornDownCount = TeardownAllActiveControllers(bm);
            try { _bmCleanUpOppSocketsMethod?.Invoke(bm, null); } catch { }
            orphanDestroyedCount = SweepOrphanControllersUnderOpponentAnchor(bm)
                + SweepOrphanEncountersUnderBoardManagerRoot(bm);

            // ── Step 3：精准销毁 AssetLoader.assetPool 中 InRun 脏池对象（保留 _assetCache 热模板！）──
            purgedPoolCount = PurgeInRunObjectPoolPreservingAssetCache();

            // 放出一帧让 Unity 清理 Destroy 队列与父级挂载，避免同帧父子节点残留
            await Task.Yield();

            // 再次确认仍在局内且棋盘未被销毁
            bm = Singleton<BoardManager>.Instance;
            if (bm == null || !bm.IsInitialized || Data.Run?.Player == null || Data.Entities == null)
            {
                return;
            }

            // ── Step 4：按权威 Data.Entities 重建 Hand/Stash/SocketEffects 容器并原位生成纯净视图 ──
            RebuildInventorySection(EInventorySection.Hand);
            RebuildInventorySection(EInventorySection.Stash);
            RebuildSocketEffectsContainer();

            Guid? currentEncounterId = Data.CurrentEncounterId;
            var allEntities = Data.Entities.Values.Where(x => x != null).ToList();
            rebuiltEntityCount = allEntities.Count;

            var cardsToDeal = allEntities
                .Where(x => x.Owner == null && x.TemplateId != currentEncounterId)
                .ToList();
            var cardsToSpawn = allEntities
                .Where(x => x.Owner != null)
                .ToList();

            if (cardsToDeal.Count > 0)
            {
                await bm.SpawnCards(
                    cardsToDeal,
                    repositionExistingCards: false,
                    playRevealAnimation: false,
                    activateAtSpawn: true,
                    allowSpawnWhileDisconnected: true,
                    rebuildSkillPresentationsFromSnapshot: false);
            }

            if (cardsToSpawn.Count > 0)
            {
                await bm.SpawnCards(
                    cardsToSpawn,
                    repositionExistingCards: false,
                    playRevealAnimation: false,
                    activateAtSpawn: true,
                    allowSpawnWhileDisconnected: true,
                    rebuildSkillPresentationsFromSnapshot: true);
            }
            else
            {
                var emptySkills = new List<Card>();
                if (Data.OpponentSkillPresenationManager != null)
                {
                    await Data.OpponentSkillPresenationManager.Initialize(emptySkills);
                }
                if (Data.PlayerSkillPresentationManager != null)
                {
                    await Data.PlayerSkillPresentationManager.Initialize(emptySkills);
                }
            }

            // 清理任何与 Data.Entities 不一致的陈旧可见卡
            try
            {
                if (Data.MarkStaleVisibleCardsForRemoval() && Data.TransitionIn != null)
                {
                    await Data.TransitionIn.TryProcessCardsPendingRemoval(wasSold: false, playRemovalVFX: false);
                }
            }
            catch { }

            // ── Step 5：立即推进归位动画、对 Reward/商店技能无过场现身，并调官方 Reconcile ──
            try
            {
                if (_bmPlayMovementAnimsMethod?.Invoke(bm, null) is Task moveTask)
                {
                    await moveTask;
                }
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset] PlayMovementAnimations 异常: " + ex.Message);
            }

            try
            {
                if (bm.HasCardsToReveal())
                {
                    bm.RequestSkipNextReveal();
                    await bm.PlayRevealAnimations();
                }
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset] PlayRevealAnimations 异常: " + ex.Message);
            }

            try
            {
                await bm.ReconcilePresentationAfterStateSyncAsync(forceEncounterRefresh: true);
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset] ReconcilePresentationAfterStateSyncAsync 异常: " + ex.Message);
            }

            // 核验 Hand / Stash / Opponent 可见性与开背包状态一致
            ApplySectionVisibility(wasStorageOpen);

            try { bm.ResetSocketPositions(); } catch { }
            try { _bmRefreshFusionMethod?.Invoke(bm, null); } catch { }
            try { _bmRevealBoardButtonsMethod?.Invoke(bm, null); } catch { }
            TriggerBoardChangedEventSafe();

            sw.Stop();
            _l1SuccessCount++;
            _lastCompletedUnscaled = Time.unscaledTime;

            string msg = $"界面已无感刷新（{sw.ElapsedMilliseconds}ms · 重建 {rebuiltEntityCount} 视图 / 清池 {purgedPoolCount} 项）";
            BazaarLauncherPlugin.Log?.LogInfo(
                $"[VisualQuickReset][L1] 成功 source={triggerSource} ms={sw.ElapsedMilliseconds} tornDown={tornDownCount} orphans={orphanDestroyedCount} purgedPool={purgedPoolCount} rebuilt={rebuiltEntityCount} storageOpen={wasStorageOpen}");
            ShowFeedbackToast(msg, isError: false, seconds: 2.6f);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _lastCompletedUnscaled = Time.unscaledTime;
            BazaarLauncherPlugin.Log?.LogError($"[VisualQuickReset][L1] 异常({sw.ElapsedMilliseconds}ms): {ex}");
            ShowFeedbackToast("快速刷新遇到异常，可长按按钮触发深度重进", isError: true, seconds: 3.4f);
        }
        finally
        {
            _isResetting = false;
            CustomGameplayUI.Instance?.MarkHudDirty();
        }
    }

    private async Task ExecuteL2DeepReenterAsync(string triggerSource)
    {
        if (_isDeepReentering || _isResetting) return;
        _isDeepReentering = true;
        _l2TriggerCount++;

        try
        {
            ShowFeedbackToast("正在无缝重进当前对局（不丢失进度）...", isError: false, seconds: 3.5f);
            BazaarLauncherPlugin.Log?.LogInfo($"[VisualQuickReset][L2] 开始深度无缝重进 source={triggerSource}");

            Time.timeScale = 1f;
            try
            {
                Data.TooltipParentComponent?.HideCardTooltipController();
                Data.TooltipParentComponent?.HideAuxiliaryTooltipController();
            }
            catch { }

            try
            {
                CompatAuditPatch.ClearUpperAreaRootFixCaches();
            }
            catch { }

            // 1. 预先核验直连续局条件；若反射能力缺失则直接走官方 ReturnToMainMenu，避免拆到一半失联
            var sharedVars = GameInstance.Instance != null
                ? _giSharedVariablesField?.GetValue(GameInstance.Instance) as SharedVariablesSO
                : null;
            bool canDirectReenter = sharedVars != null
                && _nmGetProcessorMethod != null
                && _appStateInitializeMethod != null
                && _appStateTryPushStartRunMethod != null;

            if (!canDirectReenter)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset][L2] 直连续局条件不足，回退至官方 ReturnToMainMenu");
                var fallbackRunMgr = Services.Get<RunManager>();
                if (fallbackRunMgr != null)
                {
                    fallbackRunMgr.ReturnToMainMenu();
                }
                else
                {
                    _giGoBackToMainMenuMethod?.Invoke(GameInstance.Instance, null);
                }
                return;
            }

            // 2. 对齐 RunManager.MoveToScene / GameInstance.StartTournamentSpectateAsync：解除暂停、清 BoardBuilder 与音频、断旧会话
            try
            {
                if (Singleton<GameServiceManager>.Instance != null)
                {
                    Singleton<GameServiceManager>.Instance.PauseOrUnpauseGame(false);
                }
            }
            catch { }

            try
            {
                var runMgr = Services.Get<RunManager>();
                if (runMgr != null) runMgr.BoardBuilder = null;
            }
            catch { }

            try
            {
                var cardAudio = Services.Get<SoundManager>()?.CardAudioHandler;
                if (cardAudio != null)
                {
                    var resetMethod = _cardAudioResetMethod ?? AccessTools.Method(cardAudio.GetType(), "ResetCardAudios", Type.EmptyTypes);
                    resetMethod?.Invoke(cardAudio, null);
                }
            }
            catch { }

            var netMgr = NetworkManager.GetInstance();
            if (netMgr != null)
            {
                try { await netMgr.DeleteSessionAsync(); } catch { }
            }

            try { AppState.Reset(); } catch { }
            try { GameInstance.Instance?.DisposeConnection(); } catch { }

            // 3. 先切入 GameplayLoading 卸载 GameScene，再释放 InRun 资产作用域并重取新连接实例（防止卸载前闪缺材质及持有已 Dispose 的 NetworkManager）
            await SceneLoader.LoadScene(SceneID.GameplayLoading, shouldUnloadCurrentScene: true, showLoadingScene: false);

            try
            {
                Services.Get<AssetLoader>()?.ReleaseScope(AssetScope.InRun);
            }
            catch { }

            var freshNetMgr = NetworkManager.GetInstance();
            object processor = freshNetMgr != null
                ? _nmGetProcessorMethod.Invoke(freshNetMgr, null)
                : null;
            if (processor == null)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset][L2] 卸载后未获取到新 NetMessageProcessor，回退主菜单");
                _giGoBackToMainMenuMethod?.Invoke(GameInstance.Instance, null);
                return;
            }

            _appStateInitializeMethod.Invoke(null, new[] { (object)sharedVars, processor });
            if (_appStateTryPushStartRunMethod.Invoke(null, null) is Task pushTask)
            {
                await pushTask;
            }
            BazaarLauncherPlugin.Log?.LogInfo("[VisualQuickReset][L2] 已直连拉起 StartRunAppState 续局");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogError("[VisualQuickReset][L2] 深度重进异常，回退主菜单: " + ex);
            ShowFeedbackToast("深度重进异常，正在安全返回主菜单", isError: true, seconds: 3.2f);
            try { _giGoBackToMainMenuMethod?.Invoke(GameInstance.Instance, null); } catch { }
        }
        finally
        {
            _isDeepReentering = false;
            _lastCompletedUnscaled = Time.unscaledTime;
            CustomGameplayUI.Instance?.MarkHudDirty();
        }
    }

    private static int TeardownAllActiveControllers(BoardManager bm)
    {
        var dict = Data.CardAndSkillLookup?.CardControllerDictionary;
        if (dict == null || dict.Count == 0) return 0;

        var snapshot = dict.ToList();
        int count = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            var kv = snapshot[i];
            var card = kv.Key;
            var ctrl = kv.Value;
            try
            {
                if (ctrl != null)
                {
                    try { _bmRemoveCardFromAnimQueuesMethod?.Invoke(bm, new object[] { ctrl }); } catch { }
                }
                if (card != null)
                {
                    try { Data.CardRemoval?.RemoveCard(card); } catch { }
                    try { Data.CardAndSkillLookup?.RemoveCardController(card); } catch { }
                }
                if (ctrl != null)
                {
                    try { Data.CardControllerToBoardTarget?.Remove(ctrl); } catch { }
                    try { Data.CardControllerToSocketTransforms?.Remove(ctrl); } catch { }
                }
                if (ctrl == null) continue;

                count++;
                try { DOTween.Kill(ctrl.transform, complete: false); } catch { }
                try { _ccIsLockedSetter?.Invoke(ctrl, new object[] { false }); } catch { }
                try { _ccIsHoveringSetter?.Invoke(ctrl, new object[] { false }); } catch { }
                try { ctrl.ClearSocketController(); } catch { }

                if (ctrl is RewardController rewardCtrl)
                {
                    // RewardController.Cleanup() 是 async void 会等待 PlayDespawnAnimation 才入池；
                    // 标记 _wasPurchased=true 并同步脱离隐藏 + 直接 Destroy，彻底杜绝 10s 退场残影占坑
                    try { _rcWasPurchasedField?.SetValue(rewardCtrl, true); } catch { }
                    try { rewardCtrl.transform.SetParent(null, worldPositionStays: false); } catch { }
                    try { rewardCtrl.gameObject.SetActive(false); } catch { }
                    UnityEngine.Object.Destroy(rewardCtrl.gameObject);
                }
                else if (ctrl is ItemController itemCtrl)
                {
                    if (_itemInitiateDestroyMethod != null)
                    {
                        _itemInitiateDestroyMethod.Invoke(itemCtrl, new object[] { false });
                    }
                    else
                    {
                        itemCtrl.Cleanup();
                        itemCtrl.gameObject.PoolObject();
                    }
                }
                else if (ctrl is EncounterController encCtrl)
                {
                    encCtrl.Cleanup();
                }
                else if (ctrl is SkillController skillCtrl)
                {
                    // 仅静音停用 VFX 后清理归池，避免 InitiateDestroy 无条件触发销毁音效与 SkillCannotFuse 事件
                    skillCtrl.HideVFX();
                    skillCtrl.Cleanup();
                    skillCtrl.gameObject.PoolObject();
                }
                else if (ctrl is SocketEffectController sockCtrl)
                {
                    sockCtrl.Cleanup();
                    sockCtrl.gameObject.PoolObject();
                }
                else
                {
                    UnityEngine.Object.Destroy(ctrl.gameObject);
                }
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[VisualQuickReset] 拆除视图失败 ({ctrl?.name}): {ex.Message}");
                if (ctrl != null && ctrl.gameObject != null)
                {
                    try { UnityEngine.Object.Destroy(ctrl.gameObject); } catch { }
                }
            }
        }
        return count;
    }

    private static int SweepOrphanControllersUnderOpponentAnchor(BoardManager bm)
    {
        int destroyed = 0;
        try
        {
            var anchor = _bmOpponentBoardAnchorField?.GetValue(bm) as Transform;
            if (anchor == null) return 0;

            var orphanCtrls = anchor.GetComponentsInChildren<CardController>(includeInactive: true);
            if (orphanCtrls == null || orphanCtrls.Length == 0) return 0;

            for (int i = 0; i < orphanCtrls.Length; i++)
            {
                var ctrl = orphanCtrls[i];
                if (ctrl == null || ctrl.gameObject == null) continue;
                try { DOTween.Kill(ctrl.transform, complete: false); } catch { }
                try { ctrl.transform.SetParent(null, worldPositionStays: false); } catch { }
                try { ctrl.gameObject.SetActive(false); } catch { }
                UnityEngine.Object.Destroy(ctrl.gameObject);
                destroyed++;
            }
        }
        catch { }
        return destroyed;
    }

    /// <summary>
    /// 清扫直接挂在 BoardManager.transform 下的游离非主立绘 EncounterController（防止 PullFromSocket 遗留双影）。
    /// </summary>
    private static int SweepOrphanEncountersUnderBoardManagerRoot(BoardManager bm)
    {
        int destroyed = 0;
        try
        {
            var root = bm?.transform;
            if (root == null) return 0;

            for (int i = root.childCount - 1; i >= 0; i--)
            {
                var child = root.GetChild(i);
                if (child == null) continue;
                if (!child.TryGetComponent<EncounterController>(out var encCtrl) || encCtrl == null) continue;
                if (encCtrl == Data.CurrentEncounterController) continue;
                try { DOTween.Kill(encCtrl.transform, complete: false); } catch { }
                try { encCtrl.Cleanup(); } catch { }
                try { encCtrl.transform.SetParent(null, worldPositionStays: false); } catch { }
                try { encCtrl.gameObject.SetActive(false); } catch { }
                UnityEngine.Object.Destroy(encCtrl.gameObject);
                destroyed++;
            }
        }
        catch { }
        return destroyed;
    }

    private static void TriggerBoardChangedEventSafe()
    {
        try
        {
            object evtObj = _eventsOnBoardChangedField?.GetValue(null);
            if (evtObj != null)
            {
                _eventsOnBoardChangedTriggerMethod?.Invoke(evtObj, null);
            }
        }
        catch { }
    }

    /// <summary>
    /// 精准销毁 AssetLoader.assetPool 中 InRun 作用域的全部脏池化 GameObject，
    /// 同时绝不触碰 _assetCache 与 _scopeGenerations，保持预制体与贴图在 RAM 热缓存中（0 磁盘重载）。
    /// </summary>
    private static int PurgeInRunObjectPoolPreservingAssetCache()
    {
        int purged = 0;
        try
        {
            var loader = Services.Get<AssetLoader>();
            if (loader == null || _alAssetPoolField == null) return 0;

            if (_alAssetPoolField.GetValue(loader) is not Dictionary<string, List<GameObject>> pool || pool.Count == 0)
            {
                return 0;
            }

            string inRunPrefix = $"{(int)AssetScope.InRun}:";
            var keysToPurge = pool.Keys
                .Where(k => k != null && k.StartsWith(inRunPrefix, StringComparison.Ordinal))
                .ToList();

            for (int i = 0; i < keysToPurge.Count; i++)
            {
                string key = keysToPurge[i];
                if (!pool.TryGetValue(key, out var list) || list == null) continue;
                for (int j = 0; j < list.Count; j++)
                {
                    var go = list[j];
                    if (go != null)
                    {
                        try { DOTween.Kill(go.transform, complete: false); } catch { }
                        UnityEngine.Object.Destroy(go);
                        purged++;
                    }
                }
                pool.Remove(key);
            }

            loader.RemoveInvalidItems();
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset] 清理 InRun 对象池异常: " + ex.Message);
        }
        return purged;
    }

    private static void RebuildInventorySection(EInventorySection section)
    {
        var player = Data.Run?.Player;
        if (player == null) return;
        var container = section == EInventorySection.Hand ? player.Hand?.Container : player.Stash?.Container;
        if (container?.Sockets == null) return;

        for (int i = 0; i < container.Sockets.Length; i++)
        {
            var socketable = container.Sockets[i];
            if (socketable != null)
            {
                container.Remove(socketable);
            }
        }

        foreach (var card in Data.Entities.Values.Where(x => x != null && x.Section == section && x.Owner == player && !(x is SocketEffect)).ToList())
        {
            if (card.LeftSocketId.HasValue)
            {
                container.PlaceOnSocket(card, card.LeftSocketId.Value);
            }
        }
    }

    private static void RebuildSocketEffectsContainer()
    {
        var player = Data.Run?.Player;
        var container = player?.SocketEffects?.Container;
        if (container?.Sockets == null) return;

        for (int i = 0; i < container.Sockets.Length; i++)
        {
            var socketable = container.Sockets[i];
            if (socketable != null)
            {
                container.Remove(socketable);
            }
        }

        foreach (var card in Data.Entities.Values.Where(x => x is SocketEffect && x.Owner == player).ToList())
        {
            if (card.LeftSocketId.HasValue)
            {
                container.PlaceOnSocket(card, card.LeftSocketId.Value);
            }
        }
    }

    private static void ApplySectionVisibility(bool isStorageOpen)
    {
        var controllers = Data.CardAndSkillLookup?.GetCardControllers();
        if (controllers == null) return;

        for (int i = 0; i < controllers.Count; i++)
        {
            var ctrl = controllers[i];
            if (ctrl == null || ctrl.CardData == null) continue;
            if (ctrl.CardData.Section == EInventorySection.Hand)
            {
                ctrl.gameObject.SetActive(true);
            }
            else if (ctrl.CardData.Section == EInventorySection.Stash)
            {
                ctrl.gameObject.SetActive(isStorageOpen);
            }
            else if (isStorageOpen
                && string.Equals(ctrl.boardSection.ToString(), "Opponent", StringComparison.Ordinal)
                && !(ctrl is EncounterController))
            {
                ctrl.gameObject.SetActive(false);
            }
        }
    }

    private static void ClearEncounterChoicesToStashList(BoardManager bm)
    {
        try
        {
            if (_bmEncounterChoicesToStashField?.GetValue(bm) is List<GameObject> list)
            {
                list.Clear();
            }
        }
        catch { }
    }

    private static bool ReadBoolField(FieldInfo fi, object target)
    {
        if (fi == null || target == null) return false;
        try { return fi.GetValue(target) is bool b && b; }
        catch { return false; }
    }

    private static void ShowFeedbackToast(string message, bool isError, float seconds)
    {
        if (string.IsNullOrEmpty(message)) return;
        try
        {
            CustomGameplayUI.Instance?.ShowToastBanner(message, isError, seconds);
        }
        catch { }
    }

    /// <summary>
    /// 零每帧 GC 的热键轮询宿主（支持 Unity New InputSystem + Legacy Input 自动兜底）。
    /// </summary>
    private sealed class VisualQuickResetRunner : MonoBehaviour
    {
        private VisualQuickResetModule _owner;
        private bool _inputChecked;
        private Func<object> _getKeyboardCurrent;
        private Func<object, object> _getF5Key;
        private Func<object, object> _getF7Key;
        private Func<object, object> _getF9Key;
        private Func<object, bool> _getKeyWasPressed;
        private bool _legacyInputDisabled;

        internal void Bind(VisualQuickResetModule owner) => _owner = owner;

        private void Update()
        {
            if (_owner == null) return;
            string hotkey = GetConfiguredHotkey();
            if (string.Equals(hotkey, "None", StringComparison.Ordinal)) return;
            if (!WasConfiguredHotkeyPressedThisFrame(hotkey)) return;
            if (IsAnyInputFieldFocused()) return;

            // 仅在对局场景响应，主菜单按 F5/F7/F9 静默放行不打扰
            if (!GameInspector.IsActiveInRunState(SceneManager.GetActiveScene().name ?? string.Empty, GameInspector.GetAppStateName())) return;
            _owner.TriggerL1QuickReset("hotkey:" + hotkey);
        }

        private bool WasConfiguredHotkeyPressedThisFrame(string hotkey)
        {
            EnsureInputAccessors();
            if (_getKeyboardCurrent != null && _getKeyWasPressed != null)
            {
                try
                {
                    var kb = _getKeyboardCurrent();
                    if (kb != null)
                    {
                        object keyCtrl = hotkey switch
                        {
                            "F7" => _getF7Key?.Invoke(kb),
                            "F9" => _getF9Key?.Invoke(kb),
                            _ => _getF5Key?.Invoke(kb),
                        };
                        if (keyCtrl != null) return _getKeyWasPressed(keyCtrl);
                    }
                }
                catch { }
            }

            if (_legacyInputDisabled) return false;
            try
            {
                KeyCode kc = hotkey switch
                {
                    "F7" => KeyCode.F7,
                    "F9" => KeyCode.F9,
                    _ => KeyCode.F5,
                };
                return Input.GetKeyDown(kc);
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private void EnsureInputAccessors()
        {
            if (_inputChecked) return;
            _inputChecked = true;
            try
            {
                var kbType = GameInspector.FindTypeSafe("UnityEngine.InputSystem.Keyboard");
                var curProp = kbType?.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                var f5Prop = kbType?.GetProperty("f5Key", BindingFlags.Public | BindingFlags.Instance);
                var f7Prop = kbType?.GetProperty("f7Key", BindingFlags.Public | BindingFlags.Instance);
                var f9Prop = kbType?.GetProperty("f9Key", BindingFlags.Public | BindingFlags.Instance);
                var wasPressedProp = f5Prop?.PropertyType.GetProperty("wasPressedThisFrame", BindingFlags.Public | BindingFlags.Instance);
                if (kbType == null || curProp == null || f5Prop == null || wasPressedProp == null) return;

                _getKeyboardCurrent = Expression.Lambda<Func<object>>(
                    Expression.Convert(Expression.Property(null, curProp), typeof(object))).Compile();

                var pKb = Expression.Parameter(typeof(object), "kb");
                var kbCast = Expression.Convert(pKb, kbType);
                _getF5Key = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Property(kbCast, f5Prop), typeof(object)), pKb).Compile();
                if (f7Prop != null)
                {
                    _getF7Key = Expression.Lambda<Func<object, object>>(
                        Expression.Convert(Expression.Property(kbCast, f7Prop), typeof(object)), pKb).Compile();
                }
                if (f9Prop != null)
                {
                    _getF9Key = Expression.Lambda<Func<object, object>>(
                        Expression.Convert(Expression.Property(kbCast, f9Prop), typeof(object)), pKb).Compile();
                }

                var pKey = Expression.Parameter(typeof(object), "key");
                _getKeyWasPressed = Expression.Lambda<Func<object, bool>>(
                    Expression.Property(Expression.Convert(pKey, f5Prop.PropertyType), wasPressedProp), pKey).Compile();
            }
            catch { }
        }

        private static bool IsAnyInputFieldFocused()
        {
            try
            {
                var selected = EventSystem.current?.currentSelectedGameObject;
                if (selected == null) return false;
                if (selected.GetComponent<TMPro.TMP_InputField>() is { isFocused: true }) return true;
                if (selected.GetComponent<UnityEngine.UI.InputField>() is { isFocused: true }) return true;
            }
            catch { }
            return false;
        }
    }
}
