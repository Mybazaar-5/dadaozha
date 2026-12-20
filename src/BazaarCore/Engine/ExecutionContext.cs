using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Engine;

public enum RuleScope
{
    OutOfCombat,
    InCombat
}

public enum DurationTarget
{
    Permanent,
    Combat,
    Hour,
    Day
}

/// <summary>
/// 共享于同一次规则执行链路的当前能力/动作标识（跨 WithCards 复制引用）。
/// </summary>
public sealed class ActiveExecutionState
{
    public string? AbilityId { get; set; }
    /// <summary>D1-P1-09：当前正在执行的 AbilityDefinition 对象引用（供附魔隔离域零碰撞判定）。</summary>
    public AbilityDefinition? Ability { get; set; }
    public string? ActionType { get; set; }
    /// <summary>引起当前反应/能力执行的真实触发源卡牌实例 ID（P1-08，用于 CombatEvent.TriggerSourceCardInstanceId 精确透传）。</summary>
    public string? TriggerSourceCardInstanceId { get; set; }
    /// <summary>
    /// 仅在匹配 Disabled/BeforeDestroyed/Repaired 触发器及销毁变形目标求值期间临时放行已禁用卡，避免篡改 CardInstance.IsDisabled 状态。
    /// </summary>
    public bool IncludeDisabledTargets { get; set; }
    /// <summary>当前正在执行 TTriggerOnCardFired 施放的源卡牌（供 P0-05 单次施放原子暴击判定）。</summary>
    public CardInstance? CurrentCastCard { get; set; }
    /// <summary>标识当前是否正处于 CurrentCastCard 的 TTriggerOnCardFired 动作执行帧内（避免被动响应串用施放暴击态）。</summary>
    public bool InCardFiredExecution { get; set; }
    /// <summary>当前单次施放已掷出的共享暴击结果（同次施放全部可暴击动作共享 1 次 Roll）。</summary>
    public bool? CurrentCastCritRoll { get; set; }
    /// <summary>当前单次施放是否至少有 1 个可暴击动作实际暴击生效（整次施放循环末尾仅派发 1 次 TTriggerOnCardCritted）。</summary>
    public bool CurrentCastDidCrit { get; set; }
    /// <summary>同一顶层触发/施放链共享的执行上下文 ID（P2-10，用于 CombatSimEventEffectExecuted/AuraExecuted 因果链聚合）。</summary>
    public string? ExecutionContextId { get; set; }
    /// <summary>D1-P1-15：非 CardFired（如 CanCrit 隐藏标签卡多动作链）同次执行内暴击去重状态。</summary>
    public string? LastNonCastCritExecId { get; set; }
    public CardInstance? LastNonCastCritCard { get; set; }
    /// <summary>S21 TActionGameForceTrigger 递归深度保护计数器。</summary>
    public int ForceTriggerDepth { get; set; }
}

/// <summary>
/// P0-01：TActionGameDealCards 强类型发牌载荷，完整透传解析后的 SelectionContextRules 与原始 RuleNode 兼容视图。
/// </summary>
public sealed record DealtCardsPayload(
    List<CardInstance> Cards,
    string SpawnMode,
    SelectionRulesData? SelectionContextRules,
    RuleNode? RawSelectionContextRules = null);

/// <summary>
/// 统一规则执行与求值上下文，同时兼容局内事件（商店/事件/卖牌/升级）和战斗即时结算。
/// </summary>
public sealed class RuleExecutionContext
{
    public GameDataRepository Repo => _repo;
    public RuleScope Scope => _scope;
    public PlayerState SelfPlayer => _selfPlayer;
    public PlayerState? OpponentPlayer => _opponentPlayer;
    public Random Rng => _rng;

    private GameDataRepository _repo = null!;
    private RuleScope _scope;
    private PlayerState _selfPlayer = null!;
    private PlayerState? _opponentPlayer;
    private Random _rng = null!;
    private string _localPlayerId = "player";

