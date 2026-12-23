using System;

namespace BazaarLauncher.Core;

/// <summary>
/// Layer 3 客户端生命周期纯状态判定与算术真值表内核（零 Unity 依赖，netstandard2.1 / net8.0 双兼容）。
/// 直接通过 .csproj 编译链接共享给 BazaarCore.Tests 运行毫秒级全矩阵回归单测，
/// 同时作为 Android C++ 端（bazaar_compat_patches.hpp / bazaar_visual_reset.hpp）1:1 对照的权威真值表。
/// </summary>
public static class ClientLifecycleDecisionMath
{
    /// <summary>二段点击前/后对账结果。</summary>
    public readonly struct TwoStepTapReconcileResult
    {
        public int NextCardState { get; }
        public bool ShouldResetToPreview { get; }
        public bool AllowProceedPurchase { get; }

        public TwoStepTapReconcileResult(int nextCardState, bool shouldResetToPreview, bool allowProceedPurchase)
        {
            NextCardState = nextCardState;
            ShouldResetToPreview = shouldResetToPreview;
            AllowProceedPurchase = allowProceedPurchase;
        }
    }

    /// <summary>移出/禁用卡牌时的二段点击复位判定结果。</summary>
    public readonly struct TwoStepExitReconcileResult
    {
        public int NextCardState { get; }
        public bool ShouldReset { get; }

        public TwoStepExitReconcileResult(int nextCardState, bool shouldReset)
        {
            NextCardState = nextCardState;
            ShouldReset = shouldReset;
        }
    }

    /// <summary>战后结算四按钮（Replay / Recap / Back / Continue）放行真值表。</summary>
    public readonly struct PostCombatButtonsDecision
    {
        public bool AllowReplay { get; }
        public bool AllowRecap { get; }
        public bool AllowBack { get; }
        public bool AllowContinue { get; }

        public PostCombatButtonsDecision(bool allowReplay, bool allowRecap, bool allowBack, bool allowContinue)
        {
            AllowReplay = allowReplay;
            AllowRecap = allowRecap;
            AllowBack = allowBack;
            AllowContinue = allowContinue;
        }
    }

    /// <summary>
    /// #738 双端唯一权威货架地毯宽度自适应间距公式（零 Unity Mathf 依赖）。
    /// </summary>
    public static float ComputeCarpetFittedShelfPadding(
        float carpetLength,
        float combinedWidth,
        int count,
        float desiredPadding)
    {
        if (float.IsNaN(desiredPadding) || float.IsInfinity(desiredPadding))
            desiredPadding = 0.4f;
        if (count <= 1
            || float.IsNaN(carpetLength) || float.IsInfinity(carpetLength) || carpetLength <= 0.5f
            || float.IsNaN(combinedWidth) || float.IsInfinity(combinedWidth) || combinedWidth <= 0.1f)
        {
            return desiredPadding;
        }

        float rawMaxFit = (carpetLength - combinedWidth) / (count - 1);
        float maxFitPadding = rawMaxFit > 0f ? rawMaxFit : 0f;
        return desiredPadding > maxFitPadding ? maxFitPadding : desiredPadding;
    }

    /// <summary>
    /// B032 二段点选 _cardState 转移真值表：
    /// 守住不变量——凡存在可展示详情数据且当前未真实展示本卡 Tooltip 时，_cardState 必归零，绝不允许首点盲买。
    /// </summary>
    public static TwoStepTapReconcileResult EvaluateTwoStepTapReconcile(
        int currentCardState,
        bool hasTooltipData,
        bool isAlreadyDisplayed,
        bool isTransitionLocked = false)
    {
        if (isTransitionLocked)
        {
            // 转场锁死期间一律归零且不放行购买
            return new TwoStepTapReconcileResult(0, currentCardState != 0, false);
        }

        if (currentCardState == 0)
        {
            // 当前处于未选中态：保持 0，本次点击进入预览而非直接购买
            return new TwoStepTapReconcileResult(0, false, false);
        }

        if (!hasTooltipData)
        {
            // 无详情数据的卡（如纯占位或特例）：不强制篡改状态，允许按原状态放行
            return new TwoStepTapReconcileResult(currentCardState, false, true);
        }

        if (!isAlreadyDisplayed)
        {
            // 状态非 0 但 Tooltip 未真实展示：强制回退 0，阻断盲买
            return new TwoStepTapReconcileResult(0, true, false);
        }

        // 状态非 0 且详情已真实展示：放行确认购买
        return new TwoStepTapReconcileResult(currentCardState, false, true);
    }

    /// <summary>
    /// 指针移出或卡牌禁用时的二段点击状态复位真值表。
    /// </summary>
    public static TwoStepExitReconcileResult EvaluateTwoStepTapExitOrDisable(
        int currentCardState,
        bool forceReset,
        bool hoveredTooltipLocked,
        bool isAlreadyDisplayed)
    {
        if (currentCardState == 0)
            return new TwoStepExitReconcileResult(0, false);

        if (!forceReset && (hoveredTooltipLocked || isAlreadyDisplayed))
            return new TwoStepExitReconcileResult(currentCardState, false);

        return new TwoStepExitReconcileResult(0, true);
    }

    /// <summary>
    /// #1048 陈旧 _cardTooltipsBlocked 阻塞位安全释放真值表：
    /// 仅在非战斗（RunState & AppState 均非战斗）、非 PvP 匹配转场且当前确实被阻塞时允许自动解除。
    /// </summary>
    public static bool ShouldReleaseStuckCardTooltipsBlock(
        bool isCombatRunState,
        bool isCombatAppState,
        bool isSearchOpponentTransitioning,
        bool isCardTooltipsBlocked)
    {
        if (!isCardTooltipsBlocked) return false;
        if (isCombatRunState || isCombatAppState) return false;
        if (isSearchOpponentTransitioning) return false;
        return true;
    }

    /// <summary>
    /// B037 原版精确地毯门控真值表：
    /// 1. IsCarpetUnrolling 全状态通用阻塞；
    /// 2. DoesOpponentHaveCarpet && !IsOpponentCarpetActive 仅在非 PVP 的 Combat/Encounter/Loot 生效。
    /// </summary>
    public static bool EvaluateOpponentCarpetBlockingReveal(
        bool isCarpetUnrolling,
        bool isPvpCombatAppState,
        bool isCombatOrEncounterOrLootRunState,
        bool doesOpponentHaveCarpet,
        bool isOpponentCarpetActive)
    {
        if (isCarpetUnrolling) return true;
        if (isPvpCombatAppState) return false;
        return isCombatOrEncounterOrLootRunState && doesOpponentHaveCarpet && !isOpponentCarpetActive;
    }

    /// <summary>
    /// 客户端呈现/过场/地毯/翻牌总忙态布尔合成公式。
    /// </summary>
    public static bool EvaluatePresentationBusy(
        bool isSceneTransitioning,
        bool isNewDayTransitioning,
        bool isSimHandlersProcessing,
        bool isEncounterPickerExiting,
        bool isTransitionInOrOutProcessing,
        bool isBoardAlive,
        bool isBoardCoreMutationBusy,
        bool isCarpetUnrolling,
        bool requireOpponentCarpetReady,
        bool isOpponentCarpetBlocking,
        bool requireRevealQueueIdle,
        bool isRevealQueueBusy)
    {
        if (isSceneTransitioning) return true;
        if (isNewDayTransitioning) return true;
        if (isSimHandlersProcessing) return true;
        if (isEncounterPickerExiting) return true;
        if (isTransitionInOrOutProcessing) return true;
        if (!isBoardAlive) return true;
        if (isBoardCoreMutationBusy) return true;
        if (isCarpetUnrolling) return true;
        if (requireOpponentCarpetReady && isOpponentCarpetBlocking) return true;
        if (requireRevealQueueIdle && isRevealQueueBusy) return true;
        return false;
    }

    /// <summary>
    /// B031-A 货架禁退与忙态布尔合成公式：
    /// 显式声明 CanExit == false 或当前呈现管线仍忙时，禁止退出当前货架/事件。
    /// </summary>
    public static bool EvaluateExitBlocked(
        bool hasSelectionContextRules,
        bool selectionContextCanExit,
        bool isPresentationBusy)
    {
        if (isPresentationBusy) return true;
        return hasSelectionContextRules && !selectionContextCanExit;
    }

