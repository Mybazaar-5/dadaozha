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
#nullable restore
}