    /// <summary>标识本地玩家 ID，用于区分 TTargetPlayerAbsolute（始终指向本地玩家）。</summary>
    public string LocalPlayerId
    {
        get => _localPlayerId;
        init => _localPlayerId = value;
    }

    /// <summary>光环/测试注入的沙暴状态显式覆盖（替代高频 ConditionalWeakTable + StrongBox 分配）。</summary>
    internal bool? SandstormActiveOverride { get; set; }

    /// <summary>卡牌归属快表条目（Section: 0=Hand, 1=Stash, 2=Skills, 3=SocketEffects, 4=PlayerEffects）。</summary>
    internal readonly record struct CardOwnerLocation(PlayerState Owner, byte Section);

    /// <summary>可选 O(1) 卡牌归属与容器快表（由 AuraEngine/CombatSimulator 在拓扑稳定期内维护，消除 TargetResolver 对 100+ 技能的 O(S) 线性扫描）。</summary>
    internal Dictionary<CardInstance, CardOwnerLocation>? CardOwnerMap { get; set; }

    public int CurrentDay { get; set; } = 1;
    public int CurrentHour { get; set; } = 1;
    public int TimeMs { get; set; }
    public string CombatType { get; set; } = "PVP";
    public string PlayMode { get; set; } = "Unranked";
    public string? CurrentEncounterId { get; set; }
    /// <summary>D1-P1-06：本局已访问遭遇模板 ID 集合（供 TRunConditionalHasVisitedEncounter 跨局外/光环/商店统一求值）。</summary>
    public IReadOnlyCollection<string>? VisitedEncounterIds { get; set; }

    public CardInstance? SelfCard { get; set; }
    public CardInstance? TriggerSourceCard { get; set; }
    public CardInstance? TriggerTargetCard { get; set; }
    /// <summary>逐目标动作/光环求值时的当前目标卡（供 P0-06 Target == null 节点及嵌套 Modifier.Value 自动解析）。</summary>
    public CardInstance? CurrentTargetCard { get; set; }
    public double LastAttributeChangeDelta { get; set; }
    public bool IsFusionUpgrade { get; set; }
    public IReadOnlyList<CardInstance>? SelectionCards { get; set; }
    internal IReadOnlyList<CardInstance>? ExtremeCandidatePool { get; set; }
    /// <summary>可选战斗突变全局暴击率加成（如 crit_overload +50%）。</summary>
    public int CombatBonusCritChance { get; set; }
    /// <summary>可选战斗突变暴击倍率覆盖百分比（如 crit_overload 275%）。</summary>
    public int? CombatCritPercentMultiplierOverride { get; set; }
    /// <summary>可选流派位掩码解析器（未显式传参时由 SpawnQueryEngine 自动继承流派倾向加权）。</summary>
    public Func<string, ulong>? ArchetypeResolver { get; set; }
    /// <summary>可选自定义规则集（未显式传参时由 SpawnQueryEngine 自动继承高阶概率与流派倍率）。</summary>
    public CustomRunRuleSet? CustomRules { get; set; }
    public ActiveExecutionState ActiveExecution { get; set; } = new();

    // 供局外商店/发牌动作回调钩子
    public Action<List<CardInstance>, string>? OnDealCardsToSelection { get; set; }
    /// <summary>P0-01：强类型发牌回调（优先于 OnDealCardsToSelection 触发，完整透传 SelectionContextRules）。</summary>
    public Action<DealtCardsPayload>? OnDealCardsToSelectionWithRules { get; set; }
    public Action<string>? OnRerollEncounter { get; set; }
    /// <summary>带可选 SpawnCount 覆盖的重掷回调（P1-17，优先于 OnRerollEncounter 触发以保留刷新槽位数语义）。</summary>
    public Action<string, int?>? OnRerollEncounterWithCount { get; set; }
    public Action? OnExitSelection { get; set; }