    /// <summary>
    /// 战后结算四按钮（Replay / Recap / Back / Continue）放行真值表（对应 P1-02 / #887-#891）：
    /// - ReplayState.SpawnCombatCards 异步重生未落地或场景/新日转场期间，四按钮一律锁死，杜绝提前退场叠卡；
    /// - 已经发出退场请求（exitRequested）后，禁止再次点击 Replay/Recap/Continue；
    /// - 战后数据面板（Recap）打开期间，优先放行 Back（返回复盘界面），收口 Replay/Continue 防误触穿透。
    /// </summary>
    public static PostCombatButtonsDecision EvaluatePostCombatButtons(
        bool isInReplayState,
        bool isReplaySpawningCombatCards,
        bool isReplayExitRequested,
        bool isSceneOrDayTransitioning,
        bool isRecapPanelOpen)
    {
        if (!isInReplayState || isReplaySpawningCombatCards || isSceneOrDayTransitioning)
            return new PostCombatButtonsDecision(false, false, false, false);

        if (isReplayExitRequested)
            return new PostCombatButtonsDecision(false, false, false, false);

        if (isRecapPanelOpen)
            return new PostCombatButtonsDecision(false, false, true, false);

        return new PostCombatButtonsDecision(true, true, false, true);
    }

    /// <summary>
    /// 诊断包 7 次 <c>PooledScrollRectBase.HandleNavigation</c> 越界崩溃（<c>Transform child out of bounds</c>）纯索引钳制真值：
    /// 当列表带滚动偏移（<c>numElementsCulledAbove &gt; 0</c>）重初始化时，原版将数据集索引 <paramref name="requestedIndex"/>
    /// 直接传入 <c>parent.GetChild(index - 1)</c> 却未校验 <paramref name="parentChildCount"/>；
    /// 越界时必须回退至节点在父容器中的真实 <paramref name="actualSiblingIndex"/>，返回 -1 表示无安全兄弟节点可导航。
    /// </summary>
    public static int ResolveSafePooledSiblingIndex(int requestedIndex, int actualSiblingIndex, int parentChildCount)
    {
        if (parentChildCount <= 0)
            return -1;
        if (requestedIndex >= 0 && requestedIndex < parentChildCount)
            return requestedIndex;
        if (actualSiblingIndex >= 0 && actualSiblingIndex < parentChildCount)
            return actualSiblingIndex;
        return -1;
    }

    /// <summary>双端统一战斗倍速档位：支持 0.5× 慢放与 1×/2×/3×/4×/5×。</summary>
    public static readonly float[] CombatSpeedSteps = { 0.5f, 1f, 2f, 3f, 4f, 5f };

    /// <summary>将任意战斗倍速归一化到合法范围 [0.5, 5.0]；<= 0.1 表示自动模式 (0)。</summary>
    public static float NormalizeCombatSpeed(float rawSpeed)
    {
        if (float.IsNaN(rawSpeed) || float.IsInfinity(rawSpeed) || rawSpeed <= 0.1f)
            return 0f;
        if (rawSpeed < 0.75f) return 0.5f;
        if (rawSpeed > 5f) return 5f;
        return rawSpeed;
    }

    /// <summary>双端统一战斗控制栏倍速循环：0.5× → 1× → 2× → 3× → 4× → 5× → 0.5×。</summary>
    public static float GetNextCombatSpeedStep(float currentSpeed)
    {
        if (float.IsNaN(currentSpeed) || float.IsInfinity(currentSpeed)) return 1f;
        if (currentSpeed < 0.75f) return 1f;
        if (currentSpeed < 1.5f) return 2f;
        if (currentSpeed < 2.5f) return 3f;
        if (currentSpeed < 3.5f) return 4f;
        if (currentSpeed < 4.5f) return 5f;
        return 0.5f;
    }

    /// <summary>双端统一战斗倍速标签格式（0.5× 保留一位小数，整数倍速输出 1×..5×）。</summary>
    public static string FormatCombatSpeedLabel(float speed)
    {
        if (float.IsNaN(speed) || float.IsInfinity(speed))
            return "1×";
        if (speed > 0.1f && speed < 0.75f)
            return "0.5×";
        int rounded = (int)Math.Round(speed);
        if (rounded < 1) rounded = 1;
        if (rounded > 5) rounded = 5;
        return rounded.ToString(System.Globalization.CultureInfo.InvariantCulture) + "×";
    }

    /// <summary>
    /// 战斗最后 40 帧倍速裁决：常规倍速（>1x 且 <4x）按原版降回 1× 保留终结慢镜；
    /// 玩家主动选定的 0.5× 慢放档位在最后 40 帧必须保持 0.5×，绝不反被原版每帧 SetSpeed(1f) 加速打回。
    /// </summary>
    public static float ResolveFinalFramesCombatSpeed(float incomingSpeed, float activeManualOrOverrideSpeed)
    {
        if (activeManualOrOverrideSpeed > 0.1f && activeManualOrOverrideSpeed < 0.99f)
            return activeManualOrOverrideSpeed;
        if (activeManualOrOverrideSpeed >= 4f)
            return activeManualOrOverrideSpeed;
        return incomingSpeed > 1f ? 1f : incomingSpeed;
    }

    /// <summary>
    /// A-4 冷却读条 60/120+ FPS 丝滑线性插值窗口随战斗倍速动态缩放：
    /// 0.5× 下服务端帧间隔为 100ms（1× 为 50ms），按 50ms / clamp(speed, 0.25, 8) 放大允许外推与采样等待窗口，
    /// 杜绝 0.5× 慢放读条每帧末尾停顿 35ms 的微卡顿。
    /// </summary>
    public static (float MaxSampleWaitSec, float MaxLeadSec) ComputeSmoothCooldownLeadWindowSec(float combatSpeed)
    {
        float safeSpeed = (float.IsNaN(combatSpeed) || float.IsInfinity(combatSpeed))
            ? 1f
            : Math.Clamp(combatSpeed, 0.25f, 8f);
        float frameIntervalSec = 0.05f / safeSpeed;
        float maxSampleWait = Math.Max(0.12f, frameIntervalSec * 2.2f);
        float maxLead = Math.Max(0.065f, frameIntervalSec * 1.25f);
        return (maxSampleWait, maxLead);
    }

    /// <summary>
    /// 双端统一野怪胜率胶囊防遮挡真值表（#2510-#2513）：
    /// 只要当前存在任意打开/悬浮/锁定的卡牌详情面板（<paramref name="anyTooltipVisibleOrLocked"/>），
    /// 或背包打开/移动/模态弹窗遮挡，立即隐藏野怪胜率徽标，杜绝压住右上角物品标签与标题。
    /// </summary>
    public static bool ShouldShowMonsterWinRateBadges(
        bool featureEnabled,
        bool storageOpen,
        bool storageMoving,
        bool anyTooltipVisibleOrLocked,
        bool modalBlocked,
        int monsterCount)
    {
        if (!featureEnabled || monsterCount <= 0)
            return false;
        if (storageOpen || storageMoving || anyTooltipVisibleOrLocked || modalBlocked)
            return false;
        return true;
    }

    /// <summary>
    /// #21/#23 跨端货架排版纵深防线真值表（对齐原版 GameStateHandler.SyncItems:164 x.Owner == null）：
    /// 只有无槽位（!hasLeftSocketId）且无归属（!hasOwner）的货架选卡允许参与上方等距排版；
    /// 凡已归属玩家或对手的物品/技能，即使异常时序下短时丢槽也严禁被扫入上方商店/事件货架。
    /// </summary>
    public static bool IsEligibleChoiceLayoutCard(bool hasLeftSocketId, bool hasOwner)
    {
        return !hasLeftSocketId && !hasOwner;
    }

    /// <summary>
    /// #2651-B L2 深度无缝重进后人物头像下方经验条防隐形真值表：
    /// 当对局棋盘已就绪、玩家头像已落位可见、当前不处于 PVP 铺地毯强制隐藏期，
    /// 且经验条仍停留在隐藏态时，必须强制补刷显形，根治 BoardUIController.Init 晚于 PlayerPortraitPlaced 竞态。
    /// </summary>
    public static bool ShouldForceRevealPlayerExperienceBar(
        bool isInRunBoardReady,
        bool isPlayerPortraitPlacedOrVisible,
        bool isPvpCarpetHidingPhase,
        bool isExperienceBarVisible)
    {
        if (!isInRunBoardReady || !isPlayerPortraitPlacedOrVisible || isPvpCarpetHidingPhase)
            return false;
        return !isExperienceBarVisible;
    }

    private static readonly (string Token, string HeroName)[] KnownHeroShortTokens =
    {
        ("vanessa", "Vanessa"), ("_van_", "Vanessa"), ("van_", "Vanessa"),
        ("pygmalien", "Pygmalien"), ("_pyg_", "Pygmalien"), ("pyg_", "Pygmalien"),
        ("dooley", "Dooley"), ("_doo_", "Dooley"), ("doo_", "Dooley"),
        ("mak", "Mak"), ("_mak_", "Mak"), ("mak_", "Mak"),
        ("stelle", "Stelle"), ("_ste_", "Stelle"), ("ste_", "Stelle"),
        ("jules", "Jules"), ("_jul_", "Jules"), ("jul_", "Jules"),
        ("karnok", "Karnok"), ("_kar_", "Karnok"), ("kar_", "Karnok"),
        ("hero8", "Hero8"), ("twindragons", "Hero8"),
    };

