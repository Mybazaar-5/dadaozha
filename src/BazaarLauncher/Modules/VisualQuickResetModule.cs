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
    private static MethodInfo _giStartNewRunMethod;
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
            _giStartNewRunMethod = AccessTools.Method(typeof(GameInstance), "StartNewRun", Type.EmptyTypes);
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
    /// 评估当前是否适合原位执行 L1 无感轻刷（仅判断硬性前置：是否在局内稳态棋盘；若卡在战斗/过渡/非棋盘则自动升级为 L2 退回并重进，绝不拒按）。
    /// </summary>
    internal bool CanRunL1Now(out string blockReasonZh)
    {
        if (_isDeepReentering)
        {
            blockReasonZh = "正在重进当前对局，请稍候";
            return false;
        }
        if (_isResetting)
        {
            blockReasonZh = "正在刷新画面，请稍候";
            return false;
        }
        if (Time.unscaledTime - _lastCompletedUnscaled < 0.35f)
        {
            blockReasonZh = string.Empty;
            return false;
        }

        string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
        string appStateName = GameInspector.GetAppStateName() ?? string.Empty;
        if (IsInMainMenuSceneOrState(activeScene, appStateName))
        {
            blockReasonZh = "当前已在主菜单";
            return false;
        }

        var bm = Singleton<BoardManager>.Instance;
        if (bm == null || !bm.IsInitialized || Data.Run == null || Data.Run.Player == null || Data.Entities == null || Data.CardAndSkillLookup == null)
        {
            blockReasonZh = "UPGRADE_TO_L2";
            return false;
        }

        var appState = AppState.CurrentState;
        if (appState == null || appState.IsCombatState() || appState is ReplayState || appState.IsEndOfRunState())
        {
            blockReasonZh = "UPGRADE_TO_L2";
            return false;
        }
        if (VisualQuickResetPolicy.IsBlockedAppOrRunStateName(appState.GetType().Name, out _))
        {
            blockReasonZh = "UPGRADE_TO_L2";
            return false;
        }

        try
        {
            string runStateName = Data.CurrentState != null ? Data.CurrentState.StateName.ToString() : string.Empty;
            if (VisualQuickResetPolicy.IsBlockedAppOrRunStateName(runStateName, out _))
            {
                blockReasonZh = "UPGRADE_TO_L2";
                return false;
            }
        }
        catch { }

        // BUG-SUR7：核查 IsRecapViewOpen / IsBoardStatePresentationLoading / 藏品加载 / 活跃在途发牌翻牌：
        // 若无法在 L1 原位安全重建，直接返回 UPGRADE_TO_L2 自动升级深度重进，杜绝“点刷新没反应”或带锁重建；
        // 若为非网络/非新日稳态下的卡滞 _cardsBeingDealt / _cardsBeingSpawned / _isRevealing，则放行 L1 并在 Step 1 显式解封。
        try
        {
            // 对齐安卓 DecideL1Route：若客户端正处于等待服务端响应（如慢战斗在途），直接升级 L2 干净重进，避免 L1 重建后仍卡死
            if (AppState.IsWaitingForServerResponse)
            {
                blockReasonZh = "UPGRADE_TO_L2";
                return false;
            }

            if (bm.IsRecapViewOpen
                || bm.IsBoardStatePresentationLoading
                || ReadBoolField(_bmIsLoadingCollectiblesField, bm))
            {
                blockReasonZh = "UPGRADE_TO_L2";
                return false;
            }

            if (ClientLifecycleTruth.TryReadBoardDealSpawnRevealBusy(
                bm,
                out bool cardsBeingDealt,
                out bool cardsBeingSpawned,
                out bool isRevealing,
                out bool presLoading))
            {
                if (presLoading)
                {
                    blockReasonZh = "UPGRADE_TO_L2";
                    return false;
                }
                if ((cardsBeingDealt || cardsBeingSpawned || isRevealing)
                    && (ClientLifecycleTruth.IsSimOrCommandPipelineBusy()
                        || ClientLifecycleTruth.IsNewDayTransitionActiveOrPending()))
                {
                    blockReasonZh = "UPGRADE_TO_L2";
                    return false;
                }
            }
        }
        catch { }

        blockReasonZh = string.Empty;
        return true;
    }

    private static bool IsInMainMenuSceneOrState(string activeScene, string appStateName)
    {
        if (ClientLifecycleTruth.IsSceneTransitioning())
            return false;
        if (ClientLifecycleTruth.IsAuthoritativeMainMenu())
            return true;
        if (!string.IsNullOrEmpty(appStateName) && appStateName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if (!string.IsNullOrEmpty(activeScene) && activeScene.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        return false;
    }

    /// <summary>
    /// 评估当前是否可执行 L2 深度重进：只要不在主菜单且未在重进中，任何局内状态（含战斗/回放/卡死/过渡态）全部无条件放行。
    /// </summary>
    internal bool CanRunL2Now(out string blockReasonZh)
    {
        if (_isDeepReentering)
        {
            blockReasonZh = "正在重进当前对局，请稍候";
            return false;
        }
        blockReasonZh = string.Empty;
        return true;
    }

    internal void TriggerL1QuickReset(string triggerSource = "ui")
    {
        BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
        {
            if (CanRunL1Now(out string reason))
            {
                _ = ExecuteL1QuickResetAsync(triggerSource);
                return;
            }
            if (string.Equals(reason, "UPGRADE_TO_L2", StringComparison.Ordinal))
            {
                BazaarLauncherPlugin.Log?.LogInfo("[VisualQuickReset] 当前处于战斗/过渡/非稳态棋盘，自动升级为 L2 退回并重进对局");
                _ = ExecuteL2DeepReenterAsync(triggerSource + "_auto_l2");
                return;
            }
            if (!string.IsNullOrEmpty(reason))
            {
                ShowFeedbackToast(reason, isError: false, seconds: 1.8f);
            }
        });
    }

    internal void TriggerL2DeepReenter(string triggerSource = "ui_longpress")
    {
        BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
        {
            if (!CanRunL2Now(out string reason))
            {
                if (!string.IsNullOrEmpty(reason))
                    ShowFeedbackToast(reason, isError: false, seconds: 1.8f);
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

            // ── Step 1：清瞬态交互（经验条与交互/背包锁脱困 / Tooltip / 拖拽 / 悬停 / Stash 队列 / 当前遭遇立绘）──
            var lockResetReport = ClientLifecycleTruth.ResetBoardInteractionAndStorageLocksForL1(bm, "VisualQuickResetL1");
            if (lockResetReport.IsBoardStatePresentationLoading || bm.IsRecapViewOpen)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"[VisualQuickReset][L1] 检测到不可原位轻刷的呈现/复盘态 ({lockResetReport.ToSummary()}, recap={bm.IsRecapViewOpen})，自动升级 L2 深度重进");
                BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() => TriggerL2DeepReenter(triggerSource + "_l1_auto_l2"));
                return;
            }
            if (lockResetReport.AnyDealSpawnRevealBusy
                && !ClientLifecycleTruth.IsSimOrCommandPipelineBusy()
                && !ReadBoolField(_bmIsLoadingCollectiblesField, bm))
            {
                ClientLifecycleTruth.ClearStuckDealSpawnRevealFlagsForL1(bm, "VisualQuickResetL1");
            }

            try
            {
                Data.TooltipParentComponent?.HideCardTooltipController();
                Data.TooltipParentComponent?.HideAuxiliaryTooltipController();
                bm.ClearCardHighlights();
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
            // BUG-4TA5：拆除前捕获当前选卡区卡位 localPosition.x，作为未命中 SelectionSet 时的保序回退
            var preResetPosX = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var lookupBefore = Data.CardAndSkillLookup;
                if (lookupBefore?.CardControllerDictionary != null)
                {
                    foreach (var kv in lookupBefore.CardControllerDictionary)
                    {
                        var ctrl = kv.Value;
                        if (ctrl == null || ctrl.CardData == null || ctrl == Data.CurrentEncounterController) continue;
                        if (ctrl.CardData.Owner != null) continue;
                        var tr = ctrl.transform?.parent != null ? ctrl.transform.parent : ctrl.transform;
                        if (tr != null && float.IsFinite(tr.localPosition.x))
                        {
                            string idKey = ctrl.CardData.InstanceId.ToString();
                            if (!string.IsNullOrEmpty(idKey))
                            {
                                preResetPosX[idKey] = tr.localPosition.x;
                            }
                        }
                    }
                }
            }
            catch { }

            tornDownCount = TeardownAllActiveControllers(bm);
            try { _bmCleanUpOppSocketsMethod?.Invoke(bm, null); } catch { }
            orphanDestroyedCount = SweepOrphanControllersUnderOpponentAnchor(bm)
                + SweepOrphanEncountersUnderBoardManagerRoot(bm);

            // B040 + BUG-FH3L + BUG-WFL8：同步清理 VFXManager 残留 emitters/playableDirectors、沙暴外部绑定粒子、
            // 残留羊皮卷，以及非 ChoiceState 残留或 ChoiceState 多余孤儿 EncounterPicker（保留 ChoiceState 唯一合法绑定实例）
            ClientVfxAudioHygiene.PurgeVfxManagerResiduesForReset();
            ClientVfxAudioHygiene.SanitizeInjectedEncounterPickers();
            int cleanedPickersCount = CompatAuditPatch.SanitizeEncounterPickersForL1Reset("VisualQuickResetL1");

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

            // B051-B (#1012)：双向对齐 Data.Run.Player.Skills 与 Data.Entities 的技能归属（修复原版 GameSimHandler 购入货架技能漏置 Owner），
            // 并将技能重建与 BoardManager.SpawnCards 彻底解耦：开局首战前 Data.OpponentSkillPresenationManager 为空或未激活，
            // 若走 SpawnCards(rebuildSkillPresentationsFromSnapshot: true) 会在第 1066 行抛空引用跳过 PlayerSkillPresentationManager.Initialize 导致按 F5 技能全空！
            var playerRef = Data.Run.Player;
            var knownPlayerSkills = new HashSet<Card>();
            if (playerRef.Skills != null)
            {
                foreach (var sk in playerRef.Skills)
                {
                    if (sk == null) continue;
                    if (sk.Owner == null) sk.Owner = playerRef;
                    if (!Data.Entities.ContainsKey(sk.InstanceId))
                        Data.Entities[sk.InstanceId] = sk;
                    knownPlayerSkills.Add(sk);
                }
            }
            if (Data.CardAndSkillLookup != null)
            {
                foreach (var proxy in Data.CardAndSkillLookup.GetSkillProxyRendererCollection())
                {
                    var pc = proxy?.Card;
                    if (pc == null || pc.Owner == Data.Run?.Opponent) continue;
                    if (pc.Owner == null) pc.Owner = playerRef;
                    if (!Data.Entities.ContainsKey(pc.InstanceId))
                        Data.Entities[pc.InstanceId] = pc;
                    knownPlayerSkills.Add(pc);
                }
            }

            Guid? currentEncounterId = Data.CurrentEncounterId;
            var allEntities = Data.Entities.Values.Where(x => x != null).ToList();
            rebuiltEntityCount = allEntities.Count;

            var playerSkillsToRebuild = new List<Card>();
            var opponentSkillsToRebuild = new List<Card>();
            var cardsToDeal = new List<Card>();
            var nonSkillOwnedToSpawn = new List<Card>();

            foreach (var x in allEntities)
            {
                if (x.Type == ECardType.Skill)
                {
                    if (x.Owner == playerRef || knownPlayerSkills.Contains(x))
                    {
                        if (x.Owner == null) x.Owner = playerRef;
                        playerSkillsToRebuild.Add(x);
                        continue;
                    }
                    if (x.Owner == Data.Run?.Opponent)
                    {
                        opponentSkillsToRebuild.Add(x);
                        continue;
                    }
                }

                if (x.Owner == null)
                {
                    if (x.TemplateId != currentEncounterId)
                        cardsToDeal.Add(x);
                }
                else
                {
                    nonSkillOwnedToSpawn.Add(x);
                }
            }

            if (cardsToDeal.Count > 1)
            {
                // BUG-4TA5 根治：Data.Entities.Values 为哈希序，重建选卡/升级奖励/商店前必须按服务端权威 SelectionSet 确定性排序，
                // 未命中 SelectionSet 时回退拆除前屏幕 X 坐标与原索引，杜绝 L1 无感刷新导致奖励/事件左右颠倒！
                var selOrder = CompatAuditPatch.BuildAuthoritativeSelectionSetOrderMap();
                var indexedDeal = new List<(Card Card, int OrigIdx)>(cardsToDeal.Count);
                for (int i = 0; i < cardsToDeal.Count; i++)
                {
                    indexedDeal.Add((cardsToDeal[i], i));
                }
                indexedDeal.Sort((a, b) =>
                {
                    string idA = a.Card.InstanceId.ToString();
                    string idB = b.Card.InstanceId.ToString();
                    int idxA = (selOrder != null && selOrder.TryGetValue(idA, out int sa)) ? sa : -1;
                    int idxB = (selOrder != null && selOrder.TryGetValue(idB, out int sb)) ? sb : -1;
                    float xA = (!string.IsNullOrEmpty(idA) && preResetPosX.TryGetValue(idA, out float pxA)) ? pxA : a.OrigIdx;
                    float xB = (!string.IsNullOrEmpty(idB) && preResetPosX.TryGetValue(idB, out float pxB)) ? pxB : b.OrigIdx;
                    return ClientLifecycleDecisionMath.CompareChoiceEntriesBySelectionSetOrder(
                        idxA, idxB, xA, xB, idA, idB);
                });
                for (int i = 0; i < indexedDeal.Count; i++)
                {
                    cardsToDeal[i] = indexedDeal[i].Card;
                }
            }

            if (cardsToDeal.Count > 0)
            {
                await CompatAuditPatch.InvokeSpawnCardsCompatAsync(
                    bm,
                    cardsToDeal,
                    repositionExistingCards: false,
                    playRevealAnimation: false,
                    activateAtSpawn: true,
                    allowSpawnWhileDisconnected: true,
                    rebuildSkillPresentationsFromSnapshot: false);
            }

            if (nonSkillOwnedToSpawn.Count > 0)
            {
                await CompatAuditPatch.InvokeSpawnCardsCompatAsync(
                    bm,
                    nonSkillOwnedToSpawn,
                    repositionExistingCards: false,
                    playRevealAnimation: false,
                    activateAtSpawn: true,
                    allowSpawnWhileDisconnected: true,
                    rebuildSkillPresentationsFromSnapshot: false);
            }

            if (Data.OpponentSkillPresenationManager != null && Data.OpponentSkillPresenationManager.gameObject.activeInHierarchy)
            {
                await Data.OpponentSkillPresenationManager.Initialize(opponentSkillsToRebuild);
            }
            if (Data.PlayerSkillPresentationManager != null)
            {
                await Data.PlayerSkillPresentationManager.Initialize(playerSkillsToRebuild);
                if (Data.CardAndSkillLookup != null)
                {
                    foreach (var proxy in Data.CardAndSkillLookup.GetSkillProxyRendererCollection())
                    {
                        if (proxy != null && proxy.gameObject != null && proxy.Card?.Owner == playerRef)
                        {
                            if (!proxy.gameObject.activeSelf) proxy.gameObject.SetActive(true);
                            if (proxy.transform.localScale.sqrMagnitude < 0.001f) proxy.transform.localScale = Vector3.one;
                        }
                    }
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

            // B274：L1 起步清过顶栏立绘；若处于遭遇态且 Reconcile 未自动重建顶栏对手/商人头像，则按权威 Data.CurrentEncounterId 补挂并显形
            try
            {
                if (Data.CurrentEncounterId.HasValue
                    && Data.CurrentEncounterController == null
                    && Data.Entities != null)
                {
                    Guid curEncTpl = Data.CurrentEncounterId.Value;
                    Card encCard = null;
                    foreach (var kv in Data.Entities)
                    {
                        if (kv.Value != null && kv.Value.TemplateId == curEncTpl)
                        {
                            encCard = kv.Value;
                            break;
                        }
                    }
                    if (encCard != null)
                    {
                        bm.AssignNewEncounterToPortrait(encCard, clearPortrait: false);
                        bm.ToggleOpponentPortrait(true);
                    }
                }
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset][B274] 恢复顶栏立绘异常: " + ex.Message);
            }

            // 核验 Hand / Stash / Opponent 可见性与开背包状态一致
            ApplySectionVisibility(wasStorageOpen);

            try { bm.ResetSocketPositions(); } catch { }
            try { bm.ClearCardHighlights(); } catch { }
            try { _bmRefreshFusionMethod?.Invoke(bm, null); } catch { }
            try { _bmRevealBoardButtonsMethod?.Invoke(bm, null); } catch { }
            TriggerBoardChangedEventSafe();

            sw.Stop();
            _l1SuccessCount++;
            _lastCompletedUnscaled = Time.unscaledTime;

            // B039：L1 刷新收尾同样确保 FMOD 音频总线未卡在静音快照状态
            ClientVfxAudioHygiene.RestoreAudioBussesAndStopStuckSnapshots();
            string msg = $"界面已无感刷新（{sw.ElapsedMilliseconds}ms · 重建 {rebuiltEntityCount} 视图 / 清池 {purgedPoolCount} 项）";
            BazaarLauncherPlugin.Log?.LogInfo(
                $"[VisualQuickReset][L1] 成功 source={triggerSource} ms={sw.ElapsedMilliseconds} tornDown={tornDownCount} orphans={orphanDestroyedCount} cleanedPickers={cleanedPickersCount} purgedPool={purgedPoolCount} rebuilt={rebuiltEntityCount} storageOpen={wasStorageOpen} locks=[{lockResetReport.ToSummary()}]");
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
                Singleton<BoardManager>.Instance?.ClearCardHighlights();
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
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset][L2] 直连续局条件不足，退回主菜单并自动续局");
                await FallbackReturnMainMenuAndAutoResumeAsync();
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
                try
                {
                    // 防慢战斗占锁导致 DeleteSessionAsync 干等 60s：限时 1.5s，超时后立即切入本地断连复位与重载
                    var delTask = netMgr.DeleteSessionAsync();
                    await Task.WhenAny(delTask, Task.Delay(1500));
                }
                catch { }
            }

            try { ClientVfxAudioHygiene.ResetPlayerPortraitPlacedTracking(); } catch { }

            try
            {
                var gpSingletonType = GameInspector.FindTypeSafe("GamePlaySceneSingleton", "TheBazaar.GamePlaySceneSingleton");
                if (gpSingletonType != null)
                {
                    var gpInst = UnityEngine.Object.FindFirstObjectByType(gpSingletonType);
                    gpSingletonType.GetMethod("ClearRunData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null)?.Invoke(gpInst, null);
                }
            }
            catch { }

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
                BazaarLauncherPlugin.Log?.LogWarning("[VisualQuickReset][L2] 卸载后未获取到新 NetMessageProcessor，退回主菜单并自动续局");
                await FallbackReturnMainMenuAndAutoResumeAsync();
                return;
            }

            _appStateInitializeMethod.Invoke(null, new[] { (object)sharedVars, processor });
            if (_appStateTryPushStartRunMethod.Invoke(null, null) is Task pushTask)
            {
                await pushTask;
            }
            BazaarLauncherPlugin.Log?.LogInfo("[VisualQuickReset][L2] 已直连拉起 StartRunAppState 续局");
            // B039：延迟待新对局棋盘就绪后解除可能卡住的 FMOD LoadingScreenSnapshot / EndOfRunSnapshot 静音压制
            _ = ClientVfxAudioHygiene.RestoreAudioBussesAfterSceneReadyAsync();
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogError("[VisualQuickReset][L2] 深度重进异常，退回主菜单并自动续局: " + ex);
            ShowFeedbackToast("正在通过主菜单自动重进本局...", isError: false, seconds: 2.4f);
            try { await FallbackReturnMainMenuAndAutoResumeAsync(); } catch { }
        }
        finally
        {
            _isDeepReentering = false;
            _lastCompletedUnscaled = Time.unscaledTime;
            CustomGameplayUI.Instance?.MarkHudDirty();
        }
    }

    /// <summary>
    /// 兜底：退回主菜单并在旧连接释放完毕后自动调用 GameInstance.StartNewRun() 把玩家无缝送回当前对局，绝不把人晾在主菜单。
    /// </summary>
    private static async Task FallbackReturnMainMenuAndAutoResumeAsync()
    {
        try
        {
            string sceneNow = SceneManager.GetActiveScene().name ?? string.Empty;
            string stateNow = GameInspector.GetAppStateName() ?? string.Empty;
            if (!IsInMainMenuSceneOrState(sceneNow, stateNow))
            {
                var fallbackRunMgr = Services.Get<RunManager>();
                if (fallbackRunMgr != null) fallbackRunMgr.ReturnToMainMenu();
                else _giGoBackToMainMenuMethod?.Invoke(GameInstance.Instance, null);
            }
        }
        catch { }

        float deadline = Time.unscaledTime + 15f;
        while (Time.unscaledTime < deadline)
        {
            await Task.Delay(200);
            try
            {
                var nm = NetworkManager.GetInstance();
                bool netInit = nm != null && nm.IsInitialized;
                var bm = Singleton<BoardManager>.Instance;
                string sceneNow = SceneManager.GetActiveScene().name ?? string.Empty;
                string stateNow = GameInspector.GetAppStateName() ?? string.Empty;
                if (!netInit && bm == null && IsInMainMenuSceneOrState(sceneNow, stateNow))
                {
                    await Task.Delay(350);
                    if (GameInstance.Instance != null && _giStartNewRunMethod != null)
                    {
                        BazaarLauncherPlugin.Log?.LogInfo("[VisualQuickReset][L2] 已回到主菜单，自动调用 GameInstance.StartNewRun() 重进对局");
                        _giStartNewRunMethod.Invoke(GameInstance.Instance, null);
                        _ = ClientVfxAudioHygiene.RestoreAudioBussesAfterSceneReadyAsync();
                    }
                    return;
                }
            }
            catch { }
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
                ClientVfxAudioHygiene.StopAndDestroyControllerVfxForReset(ctrl);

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