    // 战斗日志与规则变更回调
    public Action<CombatEvent>? EmitCombatEvent { get; set; }
    /// <summary>海克斯 #45 末发必暴：消耗目标物品下一次装填额外 +1 加成。</summary>
    public Func<CardInstance, int>? OnConsumeExtraReloadAmount { get; set; }
    public Action<string, PlayerState, PlayerState, CardInstance?>? OnCardTriggeredEvent { get; set; }
    /// <summary>
    /// 精确战斗/局外触发事件回调（依次为 eventType, actorPlayer, sourceCard, targetCard, subjectPlayer, attrChanged, prevVal, curVal）。
    /// </summary>
    public Action<string, PlayerState, CardInstance?, CardInstance?, PlayerState?, string?, double, double>? OnDetailedTriggeredEvent { get; set; }
    public Action<PlayerState, int, bool, CardInstance?>? OnDamageApplied { get; set; }
    public Action<PlayerState, int, CardInstance?>? OnShieldApplied { get; set; }
    /// <summary>带暴击标记的护盾施加回调（P1-07；优先于 3 参 OnShieldApplied 调用，向后兼容既有绑定）。</summary>
    public Action<PlayerState, int, bool, CardInstance?>? OnShieldAppliedWithCrit { get; set; }
    public Action<PlayerState, int, CardInstance?>? OnBurnApplied { get; set; }
    /// <summary>D1-P1-15：带暴击标记的灼烧施加回调（优先于 3 参 OnBurnApplied 触发）。</summary>
    public Action<PlayerState, int, bool, CardInstance?>? OnBurnAppliedWithCrit { get; set; }
    public Action<PlayerState, int, CardInstance?>? OnPoisonApplied { get; set; }
    /// <summary>D1-P1-15：带暴击标记的剧毒施加回调（优先于 3 参 OnPoisonApplied 触发）。</summary>
    public Action<PlayerState, int, bool, CardInstance?>? OnPoisonAppliedWithCrit { get; set; }
    public Action<PlayerState, int, CardInstance?>? OnHealApplied { get; set; }
    /// <summary>带暴击标记的治疗施加回调（P1-07；优先于 3 参 OnHealApplied 调用，向后兼容既有绑定）。</summary>
    public Action<PlayerState, int, bool, CardInstance?>? OnHealAppliedWithCrit { get; set; }
    /// <summary>D1-P1-15：复活治疗专用回调（先清零目标残余 overkill 再按统一治疗管线保底恢复 >= 1 HP，事件与血量 100% 一致）。</summary>
    public Action<PlayerState, int, bool, CardInstance?>? OnReviveHealApplied { get; set; }
    public Action<PlayerState, int, CardInstance?, DurationTarget>? OnRegenApplied { get; set; }
    /// <summary>D1-P1-15：带暴击标记的再生施加回调（优先于 4 参 OnRegenApplied 触发）。</summary>
    public Action<PlayerState, int, bool, CardInstance?, DurationTarget>? OnRegenAppliedWithCrit { get; set; }
    public Action<CardInstance, int, CardInstance?>? OnHasteApplied { get; set; }
    public Action<CardInstance, int, CardInstance?>? OnSlowApplied { get; set; }
    public Action<CardInstance, int, CardInstance?>? OnFreezeApplied { get; set; }
    public Action<CardInstance, int, CardInstance?>? OnChargeApplied { get; set; }
    public Action<CardInstance, string, double>? OnActionCostSpent { get; set; }
    public Action<CardInstance, CardInstance?>? OnForceUseRequested { get; set; }
    /// <summary>S21 TActionGameForceTrigger 回调（参数：targetPlayer, triggerNode, sourceCard），将指定触发器定向派发到目标玩家侧。</summary>
    public Action<PlayerState, RuleNode, CardInstance>? OnForceTriggerRequested { get; set; }
    public Action? OnBeginSandstormRequested { get; set; }
    public Action<CardInstance>? OnQuestCompleted { get; set; }
    public Action<CardInstance, string, double, double, double>? OnQuestUpdated { get; set; }
    public Action<CardInstance, string, string, double, int>? OnTimedCardAttributeModifierApplied { get; set; }
    public Action<PlayerState, string, string, double, int>? OnTimedPlayerAttributeModifierApplied { get; set; }
    /// <summary>D1-P1-07：携带唯一 tokenId 的限时卡牌属性修饰回调（供 CombatSimulator 到期零除法精准摘除）。</summary>
    public Action<CardInstance, string, string, double, int, int>? OnTimedCardAttributeModifierWithTokenApplied { get; set; }
    /// <summary>D1-P1-07：携带唯一 tokenId 的限时玩家属性修饰回调。</summary>
    public Action<PlayerState, string, string, double, int, int>? OnTimedPlayerAttributeModifierWithTokenApplied { get; set; }
    public Action<PlayerState, CardInstance>? OnCardSpawned { get; set; }
    public Action<PlayerState, CardInstance, CardInstance>? OnCardTransformed { get; set; }
    /// <summary>
    /// 批量变形完成回调（P1-10，参数：owner, originalCard, replacements, isTemporary, timedDurationMs, originalSection, originalSlot）。
    /// 用于登记 UntilEndOfCombat 临时变形供战后还原，以及登记战内限时变形到期还原。
    /// </summary>
    public Action<PlayerState, CardInstance, List<CardInstance>, bool, int?, string, int>? OnCardTransformBatch { get; set; }
    public Action<PlayerState, CardInstance>? OnCardDestroyed { get; set; }
    public Action<PlayerState, CardInstance>? OnCardUpgraded { get; set; }
    public Action<PlayerState, CardInstance>? OnCardEnchanted { get; set; }
    /// <summary>D1-P1-11：统一棋盘/卡牌结构拓扑变更回调（附魔/移除附魔/升级/变形/毁坏/修复/任务解锁后同步刷触发索引与光环）。</summary>
    public Action<PlayerState, CardInstance>? OnBoardTopologyChanged { get; set; }
    /// <summary>
    /// V14 通用卡牌状态变更事前拦截回调（参数：targetCard, sourceCard, changeKind[Disable/Destroy/Repair/Transform], reason）。
    /// 返回 false 表示拦截并取消该次状态变更（例如拦截对不可复原卡牌的 Repair）。
    /// </summary>
    public Func<CardInstance, CardInstance?, string, string?, bool>? OnBeforeCardStateChange { get; set; }