    /// <summary>
    /// 双端 1:1 对齐的英雄皮肤资产名/对象名识别（支持全名与官方 3 字母短前缀如 _van_ / Skin_VAN_02_B）。
    /// </summary>
    public static string MatchKnownHeroNameInText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        string lower = text.Trim().ToLowerInvariant();
        for (int i = 0; i < KnownHeroShortTokens.Length; i++)
        {
            string tok = KnownHeroShortTokens[i].Token;
            if (tok == "mak")
            {
                // 避免把包含 "make"/"remake" 等普通英文词误判为 Mak，仅匹配独立单词或下划线/连字符边界
                int idx = lower.IndexOf("mak", StringComparison.Ordinal);
                while (idx >= 0)
                {
                    bool leftOk = idx == 0 || !char.IsLetter(lower[idx - 1]);
                    int end = idx + 3;
                    bool rightOk = end >= lower.Length || !char.IsLetter(lower[end]);
                    if (leftOk && rightOk)
                        return "Mak";
                    idx = lower.IndexOf("mak", idx + 1, StringComparison.Ordinal);
                }
                continue;
            }
            if (lower.IndexOf(tok, StringComparison.Ordinal) >= 0)
            {
                return KnownHeroShortTokens[i].HeroName;
            }
        }
        return string.Empty;
    }

    /// <summary>
    /// 双端 1:1 对齐的英雄默认原皮资产名判定（支持可选下划线/连字符分隔的变体字母，防误判 Skin_VAN_02_B 为默认皮）。
    /// </summary>
    public static bool IsDefaultHeroSkinAssetName(string assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName)) return true;
        string s = assetName.Trim();
        if (s.IndexOf("Default", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        var m = System.Text.RegularExpressions.Regex.Match(
            s, @"Skin_[A-Za-z]{2,4}_(\d+)[_-]?([A-Za-z])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return true;
        string num = m.Groups[1].Value;
        string variant = m.Groups[2].Value;
        return (num == "01" || num == "00" || num == "1" || num == "0")
               && string.Equals(variant, "a", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Wave 2 卡背与全 Loadout 槽位统一归属真值表（PC / Android 1:1 共用，零 Unity 依赖）：
    /// 根治原版 ItemController.Setup(Card) 仅凭 AppState.CurrentState is PVPCombatState 盲传敌方 Loadout 的缺陷：
    /// - 玩家持有卡（含 PVPCombatState 中衍生/镜像幻影/重同步卡）或无主货架/战利品卡：一律使用玩家自身配装（返回 false）；
    /// - 对手持有卡且当前存在有效 PvP 对手 Loadout（含 PVPCombatState 与战后 ReplayState）：一律使用敌方配装（返回 true）。
    /// </summary>
    public static bool ShouldUseOpponentCardBackLoadout(
        bool isPlayerOwned,
        bool isOpponentOwned,
        bool hasPvpOpponentLoadout)
    {
        if (isPlayerOwned)
            return false;
        return isOpponentOwned && hasPvpOpponentLoadout;
    }

    /// <summary>
    /// 校验并规范化 32 位无横杠小写十六进制藏品 GUID（拒绝 "default_cardback_bazaar" / "default_board_*" 等非法伪串）。
    /// 合法时返回 32 位小写 hex；否则返回 string.Empty。
    /// </summary>
    public static string TryNormalizeStrictCollectibleGuid(string rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            return string.Empty;
        string trimmed = rawId.Trim();
        if (Guid.TryParse(trimmed, out Guid parsed) && parsed != Guid.Empty)
            return parsed.ToString("N");
        return string.Empty;
    }

    /// <summary>
    /// 对手藏品 Loadout ID → Addressables 资产 GUID 解析真值表（覆盖 Board / Carpet / CardBack / Stash / Bank / Toy / Album / HeroSkin / CardSkin）：
    /// 1) 优先精确匹配 PlayerCollection 中 x.Id == loadoutId（官方标准契约）；
    /// 2) 兼容匹配 x.ItemId == loadoutId（兼容旧版服务端 Id=hash("inst:...") 错配）；
    /// 3) 若 loadoutId 本身已是合法非空 32 位 GUID，兜底直通其规范化 GUID，杜绝有效敌方藏品被意外降级默认；
    /// 4) 若为非法非 GUID 伪串（如 "default_cardback_bazaar"），返回 string.Empty 安全回退默认。
    /// </summary>
    public static string ResolveOpponentCollectibleAddressableId(
        string rawLoadoutId,
        System.Collections.Generic.IReadOnlyList<(string InstanceId, string ItemId)> opponentCollection)
    {
        string normLoadout = TryNormalizeStrictCollectibleGuid(rawLoadoutId);
        if (opponentCollection != null && opponentCollection.Count > 0 && !string.IsNullOrWhiteSpace(rawLoadoutId))
        {
            string strippedRaw = rawLoadoutId.Trim().Replace("-", string.Empty);
            for (int i = 0; i < opponentCollection.Count; i++)
            {
                var entry = opponentCollection[i];
                string normInst = TryNormalizeStrictCollectibleGuid(entry.InstanceId);
                string normItem = TryNormalizeStrictCollectibleGuid(entry.ItemId);
                if (string.IsNullOrEmpty(normItem))
                    continue;

                if ((!string.IsNullOrEmpty(normLoadout) && string.Equals(normInst, normLoadout, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(normInst) && string.Equals(normInst, strippedRaw, StringComparison.OrdinalIgnoreCase)))
                {
                    return normItem;
                }
            }

            if (!string.IsNullOrEmpty(normLoadout))
            {
                for (int i = 0; i < opponentCollection.Count; i++)
                {
                    string normItem = TryNormalizeStrictCollectibleGuid(opponentCollection[i].ItemId);
                    if (!string.IsNullOrEmpty(normItem) && string.Equals(normItem, normLoadout, StringComparison.OrdinalIgnoreCase))
                        return normItem;
                }
            }
        }

        return normLoadout;
    }

    /// <summary>
    /// 统一 PC 端左下角版本水印（对齐安卓端 `Version: 16.7`，彻底替代超长 Steam PTR 编译号）。
    /// 若第三方插件（如 BPP / LKI）已在原水印后追加 `| ...` 片段，则无损保留 `|` 及其后缀。
    /// </summary>
    public static string FormatUnifiedPcVersionWatermark(string currentLabelText, string pluginVersion)
    {
        string ver = string.IsNullOrWhiteSpace(pluginVersion) ? "0.0" : pluginVersion.Trim();
        int plusIdx = ver.IndexOf('+');
        if (plusIdx > 0) ver = ver.Substring(0, plusIdx).Trim();
        if (ver.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            ver = ver.Substring(1).Trim();

        string suffix = string.Empty;
        if (!string.IsNullOrWhiteSpace(currentLabelText))
        {
            int pipeIdx = currentLabelText.IndexOf('|');
            if (pipeIdx >= 0)
            {
                string tail = currentLabelText.Substring(pipeIdx).Trim();
                if (!string.IsNullOrEmpty(tail))
                    suffix = " " + tail;
            }
        }
        return " Version: " + ver + suffix + " ";
    }

    /// <summary>
    /// BUG-SUR7 经验条待结算期开包拦截真值表（PC / Android 1:1 共用，零 Unity 依赖）：
    /// 仅当存在待结算经验、对应 <c>_experienceDataModel</c> 确实仍在 <c>SequenceProcessor</c> 队列中、
    /// 且等待时长严格位于 <c>[0, maxBlockSec)</c> 合理动画窗口内时才短时拦截开包；
    /// 一旦无对应序列在播（孤儿脏 <c>s_currentXP</c>）或超过 <paramref name="maxBlockSec"/> 超时上限，一律放行并交由自动对齐自愈。
    /// </summary>
    public static bool ShouldBlockOpeningStorageForPendingExperience(
        bool hasPendingXp,
        bool isExpModelQueuedInSequenceProcessor,
        double stuckElapsedSec,
        double maxBlockSec = 2.5)
    {
        if (!hasPendingXp || !isExpModelQueuedInSequenceProcessor)
            return false;
        if (double.IsNaN(stuckElapsedSec) || double.IsInfinity(stuckElapsedSec) || stuckElapsedSec < 0.0)
            return false;
        if (double.IsNaN(maxBlockSec) || double.IsInfinity(maxBlockSec) || maxBlockSec <= 0.0)
            return false;
        return stuckElapsedSec < maxBlockSec;
    }

    /// <summary>
    /// BUG-SUR7 经验条陈旧 <c>s_currentXP</c> 自动自愈对齐真值表（PC / Android 1:1 共用，零 Unity 依赖）：
    /// 当 <c>HasPendingExperience()</c> 为真，且 <c>_experienceDataModel</c> 已不在 <c>SequenceProcessor</c> 队列中
    /// （孤儿脏值，永远不会再触发 <c>ShowCachedExperienceGained</c>）或持续卡滞达到 <paramref name="maxBlockSec"/> 时返回 true，
    /// 触发统一对齐 <c>s_currentXP</c> 并刷新经验条 UI。
    /// </summary>
    public static bool ShouldAutoSyncStaleExperienceBar(
        bool hasPendingXp,
        bool isExpModelQueuedInSequenceProcessor,
        double stuckElapsedSec,
        double maxBlockSec = 2.5)
    {
        if (!hasPendingXp)
            return false;
        if (!isExpModelQueuedInSequenceProcessor)
            return true;
        if (double.IsNaN(stuckElapsedSec) || double.IsInfinity(stuckElapsedSec))
            return false;
        double limit = (double.IsNaN(maxBlockSec) || double.IsInfinity(maxBlockSec) || maxBlockSec <= 0.0)
            ? 0.0
            : maxBlockSec;
        return stuckElapsedSec >= limit;
    }

    /// <summary>
    /// B145 / L3-1 死人开关律：跨天 <c>HasPendingDayChanged</c> 互锁突破真值表（PC / Android 1:1 共用，零 Unity 依赖）。
    /// 严格区分「真正正在播放新日过场动画（<paramref name="isNewDayActive"/> == true）」与
    /// 「仅 <paramref name="hasPendingDayChanged"/> == true 但被前置阻塞拖死在非播放态」：
    /// 1) 正在播放新日动画（<paramref name="isNewDayActive"/> == true）或无待跨天事件时绝不绕过；
    /// 2) 当存在前置阻塞（<paramref name="hasPreNewDayBlocker"/>，如 <c>TransitionOut.IsProcessing</c> / <c>HasPendingExperience</c> / <c>HasCardsPendingRemoval</c> / <c>VisualSequenceGate</c> 阻塞），
    ///    持续达到 <paramref name="maxPendingBlockSec"/>（默认 2.2s）即触发死人开关绕过门控，放行 Layer 4 自愈脱困；
    /// 3) 即使无前置阻塞，若长期悬停在非播放待跨天态达到 <paramref name="maxOrphanPendingSec"/>（默认 4.5s，如 <c>LevelUp</c> 延迟消费期或孤儿 <c>HasPendingDayChanged</c>），
    ///    亦不再永久盲锁 Layer 4 自愈。
    /// </summary>
    public static bool ShouldBypassStuckPendingDayChangedGate(
        bool isNewDayActive,
        bool hasPendingDayChanged,
        bool hasPreNewDayBlocker,
        double pendingWithoutActiveElapsedSec,
        double maxPendingBlockSec = 2.2,
        double maxOrphanPendingSec = 4.5)
    {
        if (isNewDayActive || !hasPendingDayChanged)
            return false;
        if (double.IsNaN(pendingWithoutActiveElapsedSec) || double.IsInfinity(pendingWithoutActiveElapsedSec) || pendingWithoutActiveElapsedSec < 0.0)
            return false;

        if (hasPreNewDayBlocker)
        {
            double blockLimit = (double.IsNaN(maxPendingBlockSec) || double.IsInfinity(maxPendingBlockSec) || maxPendingBlockSec <= 0.0)
                ? 2.2
                : maxPendingBlockSec;
            return pendingWithoutActiveElapsedSec >= blockLimit;
        }

        double orphanLimit = (double.IsNaN(maxOrphanPendingSec) || double.IsInfinity(maxOrphanPendingSec) || maxOrphanPendingSec <= 0.0)
            ? 4.5
            : maxOrphanPendingSec;
        return pendingWithoutActiveElapsedSec >= orphanLimit;
    }

    private static readonly string[] VanillaBuiltinCardVfxDirectChildNames =
    {
        "Pickup",
        "Land",
        "Timer",
        "HighlightVFX",
        "Hints",
        "Targeted",
        "Destroy",
        "Activation",
        "PickerRay",
        "Hint",
    };

    private static readonly string[] VanillaBuiltinCardVfxProtectedTokens =
    {
        "Cooldown",
        "Haste",
        "Slow",
        "Freeze",
    };

    private static readonly string[] DynamicUpgradeOrTieredVfxTokens =
    {
        "Upgrade",
        "Fusion",
        "Enchant",
        "Reveal",
        "Tier",
    };

#nullable enable
    /// <summary>
    /// Layer 3 卡牌 <c>VFXRoot</c> / <c>AlternateVFXRoot</c> 直接子节点动态特效判定真值表（PC / Android 1:1 共用，零 Unity 依赖）：
    /// 根治 PC v16.9 对 <c>VFXRoot (Asset/FX)</c> 递归 <c>GetComponentsInChildren&lt;ParticleSystem&gt;</c> 并对内建子粒子
    /// 调 <c>SetActive(false)</c> 引发的回放/后续战斗冷却走条及加速减速粒子永久消失（#3174/#3176）：
    /// 1) 空名或纯空白名一律返回 <c>false</c>；
    /// 2) 原版预制体 <c>Asset/FX</c> 内建直接子容器（Pickup/Land/Timer/HighlightVFX/Hints/Targeted/Destroy/Activation/PickerRay/Hint
    ///    及含 Cooldown/Haste/Slow/Freeze 且非动态克隆的节点）当非池化且非 <c>(Clone)</c> 时一律返回 <c>false</c>（绝不可误关）；
    /// 3) 仅带 <c>Poolable</c> 组件或名称以 <c>(Clone)</c> 结尾的动态实例化直接子节点被视为动态特效，非动态节点一律返回 <c>false</c>；
    /// 4) 当 <paramref name="onlyUpgradeOrTiered"/> 为 <c>true</c>（用于 <c>CardVfxStopAllAssetsPostfix</c> 等定向清扫）时，
    ///    仅放行名称包含 <c>Upgrade</c>/<c>Fusion</c>/<c>Enchant</c>/<c>Reveal</c>/<c>Tier</c> 的动态节点；
    ///    为 <c>false</c>（用于 <c>Cleanup</c>/<c>OnDestroy</c>/<c>Reset</c>）时放行全部动态直接子节点。
    /// </summary>
    public static bool IsDynamicCardVfxRootDirectChild(
        string? childName,
        bool hasPoolableComponent,
        bool onlyUpgradeOrTiered = false)
    {
        if (childName is null)
            return false;
        string name = childName.Trim();
        if (name.Length == 0)
            return false;

        bool endsWithClone = name.EndsWith("(Clone)", StringComparison.OrdinalIgnoreCase);

        // 显式硬豁免原版预制体 Asset/FX 内建直接子容器（即使意外挂有 Poolable，只要非 (Clone) 亦绝不可误关；与 Android 100% 同构）
        if (!endsWithClone)
        {
            for (int i = 0; i < VanillaBuiltinCardVfxDirectChildNames.Length; i++)
            {
                if (string.Equals(name, VanillaBuiltinCardVfxDirectChildNames[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }

        if (!hasPoolableComponent && !endsWithClone)
        {
            for (int i = 0; i < VanillaBuiltinCardVfxProtectedTokens.Length; i++)
            {
                if (name.IndexOf(VanillaBuiltinCardVfxProtectedTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
            return false;
        }

        if (!onlyUpgradeOrTiered)
            return true;

        for (int i = 0; i < DynamicUpgradeOrTieredVfxTokens.Length; i++)
        {
            if (name.IndexOf(DynamicUpgradeOrTieredVfxTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    public readonly struct EncounterPickerHideDecision
    {
        public bool ShouldCompleteImmediately { get; }
        public double AcceleratedSpeed { get; }

        public EncounterPickerHideDecision(bool shouldCompleteImmediately, double acceleratedSpeed)
        {
            ShouldCompleteImmediately = shouldCompleteImmediately;
            AcceleratedSpeed = acceleratedSpeed;
        }
    }

    /// <summary>
    /// Layer 3 <c>EncounterPickerMapController.EndLoop</c> 与 <c>HideVFX</c> 早退即时收尾及退场提速真值表（PC / Android 1:1 共用，零 Unity 依赖）：
    /// 1) 根治原版 <c>EndLoop</c>（L129 <c>playable.time &gt;= endLoopTime</c> 早退丢回调）与 <c>HideVFX</c>（漏置 <c>shouldLoop=false</c> 且已停播/过尾点不触发 <c>OnPlayableComplete</c>）；
    /// 2) 当 Director 失效、未在播放、已隐藏、已过 <c>endLoopTime</c>（仅当 <paramref name="jumpToEnd"/> 为真）或开启去发牌特效时，一律 0ms 同步即时收尾；
    /// 3) 正常动画退场时按 <c>max(requestedSpeed, minFloorSpeed, max(1, oocSpeed) * oocScale)</c> 计算安全提速倍速，避免撞上 1.5s 硬超时。
    /// </summary>
    public static EncounterPickerHideDecision EvaluateEncounterPickerHideFastPath(
        bool isDirectorAlive,
        bool isDirectorPlaying,
        bool isPickerHidden,
        bool jumpToEnd,
        double currentTime,
        double endLoopTime,
        bool skipBoardRevealEffect,
        double requestedSpeed = 3.0,
        int outOfCombatSpeedMultiplier = 1,
        double minFloorSpeed = 3.0,
        double oocScale = 2.0)
    {
        bool validEnd = !double.IsNaN(endLoopTime) && !double.IsInfinity(endLoopTime) && endLoopTime > 0.0;
        bool validCur = !double.IsNaN(currentTime) && !double.IsInfinity(currentTime);
        bool pastEndLoop = jumpToEnd && validEnd && validCur && currentTime >= endLoopTime - 0.02;

        if (!isDirectorAlive || !isDirectorPlaying || isPickerHidden || pastEndLoop || skipBoardRevealEffect)
        {
            return new EncounterPickerHideDecision(shouldCompleteImmediately: true, acceleratedSpeed: 0.0);
        }

        double req = (!double.IsNaN(requestedSpeed) && !double.IsInfinity(requestedSpeed) && requestedSpeed > 0.0)
            ? requestedSpeed
            : 1.0;
        double floor = (!double.IsNaN(minFloorSpeed) && !double.IsInfinity(minFloorSpeed) && minFloorSpeed > 0.0)
            ? minFloorSpeed
            : 3.0;
        double scale = (!double.IsNaN(oocScale) && !double.IsInfinity(oocScale) && oocScale > 0.0)
            ? oocScale
            : 2.0;
        int ooc = outOfCombatSpeedMultiplier < 1 ? 1 : outOfCombatSpeedMultiplier;
        double speed = Math.Max(Math.Max(req, floor), ooc * scale);
        return new EncounterPickerHideDecision(shouldCompleteImmediately: false, acceleratedSpeed: speed);
    }

    public readonly struct UpperAreaLayer4LockDecision
    {
        public bool HasStuckLocks { get; }
        public bool ShouldClearVisualSequenceGate { get; }

        public UpperAreaLayer4LockDecision(bool hasStuckLocks, bool shouldClearVisualSequenceGate)
        {
            HasStuckLocks = hasStuckLocks;
            ShouldClearVisualSequenceGate = shouldClearVisualSequenceGate;
        }
    }

    /// <summary>
    /// Layer 3/4 上方选区稳态锁判定真值表（焊死 BUG-WFL8 根因 3，PC / Android 1:1 共用，零 Unity 依赖）：
    /// 原版 <c>TransitionInComponent.cs:308/636</c> 在整个 <c>ChoiceState</c> 期间本就合法持有 <c>VisualSequenceGate</c> 激活者（<c>IsReadyToProceed == false</c> 为正常态），
    /// 因此单纯 <c>!isGateReadyToProceed</c> 绝不可纳入 Layer 4 的 <c>HasStuckLocks</c>，严禁据此误判 <c>locks=1</c> 并清空 <c>VisualSequenceGate._activators</c>；
    /// 仅当 <c>TransitionOut.IsProcessing</c> 或 <c>TransitionIn.IsProcessing</c> 真实卡死时，才联动清理 <c>VisualSequenceGate</c>。
    /// </summary>
    public static UpperAreaLayer4LockDecision EvaluateUpperAreaLayer4Locks(
        bool isChoiceRunState,
        bool isTransitionOutStuck,
        bool isTransitionInStuck,
        bool isPickerExiting,
        bool isStashLockStuck,
        bool isGateReadyToProceed)
    {
        // 显式保留 isChoiceRunState 与 isGateReadyToProceed 作为不变量契约入参：
        // 无论 ChoiceState 下 Gate 是否未就绪，单纯 Gate 阻塞绝不触发 Layer 4 锁死自愈。
        _ = isChoiceRunState;
        _ = isGateReadyToProceed;

        bool hasStuckLocks = isTransitionOutStuck || isTransitionInStuck || isPickerExiting || isStashLockStuck;
        bool shouldClearGate = isTransitionOutStuck || isTransitionInStuck;
        return new UpperAreaLayer4LockDecision(hasStuckLocks, shouldClearGate);
    }

    public enum EncounterPickerL1Action
    {
        /// <summary>保留 ChoiceState 中绑定到当前活跃序列模型的合法单实例，严禁强拆导致重新 Instantiate 叠层。</summary>
        KeepActiveChoicePicker = 0,
        /// <summary>Poolable.InPool == true 的合法入池实例（含 CanvasHiderComponent setActive=true）：严禁 Destroy，仅在 vfx 异常点亮时静默停播视觉。</summary>
        SanitizePooledOnlyNoDestroy = 1,
        /// <summary>ChoiceState 下未绑定当前活跃序列模型且不在对象池中的多余孤儿/重复黄雾实例：静默停播并销毁去重。</summary>
        CompleteAndDestroyOrphan = 2,
        /// <summary>非 ChoiceState 下残留的非池化黄雾实例：强制停播并归池出队。</summary>
        CompleteAndPurgeNonChoice = 3,
    }

    /// <summary>
    /// Layer 3 画面无感刷新（L1）对场景中 <c>EncounterPickerMapController</c> 的分层处置真值表（焊死 BUG-WFL8 根因 2 与 Poolable.InPool 池保护，PC / Android 1:1 共用）：
    /// 1) 凡 <paramref name="isInObjectPool"/>（<c>Poolable.InPool</c>）为 <c>true</c> 的合法池中实例（即便挂了 <c>CanvasHiderComponent</c> 使 <c>activeInHierarchy == true</c>），
    ///    一律返回 <see cref="EncounterPickerL1Action.SanitizePooledOnlyNoDestroy"/>，严禁 <c>Destroy</c> 破坏 <c>AssetLoader.assetPool</c>；
    /// 2) 非 <c>ChoiceState</c> 的非池化实例一律强制停播归池清场；
    /// 3) <c>ChoiceState</c> 仅保留绑定当前活跃序列模型的合法单实例（严禁在 L1 强拆活跃序列节点导致反复叠加），
    ///    对任何脱离序列模型且不在池中的重复/孤儿实例立即停播隐藏并销毁。
    /// </summary>
    public static EncounterPickerL1Action EvaluateEncounterPickerL1ResetAction(
        bool isChoiceRunState,
        bool isBoundToActiveSequenceModel,
        bool isInObjectPool = false)
    {
        if (isInObjectPool)
            return EncounterPickerL1Action.SanitizePooledOnlyNoDestroy;

        if (!isChoiceRunState)
            return EncounterPickerL1Action.CompleteAndPurgeNonChoice;

        return isBoundToActiveSequenceModel
            ? EncounterPickerL1Action.KeepActiveChoicePicker
            : EncounterPickerL1Action.CompleteAndDestroyOrphan;
    }

    /// <summary>
    /// 判断局内操作（L1 无感刷新 / Picker 超时自愈）是否允许把 <c>_encounterPickerDataModel</c> 从 <c>SequenceProcessor</c> 强制出队拆解：
    /// 仅在非 <c>ChoiceState</c> 允许出队拆解；在 <c>ChoiceState</c> 下严禁强拆活态节点（防 <c>TransitionInComponent.Tick</c> 复位 <c>_isActivated</c> 后重复生成黄雾）。
    /// </summary>
    public static bool ShouldPurgeActivePickerSequenceNodes(bool isChoiceRunState)
    {
        return !isChoiceRunState;
    }

    public enum PrimaryTooltipVisibilityAction
    {
        /// <summary>主详情状态健康或处于合法过渡/锁定/淡出窗口，无需干预。</summary>
        None = 0,
        /// <summary>展示前发现旧节点仍挂在 SequenceProcessor 但已 IsCompleted 或已入池：立即同步归池出队，防止 ShowCardTooltipController 复用后被 TryPool 隐藏。</summary>
        EvictCompletedOrPooledBeforeShow = 1,
        /// <summary>主详情已脱管或归池但缓存引用与当前卡仍粘滞：清空缓存并在原卡仍放大悬浮时重弹一次 ShowTooltips。</summary>
        ClearPooledGhostAndReshow = 2,
        /// <summary>活节点已过淡入窗口但 CanvasHider/RootCanvas 关闭或 CanvasGroup.alpha &lt; 0.9：立即恢复画布与透明度。</summary>
        RestoreHiddenCanvasOrAlpha = 3,
        /// <summary>移动端滑入容器在淡入完成后仍停在屏外（右锚点 anchoredX &gt; -rectWidth * 0.5 或左锚点 anchoredX &lt; +rectWidth * 0.5）：归位到对应侧显示位。</summary>
        SnapOffscreenMobileScrollRect = 4,
    }

    /// <summary>
    /// BUG-97QX：双端统一移动端 Tooltip 展开显示位 X 坐标公式（对齐 21.1 <c>MobileTooltipFadeAnimator.GetShowXPosition</c>）：
    /// - 左锚点（<c>anchorMax.x &lt; 0.5f</c>）：<c>+rectWidth + showOffset</c>（正数）；
    /// - 右锚点（<c>anchorMax.x &gt;= 0.5f</c>）：<c>-rectWidth - showOffset</c>（负数）。
    /// </summary>
    public static float ComputeMobileTooltipShowXPosition(
        float rectWidth,
        bool isLeftAnchored,
        float showOffset = 0f)
    {
        float safeWidth = (float.IsNaN(rectWidth) || float.IsInfinity(rectWidth) || rectWidth < 0f) ? 0f : rectWidth;
        float safeOffset = (float.IsNaN(showOffset) || float.IsInfinity(showOffset)) ? 0f : showOffset;
        return isLeftAnchored ? (safeWidth + safeOffset) : (-safeWidth - safeOffset);
    }

    /// <summary>
    /// BUG-UL5U / BUG-97QX（点击商店物品放大但详情面板不可见 / 左锚点坐标镜像）纯决策真值表（PC / Android 1:1 语义镜像，零 Unity 依赖）：
    /// 统一裁决展示前节点驱逐（Race A）与运行期视觉自愈（Race A 脱管幽灵 + Race B CanvasHider/Alpha/MobileScrollRect 屏外滞留）。
    /// </summary>
    public static PrimaryTooltipVisibilityAction EvaluatePrimaryTooltipVisibilityReconcile(
        bool isBeforeShowEntry,
        bool isCardToCardTransitionActive,
        bool isLocked,
        bool isLegendTrayOnlyMode,
        bool isFadeOutActive,
        bool isFadeInActive,
        bool hasCurrentCardOrData,
        bool isNodeActiveInProcessor,
        bool hasSpawnedNodeComponent,
        bool isNodeCompleted,
        bool isControllerInPool,
        bool pastShowGraceWindow,
        bool isCanvasHiderVisible,
        bool isRootCanvasEnabled,
        float canvasGroupAlpha,
        bool isMobilePlatformMode,
        float mobileScrollRectWidth,
        float mobileScrollRectAnchoredX,
        bool isLeftAnchoredMobileTooltip = false,
        float mobileTooltipShowOffset = 0f)
    {
        _ = mobileTooltipShowOffset;

        if (isCardToCardTransitionActive || isLocked || isLegendTrayOnlyMode)
            return PrimaryTooltipVisibilityAction.None;

        if (isBeforeShowEntry)
        {
            if (isNodeActiveInProcessor && hasSpawnedNodeComponent && (isNodeCompleted || isControllerInPool))
                return PrimaryTooltipVisibilityAction.EvictCompletedOrPooledBeforeShow;
            if (isFadeInActive && !isNodeCompleted && !isControllerInPool)
                return PrimaryTooltipVisibilityAction.None;
            if (hasCurrentCardOrData && (!isNodeActiveInProcessor || isControllerInPool || (!hasSpawnedNodeComponent && pastShowGraceWindow)))
                return PrimaryTooltipVisibilityAction.ClearPooledGhostAndReshow;
            return PrimaryTooltipVisibilityAction.None;
        }

        if (!hasCurrentCardOrData || isFadeOutActive || !pastShowGraceWindow)
            return PrimaryTooltipVisibilityAction.None;

        if (!isNodeActiveInProcessor || !hasSpawnedNodeComponent || isControllerInPool || isNodeCompleted)
            return PrimaryTooltipVisibilityAction.ClearPooledGhostAndReshow;

        if (!isCanvasHiderVisible || !isRootCanvasEnabled)
            return PrimaryTooltipVisibilityAction.RestoreHiddenCanvasOrAlpha;

        if (!isFadeInActive)
        {
            if (!float.IsNaN(canvasGroupAlpha) && canvasGroupAlpha < 0.9f)
                return PrimaryTooltipVisibilityAction.RestoreHiddenCanvasOrAlpha;
            if (isMobilePlatformMode
                && !float.IsNaN(mobileScrollRectWidth) && !float.IsNaN(mobileScrollRectAnchoredX)
                && mobileScrollRectWidth > 10f)
            {
                bool isOffscreen = isLeftAnchoredMobileTooltip
                    ? (mobileScrollRectAnchoredX < mobileScrollRectWidth * 0.5f)
                    : (mobileScrollRectAnchoredX > -mobileScrollRectWidth * 0.5f);
                if (isOffscreen)
                    return PrimaryTooltipVisibilityAction.SnapOffscreenMobileScrollRect;
            }
        }

        return PrimaryTooltipVisibilityAction.None;
    }

    /// <summary>
    /// L3-5 滞后 <c>CardTooltipController.OnFadeOutComplete</c> 拦截真值表（PC / Android 1:1 共用，零 Unity 依赖）：
    /// - 仅当回调对象仍是 <c>TooltipParentComponent._cardTooltipController</c>（天然放行 <c>SecondaryCardTooltipController</c> 与已由 <c>HideCardTooltipController</c> 置空缓存的正常关闭/HideCanvas 路径），
    /// - 且当前确实被新卡接管（<c>CurrentCard != null</c>，或新 <c>fadeInSequence</c> 正在播，或非卡类 <c>CurrentTooltipData != null</c> 且节点仍在 <c>SequenceProcessor</c> 活跃且未 <c>IsCompleted</c>）时才拦截；
    /// - 绝不误拦 <c>OnNodeSequenceCompleted -&gt; StartTooltipFadeOut</c>（此时 <c>CurrentCard == null</c> 且 <c>IsCompleted == true</c>）。
    /// </summary>
    public static bool ShouldBlockStalePrimaryTooltipFadeOutComplete(
        bool isSamePrimaryController,
        bool hasCurrentCard,
        bool isFadeInActive,
        bool hasCurrentTooltipData,
        bool isNodeActiveInProcessor,
        bool isNodeCompleted)
    {
        if (!isSamePrimaryController)
            return false;
        if (hasCurrentCard || isFadeInActive)
            return true;
        return hasCurrentTooltipData && isNodeActiveInProcessor && !isNodeCompleted;
    }

    public enum LevelUpBannerExitAction
    {
        /// <summary>当前仍处于升级态或横幅已关闭，无需处理。</summary>
        None = 0,
        /// <summary>刚离开 LevelUpState 且在退场宽限期内、原版 EndLoop 退场时间线正在播（!shouldLoop && timelinePlaying && !atEnd）：放行自然播完，不打断不误报 LOGW。</summary>
        AllowGracefulOutro = 1,
        /// <summary>非战斗态下原版 EndLoop 已置 !shouldLoop 且时间线已停播或播至尾端（stopped 回调未触发或卡 Hold）：立即静默 ResetLevelUpVisuals 收口，不误报 LOGW。</summary>
        SilentResetStoppedTimeline = 2,
        /// <summary>已进战斗、超过退场宽限仍在播半途、或循环态横幅异常滞留非升级态：强制复位隐藏并记告警。</summary>
        ForceHideAndWarn = 3,
    }

    /// <summary>
    /// 退出 <c>LevelUpState</c> 后 <c>LevelUpVisualController</c> 横幅收口真值表（根治 ChoiceState 0ms 同步误伤退场动画与停播/Hold 尾段时间线残留，PC / Android 1:1 共用）。
    /// </summary>
    public static LevelUpBannerExitAction EvaluateLevelUpBannerExitCleanup(
        bool isInLevelUpState,
        bool isAnyBannerActive,
        bool isCombatOrReplayState,
        bool isWithinExitGraceWindow,
        bool shouldLoop,
        bool isTimelinePlaying,
        bool isTimelineAtOrPastEnd = false)
    {
        if (isInLevelUpState || !isAnyBannerActive)
            return LevelUpBannerExitAction.None;

        if (!isCombatOrReplayState && !shouldLoop)
        {
            if (!isTimelinePlaying || isTimelineAtOrPastEnd)
                return LevelUpBannerExitAction.SilentResetStoppedTimeline;

            if (isWithinExitGraceWindow)
                return LevelUpBannerExitAction.AllowGracefulOutro;
        }

        return LevelUpBannerExitAction.ForceHideAndWarn;
    }

    /// <summary>
    /// BUG-4TA5 详情点空白收起保护真值表（Android Patch178/Detail99 与 PC 对称）：
    /// 原版 21.1 锁定变体面板（<c>CardLockVariantPanel</c> 品质/附魔下拉框）激活、下拉展开、存在嵌套词条弹窗，
    /// 或非英雄/非对手/非野怪卡牌处于原版 <c>IsLocked</c> 锁卡态（由原版全屏 <c>lockModeExitButton</c> 负责点空白退出）时，
    /// 外部点击拦截层必须让位给原版 Unity EventSystem，严禁代调 <c>OnLockExitClicked</c> 误关品质/附魔查看。
    /// </summary>
    public static bool ShouldProtectTooltipFromOutsideTapDismiss(
        bool isHeroOrOpponentOrMonster,
        bool isCardTooltipLocked,
        bool isLockVariantPanelActive,
        bool isLockVariantDropdownOpen,
        bool isNestedTooltipVisible)
    {
        if (isNestedTooltipVisible)
            return true;
        if (isLockVariantDropdownOpen || isLockVariantPanelActive)
            return true;
        if (!isHeroOrOpponentOrMonster && isCardTooltipLocked)
            return true;
        return false;
    }

    public enum PvpTransitionEnterAction
    {
        /// <summary>未处于跳过模式且尚未进入 PVPCombatState，按原版播放 VS 过场。</summary>
        RunVanillaEnter = 0,
        /// <summary>标准模式（不跳过），但进入 VersusScreenEnter 时 AppState 已先行切入 PVPCombatState：放行原版后立即补发一次原版 VersusScreenExit 收尾。</summary>
        RunVanillaEnterThenExit = 1,
        /// <summary>跳过过场模式且全部句柄就绪，但尚未切入 PVPCombatState：立即 HideScreenImmediate + SetLoopedOnce，待状态切换事件触发 Exit。</summary>
        SkipIntroWaitStateChange = 2,
        /// <summary>跳过过场模式且全部句柄就绪，且已处于 PVPCombatState：立即 HideScreenImmediate + SetLoopedOnce + 直接走 Exit 触发 OnVfxComplete（0ms 零卡滞，根治 PvPTimeout8s）。</summary>
        SkipIntroAndCompleteImmediately = 3,
    }

    /// <summary>
    /// <c>SearchOpponentTransition.VersusScreenEnter</c> 入口裁决真值表（根治 <c>GameSimHandler</c> 先 <c>SetState(PVPCombat)</c> 后 <c>BeginPVPTransition</c> 导致的 <c>PvPTimeout8s</c> 8 秒必卡，PC / Android 1:1 共用）。
    /// </summary>
    public static PvpTransitionEnterAction EvaluatePvpTransitionEnter(
        bool skipPvpVsIntro,
        bool hasAllSkipHandles,
        bool isInTransition,
        bool isAlreadyInPvpCombatState,
        bool isExitAlreadyRequested)
    {
        if (skipPvpVsIntro && hasAllSkipHandles)
        {
            return (isInTransition && isAlreadyInPvpCombatState && !isExitAlreadyRequested)
                ? PvpTransitionEnterAction.SkipIntroAndCompleteImmediately
                : PvpTransitionEnterAction.SkipIntroWaitStateChange;
        }

        return (isInTransition && isAlreadyInPvpCombatState && !isExitAlreadyRequested)
            ? PvpTransitionEnterAction.RunVanillaEnterThenExit
            : PvpTransitionEnterAction.RunVanillaEnter;
    }

    public enum LobbySafeSweepAction
    {
        /// <summary>当前无需扫除（未曾进过对局、或上局已扫除完毕）。</summary>
        Noop = 0,
        /// <summary>正处于局内或游戏场景：记入曾进局并重置已扫除标志与稳定帧计数。</summary>
        MarkEnteredRunAndReset = 1,
        /// <summary>处于启动新局/切场/结算/战斗/数据残留过渡态：严禁执行扫除且归零稳定计数，防止清空新局 Data.Run。</summary>
        BlockAndResetStability = 2,
        /// <summary>大厅稳定条件全部满足：允许累加稳定帧计数并触发跨局安全大扫除。</summary>
        AllowStabilityTick = 3,
    }

    /// <summary>
    /// BUG-N07 (BUG-CM2H) 跨局回大厅安全大扫除门控真值表（PC / Android 1:1 共用，零 Unity 依赖）。
    /// </summary>
    public static LobbySafeSweepAction EvaluateCrossRunLobbySafeSweep(
        bool everEnteredRun,
        bool sweepDoneForLastRun,
        bool isInActiveRun,
        bool isGameSceneActiveOrLoaded,
        bool isMainMenuScene,
        bool isLoadingOrTransitioning,
        bool isStartRunOrSpectateAppState,
        bool hasActiveDataRun,
        bool isInEndOfRun,
        bool isCombatSimulating)
    {
        if (isInActiveRun || isGameSceneActiveOrLoaded)
            return LobbySafeSweepAction.MarkEnteredRunAndReset;
        if (!everEnteredRun || sweepDoneForLastRun)
            return LobbySafeSweepAction.Noop;

        // BUG-CM2H 根治：绝不允许 HeroSelect 绕过 hasActiveDataRun，且 StartRunAppState / GameplayLoading / 切场期间一律阻断清场
        if (isStartRunOrSpectateAppState
            || isLoadingOrTransitioning
            || hasActiveDataRun
            || isInEndOfRun
            || isCombatSimulating
            || !isMainMenuScene)
        {
            return LobbySafeSweepAction.BlockAndResetStability;
        }

        return LobbySafeSweepAction.AllowStabilityTick;
    }

    public enum Layer1FifoAction
    {
        /// <summary>直接立即派发。</summary>
        DispatchDirect = 0,
        /// <summary>压入 Layer 1 FIFO 队列串行等待。</summary>
        EnqueueSerialized = 1,
    }

    /// <summary>
    /// BUG-N01 Layer 1 FIFO 网络消息串行化裁决真值表（PC / Android 1:1 共用，零 Unity 依赖）。
    /// </summary>
    public static Layer1FifoAction EvaluateLayer1FifoEnqueue(
        bool isBypassState,
        bool isDispatchingFromQueue,
        bool isQueueNonEmpty,
        bool isHandlerOrTaskBusy,
        bool isBoardSpawnOrPendingRemovalBusy,
        bool isInsideAggregateAfterFirstFrame)
    {
        if (isDispatchingFromQueue || isBypassState)
            return Layer1FifoAction.DispatchDirect;

        // BUG-N01 根治：队列非空、处理器忙、牌桌正在异步建卡/待删、或同一 NetMessageAggregate 第 2+ 帧均必须入队串行让帧
        return (isQueueNonEmpty
                || isHandlerOrTaskBusy
                || isBoardSpawnOrPendingRemovalBusy
                || isInsideAggregateAfterFirstFrame)
            ? Layer1FifoAction.EnqueueSerialized
            : Layer1FifoAction.DispatchDirect;
    }
    /// <summary>
    /// 判定给定 AppState 名称是否为局末结算页（第 7 天胜/负等），防止结算页仍处于 Gameplay 场景时残留军师面板与战斗计时器。
    /// </summary>
    public static bool IsEndOfRunAppStateName(string? appStateName)
    {
        if (string.IsNullOrWhiteSpace(appStateName)) return false;
        return appStateName.IndexOf("EndRunDefeat", StringComparison.OrdinalIgnoreCase) >= 0
            || appStateName.IndexOf("EndRunVictory", StringComparison.OrdinalIgnoreCase) >= 0
            || appStateName.IndexOf("EndOfRun", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 统一裁决当前场景与 AppState 是否处于活跃对局中（排除主大厅、选英雄、空状态与结算页）。
    /// </summary>
    public static bool EvaluateIsActiveInRunState(string? activeScene, string? appStateName)
    {
        if (string.Equals(activeScene, "MainMenuScene", StringComparison.OrdinalIgnoreCase)
            || string.Equals(activeScene, "HeroSelectScene", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (IsEndOfRunAppStateName(appStateName)) return false;
        if (appStateName is "null" or "EmptyState" or "err"
            && !string.Equals(activeScene, "Gameplay", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// BUG-RYJT / BUG-GNLH（21.1 将 <c>ShowAlternate()</c> 迁入 <c>BoardManager.FlipSocketsAndCarpet()</c>）：
    /// 放行活跃 <c>ReplayState</c> 且 <c>IsBoardFlipped == true</c>（含 <c>IsRecapViewOpen || IsReplaying</c>）以及 20.x Recap 态的合法调用，
    /// 仅在真正离态/退出或翻回正面后拦截，杜绝 21.1 回放翻桌空棋盘。
    /// </summary>
    public static bool ShouldAllowBoardDeckShowAlternate(
        bool isInReplayState,
        bool isReplayExitRequested,
        bool isBoardFlipped,
        bool isRecapViewOpen,
        bool isReplaying)
    {
        if (!isInReplayState || isReplayExitRequested)
            return false;
        return isRecapViewOpen || (isBoardFlipped && isReplaying);
    }

    /// <summary>
    /// 21.1 <c>ShowRecapView</c> 并行造卡（<c>_recapCardsBuildTask = BuildRecapCardsAsync()</c> 后立即 <c>FlipBoard()</c>）在途判定真值：
    /// 1) 优先以 21.1 权威 <paramref name="isRecapBuildTaskInFlight"/> 为准；
    /// 2) 21.1 下当 <c>IsRecapViewOpen == true</c> 且造卡任务已结束时自动解锁；
    /// 3) 兼容 20.x（无 <c>_recapCardsBuildTask</c>）沿用 <paramref name="legacyShowRecapInFlight"/> + 超时兜底。
    /// </summary>
    public static bool EvaluateRecapViewLoadingInFlight(
        bool hasRecapBuildTaskField,
        bool isRecapBuildTaskInFlight,
        bool legacyShowRecapInFlight,
        bool isRecapViewOpen,
        float elapsedSec,
        float timeoutSec = 4.5f)
    {
        if (isRecapBuildTaskInFlight)
            return true;
        if (!legacyShowRecapInFlight)
            return false;
        if (hasRecapBuildTaskField && isRecapViewOpen)
            return false;
        if (!float.IsNaN(elapsedSec) && !float.IsInfinity(elapsedSec) && elapsedSec > timeoutSec)
            return false;
        return true;
    }

    /// <summary>
    /// 21.1 <c>VOPlayer</c> 已内置 <c>PlayVOWhenLoaded</c> + <c>SoundManager.LoadVOBankAsync</c>，
    /// 且 <c>LateCardAudioLoad</c> 静态→实例字段、<c>AddBank</c> 4→3 参；仅在 20.x 特征全部吻合时启用旧同步 VO 拦截。
    /// </summary>
    public static bool ShouldEnableLegacy20xVoSyncGuard(
        bool hasLateCardAudioLoadField,
        bool isLateCardAudioLoadStatic,
        bool hasVanillaLoadVoBankAsync,
        bool hasVanillaPlayVoWhenLoaded,
        int soundManagerAddBankParamCount)
    {
        if (!hasLateCardAudioLoadField || !isLateCardAudioLoadStatic)
            return false;
        if (hasVanillaLoadVoBankAsync || hasVanillaPlayVoWhenLoaded)
            return false;
        return soundManagerAddBankParamCount == 4;
    }

    /// <summary>
    /// 21.1 <c>CardGemGroupBase</c> 原生多排布局让权真值：
    /// 当预制体已开启 <c>_useMultiRowLayout</c> 且原版已排多排（<c>HasMultipleGemRows</c>）或当前宝石数处于原版覆盖规则范围内时，
    /// 直接让权，防止覆写原版 <c>ArrangeGemsMultiRow</c> 与 <c>BottomRowZOffset</c>。
    /// </summary>
    public static bool ShouldYieldToVanillaMultiRowGemLayout(
        bool useMultiRowLayout,
        bool hasMultipleGemRows,
        bool hasSmallCardRowRules,
        bool matchesSmallCardRowRule,
        int slotWidth,
        int visibleGemCount)
    {
        if (!useMultiRowLayout)
            return false;
        if (hasMultipleGemRows)
            return true;
        if (hasSmallCardRowRules)
        {
            if (slotWidth <= 1)
                return matchesSmallCardRowRule || visibleGemCount <= 3;
            return false;
        }
        if (slotWidth <= 1 && visibleGemCount >= 3)
            return true;
        if (slotWidth == 2 && visibleGemCount >= 5)
            return true;
        return false;
    }

    /// <summary>
    /// #6595 选卡/快捷刷新权威排序比较器：
    /// 优先按服务端权威 <c>SelectionSet</c> 索引升序排布，仅在双方均不在 <c>SelectionSet</c> 时回退本地 X 坐标与 InstanceId。
    /// </summary>
    public static int CompareChoiceEntriesBySelectionSetOrder(
        int selectionIndexA,
        int selectionIndexB,
        float localPosXA,
        float localPosXB,
        string? instanceIdA,
        string? instanceIdB)
    {
        bool aInSel = selectionIndexA >= 0;
        bool bInSel = selectionIndexB >= 0;
        if (aInSel && bInSel)
        {
            int selCmp = selectionIndexA.CompareTo(selectionIndexB);
            if (selCmp != 0) return selCmp;
        }
        else if (aInSel != bInSel)
        {
            return aInSel ? -1 : 1;
        }

        int posCmp = localPosXA.CompareTo(localPosXB);
        if (posCmp != 0) return posCmp;
        return string.CompareOrdinal(instanceIdA ?? string.Empty, instanceIdB ?? string.Empty);
    }

    /// <summary>
    /// 21.1 <c>LegendRenderer.RenderLegend</c> 副卡图例清理门控：
    /// 仅当走主卡托盘分支（<c>DisplayMode.SecondaryUpgradeTooltip</c>）时才清空副卡自身 <c>_tray</c>，绝不误清非升级副卡图例。
    /// </summary>
    public static bool ShouldClearSecondaryLegendTrayAfterRender(
        bool hasPrimaryTooltipController,
        bool hasPrimaryLegendTray,
        bool keywordLegendEnabled,
        bool isSecondaryUpgradeDisplayMode)
    {
        return hasPrimaryTooltipController
            && hasPrimaryLegendTray
            && keywordLegendEnabled
            && isSecondaryUpgradeDisplayMode;
    }

    /// <summary>
    /// 21.1 <c>LoadBoardStatePresentation</c> 常规同步去噪判定：
    /// 常规 <c>ChoiceState</c>/<c>CombatState</c> 同步且无任何脏 SO / 活呈现 / 加载中时直接静默放行，不打假告警不扫全场景。
    /// </summary>
    public static bool ShouldShortCircuitLoadBoardStatePresentation(
        bool noEncounter,
        bool inHardNonPresentationState,
        bool staleSoMismatch,
        bool stalePedestalSoOutsidePedestal,
        bool hasDirtyEncounterSo,
        bool hasLiveBoardStatePresentation,
        bool isBoardStatePresentationLoading)
    {
        if (!(noEncounter || inHardNonPresentationState || staleSoMismatch || stalePedestalSoOutsidePedestal))
            return false;
        if (!hasDirtyEncounterSo && !hasLiveBoardStatePresentation && !isBoardStatePresentationLoading
            && !staleSoMismatch && !stalePedestalSoOutsidePedestal)
            return false;
        return true;
    }

    /// <summary>
    /// 21.1 锦标赛观战追帧保护：原版 <c>ShouldFastForward()</c> 因 <c>IsObservedFightBehindWatchedPlayer()</c> 返回 true 时直接尊重。
    /// </summary>
    public static bool ShouldRespectVanillaFastForwardCatchUp(
        bool vanillaResult,
        bool isObservedFightBehindWatchedPlayer)
    {
        return vanillaResult && isObservedFightBehindWatchedPlayer;
    }

    /// <summary>
    /// 21.1 <c>EncounterPickerMapController</c> 看门狗退场防误杀真值表（PC / Android 对称）：
    /// 21.1 原生已补齐 <c>CompleteExit()</c> / <c>CancelHideToken()</c> / 10s 超时收口；
    /// 当存在正常播放中的退场 Director（<paramref name="hasAnyLivePlayingExitDirector"/> == true）时，
    /// 严禁在旧 1.5s/2.0s 窗口误判假死锁刷 <c>PICKER_DEADLOCK_BROKEN</c>，仅在真正停播卡死或超过 8s 安全硬上限时自愈。
    /// </summary>
    public static bool ShouldTriggerEncounterPickerDeadlockSelfHeal(
        bool hasNativeCompleteExit21,
        bool hasAnyLivePlayingExitDirector,
        double elapsedSec,
        double legacyThresholdSec,
        double playingHardCapSec = 8.0)
    {
        if (double.IsNaN(elapsedSec) || double.IsInfinity(elapsedSec) || elapsedSec < 0.0)
            return false;
        double baseThreshold = (double.IsNaN(legacyThresholdSec) || double.IsInfinity(legacyThresholdSec) || legacyThresholdSec <= 0.0)
            ? 1.5
            : legacyThresholdSec;
        if (hasNativeCompleteExit21 && hasAnyLivePlayingExitDirector)
        {
            double cap = (double.IsNaN(playingHardCapSec) || double.IsInfinity(playingHardCapSec) || playingHardCapSec < baseThreshold)
                ? Math.Max(baseThreshold, 8.0)
                : playingHardCapSec;
            return elapsedSec >= cap;
        }
        return elapsedSec >= baseThreshold;
    }
#nullable restore
}