    /// <summary>
    /// 可选未知规则节点遥测回调（依次传入分类 "TAction"/"TAuraAction"/"TTrigger" 与具体 $type 名称）；未设置时零开销。
    /// </summary>
    public Action<string, string>? OnUnknownRuleType { get; set; }

    [ThreadStatic]
    private static Action<string, string>? t_unknownRuleTypeObserver;

    /// <summary>判断当前线程是否启用了未知规则类型遥测观察器（用于热路径零开销门控）。</summary>
    public static bool HasUnknownRuleTypeObserver => t_unknownRuleTypeObserver != null;

    /// <summary>在当前线程作用域内启用未知 $type 遥测回调，Dispose 时自动恢复先前观察器。</summary>
    public static IDisposable BeginUnknownRuleTypeScope(Action<string, string> observer)
    {
        var previous = t_unknownRuleTypeObserver;
        t_unknownRuleTypeObserver = observer;
        return new UnknownRuleTypeScopeGuard(previous);
    }

    internal static void NotifyUnknownRuleType(RuleExecutionContext? ctx, string category, string? typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return;
        ctx?.OnUnknownRuleType?.Invoke(category, typeName);
        t_unknownRuleTypeObserver?.Invoke(category, typeName);
    }

    private sealed class UnknownRuleTypeScopeGuard(Action<string, string>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            t_unknownRuleTypeObserver = previous;
        }
    }

    public RuleExecutionContext(
        GameDataRepository repo,
        RuleScope scope,
        PlayerState selfPlayer,
        PlayerState? opponentPlayer = null,
        Random? rng = null)
    {
        _repo = repo;
        _scope = scope;
        _selfPlayer = selfPlayer;
        _opponentPlayer = opponentPlayer;
        _rng = rng ?? new Random(12345);
        CurrentDay = selfPlayer.Day;
        CurrentHour = selfPlayer.Hour;
    }

    private RuleExecutionContext() { }

    /// <summary>创建专供 AuraEngine 线程局部缓冲池复用的空壳上下文（仅在 ResetForAuraPass 后使用，Release 前清空全部引用防泄漏）。</summary>
    internal static RuleExecutionContext CreatePoolableForAura() => new();

    /// <summary>光环引擎单条真随机节点求值期间临时切换独立确定性 RNG，严禁推进/污染主战斗 RNG。</summary>
    internal Random SwapRngForAura(Random replacement)
    {
        var prev = _rng;
        _rng = replacement;
        return prev;
    }

    /// <summary>在 AuraEngine 单 Pass 前原位重置全部上下文字段，消除每 Pass 的 RuleExecutionContext + ActiveExecutionState 堆分配。</summary>
    internal void ResetForAuraPass(
        GameDataRepository repo,
        RuleScope scope,
        PlayerState selfPlayer,
        PlayerState? opponentPlayer,
        Random rng,
        string localPlayerId,
        int day,
        int hour,
        int timeMs,
        string? currentEncounterId,
        IReadOnlyCollection<string>? visitedEncounters,
        IReadOnlyList<CardInstance>? selectionCards,
        bool? sandstormActive)
    {
        _repo = repo;
        _scope = scope;
        _selfPlayer = selfPlayer;
        _opponentPlayer = opponentPlayer;
        _rng = rng;
        _localPlayerId = localPlayerId;
        CurrentDay = day;
        CurrentHour = hour;
        TimeMs = timeMs;
        CombatType = "PVP";
        PlayMode = "Unranked";
        CurrentEncounterId = currentEncounterId;
        VisitedEncounterIds = visitedEncounters;
        SelfCard = null;
        TriggerSourceCard = null;
        TriggerTargetCard = null;
        CurrentTargetCard = null;
        LastAttributeChangeDelta = 0;
        IsFusionUpgrade = false;
        SelectionCards = selectionCards;
        ExtremeCandidatePool = null;
        CombatBonusCritChance = 0;
        CombatCritPercentMultiplierOverride = null;
        ArchetypeResolver = null;
        CustomRules = null;
        SandstormActiveOverride = sandstormActive;

        var ae = ActiveExecution;
        ae.AbilityId = null;
        ae.Ability = null;
        ae.ActionType = null;
        ae.TriggerSourceCardInstanceId = null;
        ae.IncludeDisabledTargets = false;
        ae.CurrentCastCard = null;
        ae.InCardFiredExecution = false;
        ae.CurrentCastCritRoll = null;
        ae.CurrentCastDidCrit = false;
        ae.ExecutionContextId = null;
        ae.LastNonCastCritExecId = null;
        ae.LastNonCastCritCard = null;
        ae.ForceTriggerDepth = 0;
    }

    /// <summary>释放池化上下文持有的所有对象引用，避免线程闲置时滞留对局/仓库/卡牌实例。</summary>
    internal void ClearReferencesForPool()
    {
        _repo = null!;
        _selfPlayer = null!;
        _opponentPlayer = null;
        _rng = null!;
        _localPlayerId = "player";
        CurrentEncounterId = null;
        VisitedEncounterIds = null;
        SelfCard = null;
        TriggerSourceCard = null;
        TriggerTargetCard = null;
        CurrentTargetCard = null;
        SelectionCards = null;
        ExtremeCandidatePool = null;
        ArchetypeResolver = null;
        CustomRules = null;
        SandstormActiveOverride = null;
        CardOwnerMap = null;
    }

    public RuleExecutionContext WithCards(CardInstance? selfCard, CardInstance? sourceCard = null, CardInstance? targetCard = null)
    {
        return new RuleExecutionContext(Repo, Scope, SelfPlayer, OpponentPlayer, Rng)
        {
            LocalPlayerId = LocalPlayerId,
            CurrentDay = CurrentDay,
            CurrentHour = CurrentHour,
            TimeMs = TimeMs,
            CombatType = CombatType,
            PlayMode = PlayMode,
            CurrentEncounterId = CurrentEncounterId,
            VisitedEncounterIds = VisitedEncounterIds,
            SelfCard = selfCard,
            TriggerSourceCard = sourceCard ?? TriggerSourceCard,
            TriggerTargetCard = targetCard ?? TriggerTargetCard,
            CurrentTargetCard = CurrentTargetCard,
            LastAttributeChangeDelta = LastAttributeChangeDelta,
            IsFusionUpgrade = IsFusionUpgrade,
            SelectionCards = SelectionCards,
            ExtremeCandidatePool = ExtremeCandidatePool,
            CombatBonusCritChance = CombatBonusCritChance,
            CombatCritPercentMultiplierOverride = CombatCritPercentMultiplierOverride,
            ArchetypeResolver = ArchetypeResolver,
            CustomRules = CustomRules,
            SandstormActiveOverride = SandstormActiveOverride,
            CardOwnerMap = CardOwnerMap,
            ActiveExecution = ActiveExecution,
            OnDealCardsToSelection = OnDealCardsToSelection,
            OnDealCardsToSelectionWithRules = OnDealCardsToSelectionWithRules,
            OnRerollEncounter = OnRerollEncounter,
            OnRerollEncounterWithCount = OnRerollEncounterWithCount,
            OnExitSelection = OnExitSelection,
            EmitCombatEvent = EmitCombatEvent,
            OnCardTriggeredEvent = OnCardTriggeredEvent,
            OnDetailedTriggeredEvent = OnDetailedTriggeredEvent,
            OnDamageApplied = OnDamageApplied,
            OnShieldApplied = OnShieldApplied,
            OnShieldAppliedWithCrit = OnShieldAppliedWithCrit,
            OnBurnApplied = OnBurnApplied,
            OnBurnAppliedWithCrit = OnBurnAppliedWithCrit,
            OnPoisonApplied = OnPoisonApplied,
            OnPoisonAppliedWithCrit = OnPoisonAppliedWithCrit,
            OnHealApplied = OnHealApplied,
            OnHealAppliedWithCrit = OnHealAppliedWithCrit,
            OnReviveHealApplied = OnReviveHealApplied,
            OnRegenApplied = OnRegenApplied,
            OnRegenAppliedWithCrit = OnRegenAppliedWithCrit,
            OnHasteApplied = OnHasteApplied,
            OnSlowApplied = OnSlowApplied,
            OnFreezeApplied = OnFreezeApplied,
            OnChargeApplied = OnChargeApplied,
            OnActionCostSpent = OnActionCostSpent,
            OnForceUseRequested = OnForceUseRequested,
            OnForceTriggerRequested = OnForceTriggerRequested,
            OnBeginSandstormRequested = OnBeginSandstormRequested,
            OnQuestCompleted = OnQuestCompleted,
            OnQuestUpdated = OnQuestUpdated,
            OnTimedCardAttributeModifierApplied = OnTimedCardAttributeModifierApplied,
            OnTimedPlayerAttributeModifierApplied = OnTimedPlayerAttributeModifierApplied,
            OnTimedCardAttributeModifierWithTokenApplied = OnTimedCardAttributeModifierWithTokenApplied,
            OnTimedPlayerAttributeModifierWithTokenApplied = OnTimedPlayerAttributeModifierWithTokenApplied,
            OnCardSpawned = OnCardSpawned,
            OnCardTransformed = OnCardTransformed,
            OnCardTransformBatch = OnCardTransformBatch,
            OnCardDestroyed = OnCardDestroyed,
            OnCardUpgraded = OnCardUpgraded,
            OnCardEnchanted = OnCardEnchanted,
            OnBoardTopologyChanged = OnBoardTopologyChanged,
            OnBeforeCardStateChange = OnBeforeCardStateChange,
            OnUnknownRuleType = OnUnknownRuleType
        };
    }
}
