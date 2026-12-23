using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarGameShared.TempoNet.Responses;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Planner;
using BazaarServer.Protocol;
using BazaarServer.Reports;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using BazaarServer.Tournament;

namespace BazaarServer.Game;

/// <summary>
/// 完整单局服务端引擎（V4 总装版）：
///   · 多英雄官方多样化开局 → Choice 选遭遇 → Encounter 商人/奇遇步/基座 → Hour 3 野怪 PvE → Hour 6 真实 PvP 镜像池
///   · 全生命周期装配 OutOfCombatController（买卖/消耗品先触发再移除/拖拽摆盘光环实时刷新/基座/过小时与过天清理派发/进出遭遇/战后含 opponent 触发）
///   · 接入 EncounterStepEngine（分支校验/扣费/发卡/强化/变形/NextEncounterOnSelection 多步链式跳转与奇遇触发战斗）
///   · 接入 SuspendedStates 局外中断压栈恢复（绝不吞掉当前小时商店或当前小时 Choice）
///   · 接入 CombatSimulator.SyncPermanentChangesBack 战后永久回写、野怪 RewardVictory 全池掉落与战败按伤比例折算跳币
/// </summary>
public sealed class RunEngine
{
    private readonly RunState _run;
    private CardPool _pool;
    private ShopEngine _shop;
    private EncounterStepEngine _stepEngine;
    private List<Data.MonsterTemplate> _monsters;
    private readonly LevelUpTable _levelUps;
    private readonly GameModeConfig _mode;
    private GameDataRepository _repo;
    private readonly PvpGhostPool _ghosts;
    private CardArchetypeIndex? _archetypeIndex;
    private readonly PlayerRuleStore? _playerRules;
    private readonly LobbyStore? _lobbies;
    private readonly SessionStore? _sessions;
    private readonly ITournamentPvpCoordinator? _pvpCoordinator;
    private readonly ISocialAndReplaySink? _socialSink;
    private readonly AccountStore? _accounts;
    private readonly ChallengeService? _challenges;
    private readonly Persistence? _db;
    /// <summary>W1-A P0-17 接缝：局级不可变 Mod 运行时上下文（非 null 时透传至 CombatSimulator 彻底隔离全局静态 ModRuntimeHooks）。</summary>
    private BazaarCore.Mods.ModRuntimeContext? _modRuntimeContext;
    /// <summary>P0-26 / P0-30 / P0-22：可选的服务端 Mod 宿主、单局 Mod 上下文与局级视觉绑定映射（保持全量历史单测构造零破损）。</summary>
    private readonly BazaarServer.Mods.ServerModHost? _modHost;
    private BazaarServer.Mods.ServerModHost.RunModContext? _runModContext;
    private IReadOnlyDictionary<string, BazaarCore.Mods.CustomCardVisualBinding>? _runVisualBindings;
    private readonly DateTimeOffset _engineAttachedAtUtc = DateTimeOffset.UtcNow;
    private readonly RunRandom _rr;
    private Random _rng => _rr.Main;

    /// <summary>供不经过 Handle 直接推进对局并保存快照的入口（如锦标赛托管推进）同步随机数检查点。</summary>
    public void CheckpointRandom() => _rr.Checkpoint();

    // 玩家局外限时属性层（UntilEndOfHour / UntilEndOfDay），直接绑定 RunState 以便无损快照持久化
    private readonly Dictionary<string, double> _playerHourAdd;
    private readonly Dictionary<string, double> _playerHourMult;
    private readonly Dictionary<string, double> _playerDayAdd;
    private readonly Dictionary<string, double> _playerDayMult;

    private static readonly bool BoardAuditConsoleEnabled =
        string.Equals(Environment.GetEnvironmentVariable("BAZAAR_BOARD_AUDIT_LOG"), "1", StringComparison.Ordinal);

    private bool _runEnded;
    private int _attrChangeDispatchDepth;
    /// <summary>P0-14：记录当前单条命令内是否经 ActivateEncounterCard 内部合成了全新顶栏遭遇实体，供 Handle 收口附加尾部 GameStateSync。</summary>
    private bool _synthesizedEncounterCardThisCommand;
    /// <summary>S-P1-1 / S-P1-2：记录当前单条命令内是否触发了同包解锁槽位+发卡或衍生/变形邻卡挤位，需在 Handle 收口附加尾部 GameStateSync。</summary>
    private bool _needsTailStateSyncThisCommand;
    /// <summary>B35：经验/直接升级回调期间优先使用的升级前已解锁手牌掩码，避免新产卡（如摇钱树零钱）优先落入刚解锁槽位在无尾同步的 CombatDespawnSim 中被客户端旧掩码拒放。</summary>
    private ushort? _preLevelUnlockHandMask;
    private Data.MonsterTemplate? _lastCombatMonster;
    private readonly List<string> _boardAuditLogs = new();
    /// <summary>P0-19（合流胶水 #6）：本场战斗内经 CombatSimConverter 运行期变形新出现的自定义逻辑模板 ID 集合，供战报视觉绑定打包采集。</summary>
    private readonly HashSet<string> _combatTransientCustomCardIds = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>由 HTTP 端点按会话开启：将战报压缩落库与 faced 镜像保存延迟到响应写回客户端之后异步执行；默认 false 保持单测同步语义。</summary>
    public bool DeferPostResponsePersistence { get; set; }
    private List<Action>? _pendingDeferredPostResponseActions;

    private void EnqueueDeferredPostResponseAction(Action action)
    {
        (_pendingDeferredPostResponseActions ??= new List<Action>(2)).Add(action);
    }

    /// <summary>P1-37：直接代理 RunState.StartSelectionDone，作为唯一持久化真相。</summary>
    public bool StartSelectionDone
    {
        get => _run.StartSelectionDone;
        private set => _run.StartSelectionDone = value;
    }
    public IReadOnlyList<string> BoardAuditLogs => _boardAuditLogs;
    public RunState State => _run;
    /// <summary>本局活跃的核心数据仓库（包含本局生效的全局/社区/按房隔离 Mod）。</summary>
    public GameDataRepository ActiveRepository => _repo;
    /// <summary>本局活跃的卡池实例（与 ActiveRepository 对齐）。</summary>
    public CardPool ActivePool => _pool;
    /// <summary>本局活跃的野怪模板列表。</summary>
    public List<Data.MonsterTemplate> ActiveMonsters => _monsters;
    /// <summary>本局活跃的流派索引。</summary>
    public CardArchetypeIndex? ActiveArchetypeIndex => _archetypeIndex;

    /// <summary>
    /// 沙盒实验室专属：在 session.Gate 锁内原子切换本局活动仓库/卡池/野怪/视觉上下文（如沙盒局即时生效历史版本卡覆写）。
    /// 严禁对非沙盒正式局调用（正式局内容在开局冻结）。
    /// </summary>
    public void ApplySandboxContentContext(BazaarServer.Mods.ServerModHost.RunModContext newContext)
    {
        ArgumentNullException.ThrowIfNull(newContext);
        if (!_run.IsSandboxRun)
            throw new InvalidOperationException("仅沙盒实验室对局允许局中热切换历史版本与内容上下文。");
        ApplyRuntimeContentContext(newContext);
    }

    /// <summary>V4 统一单局内容上下文热切入口（供沙盒热切、版本乱战跨天洗牌与时空档案馆摇号机共用）。</summary>
    private void ApplyRuntimeContentContext(BazaarServer.Mods.ServerModHost.RunModContext newContext)
    {
        ArgumentNullException.ThrowIfNull(newContext);
        _runModContext = newContext;
        _repo = newContext.Repository;
        _pool = newContext.Pool;
        _monsters = newContext.Monsters ?? new List<Data.MonsterTemplate>();
        _archetypeIndex = newContext.ArchetypeIndex;
        _modRuntimeContext = newContext.RuntimeContext;
        _runVisualBindings = newContext.VisualBindingsByCustomId;

        _shop = new ShopEngine(_run, _pool, _repo, _run.CustomRules, _archetypeIndex)
        {
            ModRuntimeContext = _modRuntimeContext,
            RunModContext = _runModContext,
            HistoricalCatalog = _modHost?.HistoricalCatalog,
            OnHistoricalOverridesMutated = () => ApplyCurrentHistoricalOverridesInPlace(targetEvents: null),
            Rng = _rr,
        };
        if (_runModContext.ReplacementSetsById is { Count: > 0 } modRepSets)
            _shop.ConfigureModReplacementSets(modRepSets.Values.ToList());
        _stepEngine = new EncounterStepEngine(_run, _pool, _repo, _shop, _rr)
        {
            OnHistoricalOverridesMutated = () => ApplyCurrentHistoricalOverridesInPlace(targetEvents: null),
        };
    }

    /// <summary>V4 按当前 RunState.CustomRules.HistoricalCardOverrides 刷新仓库并重绑全盘卡牌。</summary>
    private void ApplyCurrentHistoricalOverridesInPlace(List<IGameSimEvent>? targetEvents = null)
    {
        if (_modHost == null) return;
        var selection = BazaarCore.Mods.RunContentSelection.FromRules(_run.CustomRules);
        var newCtx = _modHost.ResolveRunModContext(
            selection,
            _pool,
            _monsters,
            _archetypeIndex ?? CardArchetypeIndex.Build(_pool, _repo));
        ApplyRuntimeContentContext(newCtx);
        var tierChangedIds = new List<string>();
        HistoricalChaosService.RebindCardsForHistoricalOverrides(_run, _repo, tierChangedIds);
        if (targetEvents != null)
        {
            foreach (string changedId in tierChangedIds)
            {
                if (_run.Cards.TryGetValue(changedId, out var changedEntry) && changedEntry.Owner == ECombatantId.Player)
                {
                    targetEvents.Add(new GameSimEventCardUpgraded(changedEntry.InstanceId, changedEntry.Tier));
                }
            }
            RecalculateAurasAndSyncBoard(targetEvents);
        }
        _run.RefreshImmutableRulesSnapshot(GetEffectiveCustomMutators());
        _run.VisualBindingsRevision++;
        _needsTailStateSyncThisCommand = true;
    }

    /// <summary>Bug D 升级回调重入守卫与衍生重复技能升阶待派发队列。</summary>
    private int _nonFusionUpgradeDispatchDepth;
    private readonly List<string> _pendingSpawnedUpgradeCardIds = new();
    /// <summary>P1-13：记录本局最近一次完赛通行证 XP 实际落盘的赛季 ID（用于隔离并发环境变量波动）。</summary>
    public int LastAwardedPassSeasonId { get; private set; } = 1;

    public RunEngine(
        RunState run,
        CardPool pool,
        List<Data.MonsterTemplate> monsters,
        LevelUpTable levelUps,
        GameModeConfig mode,
        GameDataRepository repo,
        PvpGhostPool ghosts,
        CardArchetypeIndex? archetypeIndex = null,
        PlayerRuleStore? playerRules = null,
        LobbyStore? lobbies = null,
        SessionStore? sessions = null,
        ITournamentPvpCoordinator? pvpCoordinator = null,
        ISocialAndReplaySink? socialSink = null,
        AccountStore? accounts = null,
        ChallengeService? challenges = null,
        Persistence? db = null,
        BazaarCore.Mods.ModRuntimeContext? modRuntimeContext = null,
        BazaarServer.Mods.ServerModHost? modHost = null,
        IReadOnlyDictionary<string, BazaarCore.Mods.CustomCardVisualBinding>? runVisualBindings = null,
        BazaarServer.Mods.ServerModHost.RunModContext? runModContext = null)
    {
        _run = run;
        _pool = pool;
        _monsters = monsters ?? new List<Data.MonsterTemplate>();
        _levelUps = levelUps ?? new LevelUpTable();
        _mode = mode ?? new GameModeConfig();
        _repo = repo;
        _ghosts = ghosts;
        _archetypeIndex = archetypeIndex;
        _playerRules = playerRules;
        _lobbies = lobbies;
        _sessions = sessions;
        _pvpCoordinator = pvpCoordinator;
        _socialSink = socialSink;
        _accounts = accounts;
        _challenges = challenges;
        _db = db;
        _runModContext = runModContext;
        _modRuntimeContext = modRuntimeContext ?? runModContext?.RuntimeContext;
        _modHost = modHost;
        _runVisualBindings = runVisualBindings ?? runModContext?.VisualBindingsByCustomId;
        if (_run.RngSeed == 0)
            _run.RngSeed = Random.Shared.Next(1, int.MaxValue);
        _rr = new RunRandom(_run);
        _playerHourAdd = run.PlayerHourAdd;
        _playerHourMult = run.PlayerHourMult;
        _playerDayAdd = run.PlayerDayAdd;
        _playerDayMult = run.PlayerDayMult;
        _run.CustomRules = (_run.CustomRules ?? new CustomRunRuleSet()).CloneNormalized(GetEffectiveCustomMutators());
        _shop = new ShopEngine(run, pool, repo, _run.CustomRules, archetypeIndex)
        {
            ModRuntimeContext = _modRuntimeContext,
            RunModContext = _runModContext,
            HistoricalCatalog = _modHost?.HistoricalCatalog,
            OnHistoricalOverridesMutated = () => ApplyCurrentHistoricalOverridesInPlace(targetEvents: null),
            Rng = _rr,
        };
        if (_runModContext?.ReplacementSetsById is { Count: > 0 } modRepSets)
            _shop.ConfigureModReplacementSets(modRepSets.Values.ToList());
        _stepEngine = new EncounterStepEngine(run, pool, repo, _shop, _rr)
        {
            OnHistoricalOverridesMutated = () => ApplyCurrentHistoricalOverridesInPlace(targetEvents: null),
        };
        _runEnded = run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown;
        // P1-37：以 RunState.StartSelectionDone 为权威值；仅对未设置该标志但已越过 Day1/Hour1/Starter 的兼容旧构造补推断，
        // 绝不因玩家持有预设开局物品/技能（StartingItems/GoldenStart）而错判 StartSelectionDone=true
        if (!_run.StartSelectionDone &&
            (_run.Day > 1 || _run.Hour > 1 || _run.State != ERunState.Encounter ||
             (!string.IsNullOrEmpty(_run.CurrentEncounterId) &&
              !string.Equals(_run.CurrentEncounterId, ShopEngine.GetStarterEncounterId(_run.Hero), StringComparison.OrdinalIgnoreCase))))
        {
            _run.StartSelectionDone = true;
        }
        if (IsTournamentRun())
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Custom_11, 1);

        // G-05（MF99367B85F70）：恢复旧存档会话时自动对齐缺失/滞后的 PvP 败场计数 Custom_8（不影响纯快照序列化幂等性）
        _run.EnsurePvpDefeatCounterSynced();

        // 15.22：若恢复会话意外停留于 Combat/PVPCombat，向前结算至战后状态，绝不倒退回战前 Choice
        if (!_runEnded && _run.State is ERunState.Combat or ERunState.PVPCombat)
        {
            SettleInterruptedCombatOnResume();
        }

        // Bug 2 防呆加固：恢复会话前先清洗 SelectionSet 中悬空/已归属/重复/混入顶栏遭遇卡的脏 ID，
        // 并自动折叠历史脏存档中重复叠加的同名玩家技能（BUG-Y45B，例如无尽镜中世界多份重复 mirror-world:skill_mirror_resonance）
        if (!_runEnded)
        {
            PruneDanglingSelectionSetOnResume();
            int dedupedSkills = _run.DeduplicateOwnedPlayerSkills();
            if (dedupedSkills > 0)
            {
                Console.WriteLine($"[RunEngine] Resume skill dedup self-healed {dedupedSkills} duplicate owned skill(s).");
            }
        }

        // Bug #3 RULE 3 & 问题 3 修复：恢复会话时若处于 LevelUp 但 SelectionSet 为空，按当前正在消费的升级目标等级重发选项自愈卡死存档；
        // 进入 LevelUp 时 ConsumeNextPendingLevelUpToEvents 已将 PendingLevelUps 减 1，故当前层级应为 currentLvl - PendingLevelUps，
        // 避免连升多级（如 9 -> 10 -> 11）触发自愈时误多算 1 级跳过 10 级附魔祭坛。
        if (!_runEnded && _run.State == ERunState.LevelUp && _run.SelectionSet.Count == 0)
        {
            int currentLvl = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);
            int healLevel = Math.Max(1, currentLvl - Math.Max(0, _run.PendingLevelUps));
            _run.SelectionsMadeInCurrentContext = 0;
            _shop.DealLevelUpChoices(healLevel, _levelUps, BuildCorePlayerFromRun());
        }

        // Bug #11 & P2-33：恢复会话处于 Encounter 或 Pedestal 态时均需同步重建当前遭遇核心卡
        if (!_runEnded && _run.State is ERunState.Encounter or ERunState.Pedestal &&
            _run.CurrentEncounterCoreCard == null &&
            !string.IsNullOrEmpty(_run.CurrentEncounterId))
        {
            _run.CurrentEncounterCoreCard = CreateEncounterCoreCard(_run.CurrentEncounterId);
        }

        if (!_runEnded)
        {
            // 断线恢复自愈块前后保护随机状态：恢复动作本身不推进任何随机数，保证恢复后与不中断完全等价
            int seedBefore = _run.RngSeed;
            var occBefore = new Dictionary<string, int>(_run.StreamOccurrences, StringComparer.Ordinal);
            int stampBefore = _run.StreamOccurrenceStamp;

            if (_run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot &&
                !string.IsNullOrEmpty(_run.CurrentEncounterId) &&
                string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId))
            {
                string anchorEncId = ResolvePortraitAnchorEncounterId(_run.CurrentEncounterId);
                ActivateEncounterCard(anchorEncId, selectedCard: null, new List<IGameSimEvent>(), emitPurchaseIfSelected: false);
            }

            // Bug 2 防呆加固：恢复会话处于 Loot 但货架为空时，优先从持久化分页缓存还原，其次按当前战斗遭遇野怪重建战利品，绝不下发空战利品货架
            if (_run.State == ERunState.Loot && _run.SelectionSet.Count == 0)
            {
                HealEmptyLootShelfOnResume();
            }

            // Bug 2 防呆加固：恢复会话处于 Encounter（如商人商店/奇遇）且尚未选购却出现空货架时，按 CurrentEncounterId 重建完整货架
            if (_run.State == ERunState.Encounter && _run.SelectionSet.Count == 0)
            {
                HealEmptyEncounterShelfOnResume();
            }

            if (_run.State == ERunState.Choice)
            {
                bool isPvpHour = _run.Hour == (uint)_mode.HoursInADay;
                bool missingHour6Pvp = isPvpHour && !_run.SelectionSet.Any(id =>
                    _run.Cards.TryGetValue(id, out var ce) && ce.Type == ECardType.PvpEncounter);
                if (_run.SelectionSet.Count == 0 || missingHour6Pvp)
                {
                    // V13.1 Hour 6 Resume 自愈：若 Choice 候选集为空或 Hour 6 缺少 PvpEncounter，立即重建防死局
                    _run.SelectionsMadeInCurrentContext = 0;
                    DealHourEncountersAndClearActive();
                }
                if (isPvpHour)
                {
                    EnsurePendingHour6PvpOpponentLocked();
                }
            }
            EnsureEmptyShelfNeverDeadlocks();
            ReconcileAndVerifyBoardInvariants("ResumeInit");
            // P1-31：恢复会话尾部执行无副作用局外光环重算（重建 CoreCard.AuraAdd/AuraMult/AuraTags 与 PlayerAura，不发射事件、不污染 PermanentAdd）
            if (_run.Cards.Count > 0)
            {
                RecalculateAurasSilentlyOnResume();
            }

            _rr.ResetMain(seedBefore);
            _run.StreamOccurrences.Clear();
            foreach (var kv in occBefore)
                _run.StreamOccurrences[kv.Key] = kv.Value;
            _run.StreamOccurrenceStamp = stampBefore;
        }
        _run.RefreshImmutableRulesSnapshot(GetEffectiveCustomMutators());
        _run.PublishPublicSummary();
    }

    /// <summary>
    /// Bug 2 防呆：清除 SelectionSet 中任何悬空、重复、已归属玩家/对手或指向顶栏 ActiveEncounterCard 的无效条目。
    /// </summary>
    private void PruneDanglingSelectionSetOnResume()
    {
        if (_run.SelectionSet.Count == 0)
            return;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        int write = 0;
        for (int i = 0; i < _run.SelectionSet.Count; i++)
        {
            string id = _run.SelectionSet[i];
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (string.Equals(id, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal)) continue;
            if (!_run.Cards.TryGetValue(id, out var entry) || entry.Owner != null) continue;
            if (!seen.Add(id)) continue;
            _run.SelectionSet[write++] = id;
        }
        if (write < _run.SelectionSet.Count)
            _run.SelectionSet.RemoveRange(write, _run.SelectionSet.Count - write);
    }

    /// <summary>
    /// Bug 2 防呆：当 Resume 处于 Loot 但有效战利品货架为空时：
    /// 1) 优先从持久化分页缓存（MonsterLootPages）重新发牌；
    /// 2) 若分页缓存为空且尚未领取战利品，按 CurrentEncounterId 对应野怪重建战利品；
    /// 3) 若仍为空，确保 CanExit = true 杜绝死锁。
    /// </summary>
    private void HealEmptyLootShelfOnResume()
    {
        var activeProtected = DetachActiveEncounterCardForShelfOp();
        try
        {
            if (_shop.TryDealCurrentMonsterLootPage(out _))
            {
                PruneDanglingSelectionSetOnResume();
                if (_run.SelectionSet.Count > 0)
                    return;
            }

            if (_run.SelectionsMadeInCurrentContext == 0 && !string.IsNullOrEmpty(_run.CurrentEncounterId))
            {
                var combatTpl = _pool.Get(_run.CurrentEncounterId);
                if (combatTpl != null && string.Equals(combatTpl.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
                {
                    Data.MonsterTemplate? monsterTpl = !string.IsNullOrEmpty(combatTpl.MonsterTemplateId)
                        ? _monsters.FirstOrDefault(m => string.Equals(m.Id, combatTpl.MonsterTemplateId, StringComparison.OrdinalIgnoreCase))
                        : null;
                    _shop.DealMonsterVictoryLoot(
                        combatTpl,
                        monsterTpl,
                        BuildCorePlayerFromRun(),
                        chooseOne: _run.CustomRules.MonsterLootChooseOne);
                    PruneDanglingSelectionSetOnResume();
                }
            }
        }
        finally
        {
            RestoreActiveEncounterCardAfterShelfOp(activeProtected);
        }
    }

    /// <summary>
    /// Bug 2 防呆：当 Resume 处于 Encounter（商人商店/奇遇）且玩家尚未选购但货架意外为空时，按 CurrentEncounterId 重建完整货架。
    /// </summary>
    private void HealEmptyEncounterShelfOnResume()
    {
        if (_run.SelectionsMadeInCurrentContext != 0 || string.IsNullOrEmpty(_run.CurrentEncounterId))
            return;

        if (_pool.Get(_run.CurrentEncounterId) == null && _repo.GetCard(_run.CurrentEncounterId) == null)
            return;

        DealEncounterShelfPreservingActiveEncounter(
            _run.CurrentEncounterId,
            isReroll: false,
            playerState: BuildCorePlayerFromRun(),
            ownedMaxTiers: _run.GetOwnedMaxTiers());
        PruneDanglingSelectionSetOnResume();
    }

    public sealed class Outcome
    {
        public List<IGameSimEvent> Events { get; } = new();
        public HashSet<string> DirtyCardIds { get; } = new(StringComparer.Ordinal);
        public GameSim? CombatSpawnSim { get; set; }
        public CombatSim? Combat { get; set; }
        public GameSim? CombatDespawnSim { get; set; }
        public NetMessageError? Error { get; set; }
        /// <summary>为 true 时，响应里额外带一条全量 GameStateSync（用于 GM restart 彻底重置客户端）。</summary>
        public bool ForceStateSync { get; set; }
        /// <summary>为 true 时，在 GameSim 之后末尾追加一条 NetMessageGameStateSync（用于降级落位强制对齐坐标且不吞包）。</summary>
        public bool AppendStateSyncAtTail { get; set; }
        /// <summary>需要临时附带到本帧 GameSim.Cards 的瞬态卡牌（如技能融合源卡 Placement(Owner=Player)）。</summary>
        public List<RunState.CardEntry> ExtraSimCards { get; } = new();
        /// <summary>P2-32：Pedestal 链式跳转（NextEncounterOnExit -> Encounter/Pedestal）或产卡拆包时的第一帧 GameSim 快照。</summary>
        public GameSim? PreSplitGameSim { get; set; }
        /// <summary>多段拆包时位于 PreSplitGameSim 与 SecondaryGameSimEvents 之间的附加中间帧快照（如直效产卡后紧接 OnHourStarted 再次产卡）。</summary>
        public List<GameSim>? AdditionalPreSplitGameSims { get; set; }
        /// <summary>P2-32：拆包后的尾帧事件流（由 GameServerEndpoints 包装为独立尾条 NetMessageGameSim）。</summary>
        public List<IGameSimEvent>? SecondaryGameSimEvents { get; set; }
        /// <summary>非关键路径的战后副作用任务（战报 MsgPack 压缩入库、faced 镜像持久化），由 HTTP 端点在回包 flush 后异步执行。</summary>
        public List<Action>? DeferredPostResponseActions { get; set; }
    }

    // ── 开局 ────────────────────────────────────────────────────────────────

    public Outcome StartRun()
    {
        lock (_run.SyncRoot)
        {
            return StartRunCore();
        }
    }

    private Outcome StartRunCore()
    {
        var o = new Outcome();
        _run.CustomRules = ResolveEffectiveRulesForStart();
        // 每日同种子挑战（特殊模式 #3 修复）：强制按今日 UTC+8 刷新 DailyChallengeDate、当日主种子与词条集合（修复跨日复用昨日配方 Bug），
        // 同时兜底清零个人预设开局物品/技能并同步当日铁人状态，防止个人预设或昨日残留串进每日公平挑战
        if (_run.CustomRules.SpecialModeId == ESpecialModeId.DailyChallenge)
        {
            string todayDateKey = DailyChallengeSeedGenerator.GetTodayDateKeyUtc8();
            var dailySpec = DailyChallengeSeedGenerator.GenerateSpec(todayDateKey);
            _run.CustomRules.DailyChallengeDate = dailySpec.DateKey;
            _run.CustomRules.FixedRunSeed = dailySpec.MasterSeed;
            _run.CustomRules.MutatorIds = new List<string>(dailySpec.MutatorIds);
            _run.CustomRules.DisableFatesRevive = dailySpec.RuleSet.DisableFatesRevive;
            _run.CustomRules.StartingPrestige = dailySpec.RuleSet.StartingPrestige;
            _run.CustomRules.StartingItems = new List<PresetCardSpec>();
            _run.CustomRules.StartingSkills = new List<PresetCardSpec>();
            _run.CustomRules.StartingOfficialEventIds = new List<string>();
            _run.CustomRules.AllowMultiplePartnerPortals = false;
            _run.CustomRules.GhostOpponentMode = EGhostOpponentMode.Random;
            _run.CustomRules.SelectedGhostLineupId = null;
            if (_run.CustomRules.HasMutator(MutatorCatalog.IronmanNoFates))
            {
                _run.CustomRules.DisableFatesRevive = true;
                _run.CustomRules.StartingPrestige = Math.Min(_run.CustomRules.StartingPrestige, 10);
            }
            _run.CustomRules = _run.CustomRules.CloneNormalized(GetEffectiveCustomMutators());
        }

        var rules = _run.CustomRules;
        int master;
        string seedText;
        bool isCustom = false;
        if (rules.FixedRunSeed is int fixedSeed && fixedSeed != 0)
        {
            // 每日挑战（上面刚写入）/ 旧客户端整数种子 / 单测：行为与今天完全一致
            master = fixedSeed;
            seedText = rules.SpecialModeId == ESpecialModeId.DailyChallenge
                ? DailyChallengeSeedGenerator.FormatSeedCode(fixedSeed)
                : fixedSeed.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (rules.SpecialModeId != ESpecialModeId.DailyChallenge &&
                 DailyChallengeSeedGenerator.TryParseSeedText(rules.CustomSeedText, out int parsed, out string display))
        {
            master = parsed;
            seedText = display;
            isCustom = true;
        }
        else
        {
            master = _run.RngSeed; // 构造期已有的随机值；单测预设的 RngSeed 也走这里，主随机数序列与今天一致
            seedText = DailyChallengeSeedGenerator.FormatSeedCode(master);
        }
        _run.MasterSeed = master;
        _run.SeedText = seedText;
        _run.IsCustomSeededRun = isCustom;
        _run.StreamOccurrences.Clear();
        _run.StreamOccurrenceStamp = 0;
        _rr.ResetMain(master);

        _run.TendencyLocked = !_run.CustomRules.AllowTendencySelection;
        _shop.ActiveRules = _run.CustomRules;
        _shop.ArchetypeIndex = _archetypeIndex;

        _run.Day = 1;
        _run.Hour = 1;
        _run.Victories = 0;
        _run.Defeats = 0;
        _run.LastCompletedPvpDay = 0;
        _run.BossRushWavesCleared = 0;
        _run.EndlessTenWinCelebrated = false;
        _run.DailyRerollSequence = 0;
        bool disableFates = _run.CustomRules.DisableFatesRevive
            || _run.CustomRules.HasMutator(MutatorCatalog.IronmanNoFates);
        _run.FatesUsed = disableFates;
        _run.State = ERunState.Encounter;

        // 沙盒实验室解锁全 10 格，全金开局（golden_start）解锁 8 格，其余对齐官方 4 格
        _run.UnlockedSlots = (ushort)(_run.IsSandboxRun
            ? 0b11_1111_1111
            : (_run.CustomRules.HasMutator(MutatorCatalog.GoldenStart) ? 0b01_1111_1110 : 0b00_0111_1000));
        _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
        _run.HandGrid.Cards.Clear();
        _run.StashGrid.Cards.Clear();
        _run.Cards.Clear();
        _run.SelectionSet.Clear();
        _run.MonsterLootPages.Clear();
        _run.MonsterLootPageIndex = 0;
        _run.SuspendedStates.Clear();
        _run.PendingLevelUps = 0;
        _run.PendingOpeningEventIds.Clear();
        _run.TriggeredScheduledOfficialEventIds.Clear();
        _run.ActiveOpeningEventId = null;
        _run.ActiveHextechIds.Clear();
        _run.HextechStageIndex = 0;
        _run.PendingHextechStage = 0;
        _run.HextechOfferIds.Clear();
        _run.HextechRerollsLeft = 0;
        _run.HextechRerollCountInStage = 0;
        _run.IsInHextechSelection = false;
        _run.HextechLavishSpenderGoldSpent = 0;
        _run.HextechObsidianForgingDayCounter = 0;
        _run.HextechWholesaleDailyProcs = 0;
        _run.LastSelectedMonsterWasHighDifficulty = false;
        _run.PendingEncounterExitXp = 0;
        _run.GainedHourXpThisHour = false;
        _run.GainedAdvanceHourXpThisHour = false;
        _run.PendingPvpGhost = null;
        _run.CurrentPvpOpponent = null;
        _run.RecentPvpOpponentHeroes.Clear();
        _run.RecentPvpOpponentBoardIds.Clear();
        _run.SelectionsMadeInCurrentContext = 0;
        _run.CurrentMaxSelections = null;
        _run.BaseRerollCost = null;
        _run.FreeFirstShopRerollPending = false;
        _run.LevelUpEntryUnlockedSlots = null;
        _run.PendingResumeRunCompletedEvent = null;
        _run.ActiveShelfDiscounts.Clear();
        _run.ActiveShelfOriginalPrices.Clear();
        _run.BasePlayerAttributes.Clear();
        _run.LastDerivedPlayerAttributes.Clear();
        _run.LastOutOfCombatAuraTargets.Clear();
        _run.PendingClearExpeditionAfterLoot = false;
        _run.PendingAdvanceDayAfterMirrorLoot = false;
        _run.PendingRerollNextChoiceEncounters = false;
        _run.ClearActiveReplacementSet(clearHandLock: true);
        _run.CompletedExpeditionSetIds.Clear();
        _run.PinnedHistoricalTemplates.Clear();
        _run.VersionRerollCount = 0;
        _run.ActiveGraftRecipeId = null;
        _run.GraftStabilizerOwned = false;
        _run.IsGoldenNostalgiaDay = false;
        _run.DailyVersionChaosSummaryZh = null;
        _run.ActiveCombatOpponentGraftedData.Clear();
        _run.CurrentBoardId = null;
        _run.PendingTransientSimCards.Clear();
        _run.CurrentEncounterCoreCard = null;
        _run.ActiveEncounterCardInstanceId = null;
        _run.ParentEncounterTemplateId = null;
        _run.PendingStartToastZh = null;
        _run.VisitedSingleSpawnEncounterIds.Clear();
        _run.VisitedDayEncounterIds.Clear();
        _run.ClearOfferedDayEncounters();
        _run.ExclusionSet.Clear();
        _run.ExclusionSetInitialized = false;
        EnsureRunExclusionSetInitialized();
        _boardAuditLogs.Clear();
        _runEnded = false;
        ClearTrackedPlayerTempModifiers(clearHour: true, clearDay: true, clearAura: true);

        _run.OpponentHero = null;
        _run.OpponentAttributes = RunState.CreateDefaultCombatantAttributes(100, 100, gold: 0, income: 5);

        o.Events.Add(new GameSimEventPlayerInitialized
        {
            CombatantId = ECombatantId.Player,
            Hero = _run.Hero,
        });
        o.Events.Add(new GameSimEventPlayerInitialized
        {
            CombatantId = ECombatantId.Opponent,
            Hero = EHero.Common,
        });

        ApplyStartingStats(_run.CustomRules, o.Events);
        if (IsTournamentRun())
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Custom_11, 1);

        // P1-10（RC-JULES-START-SPAWN-DEALT-MIX）：
        // 先在独立 preInitEvents 缓冲区结算官方英雄开局固有技能（如猎人 Karnok 的「卡诺克之怒」）、
        // 开局预设物/技能（StartingItems/StartingSkills/GoldenStart）
        // 以及官方英雄开局固有实体/初始插座（Jules 烤炉、Hero8 音符等），令其实体先行落盘到 _run.Cards（随前置 GameStateSync 落地）；
        // 非实体生成类事件（ExperienceGained/SocketsUnlocked 等）仍留入主事件流，
        // 而实体生成事件绝不与随后首条 Choice/LevelUp 交互包的 CardDealt 同包混发，彻底杜绝 same_batch_spawned_and_dealt_in_choice 与 GetCardContainerBounds 越界崩溃。
        var preInitEvents = new List<IGameSimEvent>();
        GrantHeroInherentStartingSkills(preInitEvents);
        GrantStarterPresets(_run.CustomRules, preInitEvents);
        GrantVersionChaosStartingAnchorIfEnabled(preInitEvents);
        PrepareStartingOfficialEventsAndHextech(_run.CustomRules, preInitEvents);

        // 先派发开局生命周期触发（Q45：先注入官方开局 PlayerEffect 以触发 Jules 冰火插座 15d06ad8 等），
        // 确保所有开局属性与经验变动全部结算后再决定首屏状态，避免同帧先发 Choice 遭遇再立刻销毁切 LevelUp 导致客户端残留僵尸事件！
        var p1Core = BuildCorePlayerFromRun();
        OutOfCombatController.InjectOfficialPlayerEffects(
            p1Core,
            _repo,
            includeTournamentMode: false,
            includeHeroRunStartSpawners: true);
        var startBatch = OutOfCombatController.OnRunStarted(p1Core, _repo, _rng);
        ApplyOutOfCombatBatch(p1Core, startBatch, preInitEvents, syncBoardDiffs: false);

        var preInitSpawnedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ev in preInitEvents)
        {
            if (ev is GameSimEventCardSpawned sp && !string.IsNullOrEmpty(sp.InstanceId))
                preInitSpawnedIds.Add(sp.InstanceId);
        }

        var preInitSpawnEvents = new List<IGameSimEvent>();
        foreach (var ev in preInitEvents)
        {
            bool isPreInitEntitySpawnEvent = ev is GameSimEventCardSpawned
                || (ev is GameSimEventPlayerSkillEquipped sk && preInitSpawnedIds.Contains(sk.InstanceId))
                || (ev is GameSimEventCardMoved mv && preInitSpawnedIds.Contains(mv.InstanceId));
            if (isPreInitEntitySpawnEvent)
                preInitSpawnEvents.Add(ev);
            else
                o.Events.Add(ev);
        }

        Action? commitPreInitTracking = null;
        if (preInitSpawnEvents.Count > 0)
        {
            // P0-3：使用延迟提交追踪，避免后续无 CardDealt 放弃 PreSplitGameSim 时污染线缆差分状态
            var preInitFrameEvents = new List<IGameSimEvent>(o.Events.Count + preInitSpawnEvents.Count);
            preInitFrameEvents.AddRange(o.Events);
            preInitFrameEvents.AddRange(preInitSpawnEvents);
            var (preInitSim, commitPreInit) = _run.BuildFullGameSimDeferredTracking(preInitFrameEvents);
            o.PreSplitGameSim = preInitSim;
            commitPreInitTracking = commitPreInit;
        }

        if (_run.PendingLevelUp || _run.PendingOpeningEventIds.Count > 0 || _run.PendingHextechStage > 0)
        {
            // 开局存在待消费升级、官方开局活动串联或海克斯阶段 1：统一先压入 Day 1 Hour 1 空 Choice 快照，
            // 再按「升级 → 官方活动串联 → 海克斯阶段 1 → 弹栈进入 Day 1 Hour 1 Choice」0 小时消耗顺序执行，
            // 绝不同帧双切发废卡，也不会触发旧版 !StartSelectionDone 误拦。
            StartSelectionDone = true;
            _run.SelectionsMadeInCurrentContext = 0;
            PushHourChoiceSnapshot();
            AdvanceAfterSubStateToEventsCore(o.Events, splitTarget: null);
        }
        else
        {
            // 接入官方多英雄多样化开局（直接进入 Day 1 Hour 1 Choice 并传入当日去重集合）
            _run.SelectionsMadeInCurrentContext = 0;
            o.Events.AddRange(DealHourEncountersAndClearActive());
            StartSelectionDone = _run.State == ERunState.Choice;

            if (_run.State is ERunState.Encounter or ERunState.Pedestal && !string.IsNullOrEmpty(_run.CurrentEncounterId))
            {
                _run.CurrentEncounterCoreCard = CreateEncounterCoreCard(_run.CurrentEncounterId);
                ActivateEncounterCard(_run.CurrentEncounterId, selectedCard: null, o.Events, emitPurchaseIfSelected: false);
            }
            TriggerOnEncounterEnteredAndDealt(_run.CurrentEncounterId, o.Events);
        }

        // 若首包未产出任何 CardDealt（极端空池兜底），仍保留前置生成事件；否则严禁与 CardDealt 同包混发
        bool hasDealtInStart = o.Events.Any(e => e is GameSimEventCardDealt);
        if (preInitSpawnEvents.Count > 0)
        {
            if (!hasDealtInStart)
            {
                o.Events.AddRange(preInitSpawnEvents);
                o.PreSplitGameSim = null;
            }
            else
            {
                commitPreInitTracking?.Invoke();
            }
        }

        var startAuditEvents = hasDealtInStart ? new List<IGameSimEvent>() : o.Events;
        ReconcileAndVerifyBoardInvariants("StartRun", o.DirtyCardIds, startAuditEvents);
        WireProtocolReconciler.ReconcileStartRunExit(
            _run,
            o,
            _runEnded,
            () => _shop.HasRemainingMonsterLootCandidates(),
            (_, dirty) => ReconcileShelfEntriesAuraDiffs(startAuditEvents, dirty));

        // 4.1 固定对手剧本开局拷贝：先清理同 RunId 旧记录（防 GM 重开残留），再按当前规则将本人剧本写入 run_ghosts(kind='pinned')
        _run.PinnedGhostCache = null;
        _run.PinnedLineupName = null;
        try { _db?.DeleteRunGhosts(_run.RunId); } catch { }

        if (!IsTournamentRun() &&
            rules.SpecialModeId != ESpecialModeId.DailyChallenge &&
            rules.GhostOpponentMode == EGhostOpponentMode.FixedLineup &&
            !string.IsNullOrWhiteSpace(rules.SelectedGhostLineupId) &&
            _db != null &&
            !string.IsNullOrWhiteSpace(_run.AccountId))
        {
            var lineup = _db.LoadGhostLineup(_run.AccountId, rules.SelectedGhostLineupId);
            if (lineup != null)
            {
                _run.PinnedLineupName = lineup.Name;
                string partition = PvpGhostPool.ResolveGhostPoolPartitionLocal(_run.CustomRules, false, _modHost);
                foreach (var (day, board) in lineup.Days)
                {
                    if (board == null) continue;
                    _db.SaveRunGhost(_run.RunId, day, "pinned", NormalizePinnedBoard(board, day, lineup.LineupId, partition));
                }
            }
            else
            {
                AppendPendingStartToast("所选对手方案不存在，本局改为随机对手");
            }
        }

        _rr.Checkpoint();
        _run.RefreshImmutableRulesSnapshot(GetEffectiveCustomMutators());
        _run.PublishPublicSummary();
        _run.BumpStateVersion();
        return o;
    }

    private CustomRunRuleSet ResolveEffectiveRulesForStart()
    {
        var effCustomMutators = GetEffectiveCustomMutators();
        var lobby = _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId);
        if (lobby != null)
        {
            var resolved = lobby.Rules.CloneNormalized(effCustomMutators);
            if (resolved.AllowTendencySelection)
            {
                if (_playerRules != null && !string.IsNullOrWhiteSpace(_run.AccountId))
                    resolved.SelectedArchetypeMask = _playerRules.Get(_run.AccountId).SelectedArchetypeMask;
                else if (_run.CustomRules != null)
                    resolved.SelectedArchetypeMask = _run.CustomRules.SelectedArchetypeMask;
                resolved = resolved.CloneNormalized(effCustomMutators);
            }
            else
            {
                resolved.SelectedArchetypeMask = 0UL;
            }
            return resolved;
        }

        if (_playerRules != null && !string.IsNullOrWhiteSpace(_run.AccountId))
            return _playerRules.Get(_run.AccountId).CloneNormalized(effCustomMutators);

        return (_run.CustomRules ?? new CustomRunRuleSet()).CloneNormalized(effCustomMutators);
    }

    /// <summary>
    /// 全模式（普通 / 排位 / 锦标赛）统一的开场流派倾向可锁定窗口判定：
    /// 仅在 Day 1 Hour 1 初始 Choice 态、尚未完成任何遭遇选择且未曾锁定过时允许确认一次。
    /// </summary>
    public bool CanLockOpeningTendency =>
        !_runEnded
        && !_run.TendencyLocked
        && (_run.CustomRules?.AllowTendencySelection ?? true)
        && _run.Day == 1
        && _run.Hour == 1
        && _run.State == ERunState.Choice
        && _run.SelectionsMadeInCurrentContext == 0;

    /// <summary>
    /// 全模式统一的开场流派倾向一次性锁定接口：
    /// 确认后同步写入 ShopEngine 并永久焊死 _run.TendencyLocked = true；对局途中或二次调用一律拒绝。
    /// </summary>
    public bool TryLockOpeningTendency(ulong rawMask, out ulong lockedMask, out string? error)
    {
        if (_runEnded || _run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
        {
            lockedMask = _run.CustomRules?.SelectedArchetypeMask ?? 0UL;
            error = "对局已结束，无法修改流派倾向。";
            return false;
        }

        _run.CustomRules ??= new CustomRunRuleSet();
        if (!_run.CustomRules.AllowTendencySelection)
        {
            _run.CustomRules.SelectedArchetypeMask = 0UL;
            _run.TendencyLocked = true;
            _shop.ActiveRules = _run.CustomRules;
            _shop.UpdateActiveArchetypeMask(0UL);
            lockedMask = 0UL;
            error = "当前规则已关闭流派倾向自选。";
            return false;
        }

        if (!CanLockOpeningTendency)
        {
            _run.TendencyLocked = true;
            lockedMask = _run.CustomRules.SelectedArchetypeMask;
            error = "本局流派倾向已锁定，严禁对局途中修改。";
            return false;
        }

        lockedMask = CardArchetypeCatalog.ClampMaxBits(rawMask & CardArchetypeCatalog.AllMask, maxBits: 3);
        var effCustomMutators = GetEffectiveCustomMutators();
        _run.CustomRules = _run.CustomRules.CloneNormalized(effCustomMutators);
        _run.CustomRules.SelectedArchetypeMask = lockedMask;
        _run.TendencyLocked = true;
        _shop.ActiveRules = _run.CustomRules;
        _shop.UpdateActiveArchetypeMask(lockedMask);
        _run.RefreshImmutableRulesSnapshot(effCustomMutators);
        _run.PublishPublicSummary();
        _run.BumpStateVersion();
        error = null;
        return true;
    }

    private bool IsTournamentRun()
        => _run.PlayMode == EPlayMode.Tournament
        || (_run.TournamentSessionId.HasValue && _run.TournamentSessionId.Value != Guid.Empty)
        || _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId) != null;

    private void ApplyStartingStats(CustomRunRuleSet rules, List<IGameSimEvent> events)
    {
        int startHp = Math.Max(1, rules.StartingHealth != GameDefaults.StartingHealth ? rules.StartingHealth : _mode.StartingHealth);
        int startGold = Math.Max(0, rules.StartingGold != GameDefaults.StartingGold ? rules.StartingGold : _mode.StartingGold);
        int startIncome = Math.Max(0, rules.StartingIncome != GameDefaults.StartingIncome ? rules.StartingIncome : _mode.StartingIncome);
        int startPrestige = Math.Max(1, rules.StartingPrestige != GameDefaults.StartingPrestige ? rules.StartingPrestige : _mode.PrestigeInitial);
        int startExp = Math.Max(0, rules.StartingExperience != GameDefaults.StartingExperience ? rules.StartingExperience : _mode.StartingExperience);

        // P0-22（合流胶水 #4）：必须先执行 IGameModeHook.OnRunSetup 合入 ForcedMutatorIds，
        // 确保自定义模式强制注入的 DoubleEconomy / IronmanNoFates / GoldenStart 在开局全部生效
        var modeSetupAdj = CollectGameModeRunSetup(rules);

        if (rules.HasMutator(MutatorCatalog.DoubleEconomy))
        {
            startGold = (int)Math.Min(1_000_000L, (long)startGold * 2L);
            startIncome = (int)Math.Min(100_000L, (long)startIncome * 2L);
        }
        // D6-P1-13：仅勾选（或自定义模式强制注入）IronmanNoFates 词条时才截断初始声望 <= 10 并关闭死神复活，不再由 DisableFatesRevive 越权砍声望
        if (rules.HasMutator(MutatorCatalog.IronmanNoFates))
        {
            startPrestige = Math.Min(startPrestige, 10);
            _run.FatesUsed = true;
        }
        if (!_run.IsSandboxRun && rules.HasMutator(MutatorCatalog.GoldenStart) && _run.UnlockedSlots == 0b00_0111_1000)
        {
            _run.UnlockedSlots = 0b01_1111_1110;
            _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
        }

        // 叠加自定义模式调节与隔离自定义突变词条的起始数值增量
        ApplyCustomModeAndMutatorDeltas(rules, modeSetupAdj, ref startHp, ref startGold, ref startIncome);

        // 必须先设 HealthMax 再设 Health，否则 ComputeDerivedPlayerAttribute(Health) 会按旧默认 300 上限截断 >300 的自定义起始血量
        _run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, startHp);
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, startHp);
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, startGold);
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Income, startIncome);
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 1);
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, 0);
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, startPrestige);

        int xpReq = Math.Max(1, _mode.ExperiencePerLevel);
        if (startExp < xpReq)
        {
            // 官方初始 Experience = 2（< 8），直接赋值且不触发首帧误升级或多余跳字
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, startExp);
        }
        else
        {
            GrantExperienceToList(events, startExp, EExperienceType.Hour);
        }
    }

    private IReadOnlyDictionary<string, MutatorMetadata>? GetEffectiveCustomMutators()
        => _runModContext?.CustomMutatorsById ?? _modRuntimeContext?.EffectiveCustomMutatorsById;

    private CustomMutatorRuleSummary ResolveCustomMutatorSummary(CustomRunRuleSet? rules = null)
    {
        var eff = rules ?? _run.CustomRules;
        if (_runModContext != null)
            return _runModContext.ResolveMutatorRuleSummary(eff);
        return MutatorCatalog.ResolveRuleSummary(eff?.MutatorIds, _modRuntimeContext?.EffectiveCustomMutatorsById);
    }

    private BazaarCore.Mods.IGameModeHook? ResolveActiveGameModeHook(CustomRunRuleSet? rules = null)
    {
        var eff = rules ?? _run.CustomRules;
        string? modeId = !string.IsNullOrWhiteSpace(eff?.CustomModeId)
            ? eff!.CustomModeId!.Trim()
            : (eff != null && eff.SpecialModeId != ESpecialModeId.Standard ? eff.SpecialModeId.ToString() : null);
        if (string.IsNullOrWhiteSpace(modeId))
            return null;
        if (_runModContext != null && _runModContext.TryGetGameModeHook(modeId, out var runHook) && runHook != null)
            return runHook;
        if (_modRuntimeContext?.ModeHooks != null && _modRuntimeContext.ModeHooks.TryGetValue(modeId, out var ctxHook))
            return ctxHook;
        return null;
    }

    private BazaarCore.Mods.GameModeRunSetupAdjustment? CollectGameModeRunSetup(CustomRunRuleSet rules)
    {
        var hook = ResolveActiveGameModeHook(rules);
        if (hook == null)
            return null;

        var adj = new BazaarCore.Mods.GameModeRunSetupAdjustment();
        try
        {
            hook.OnRunSetup(adj, rules);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RunEngine] IGameModeHook({hook.ModeId}).OnRunSetup failed: {ex.Message}");
        }

        if (adj.ForcedMutatorIds.Count > 0)
        {
            var merged = new List<string>(rules.MutatorIds ?? new List<string>());
            foreach (var mid in adj.ForcedMutatorIds)
            {
                if (!string.IsNullOrWhiteSpace(mid) && !merged.Contains(mid.Trim(), StringComparer.OrdinalIgnoreCase))
                    merged.Add(mid.Trim());
            }
            rules.MutatorIds = MutatorCatalog.NormalizeAndResolveConflicts(merged, maxCount: MutatorCatalog.MaxSelectedMutators, GetEffectiveCustomMutators());
        }

        if (Math.Abs(adj.ShopPriceMultiplier - 1.0) > 1e-6)
            rules.ShopPriceMultiplier = Math.Clamp(rules.ShopPriceMultiplier * adj.ShopPriceMultiplier, 0.2, 5.0);
        if (adj.MaxDaysOverride is > 0)
            rules.EndlessMaxDay = Math.Clamp(adj.MaxDaysOverride.Value, 11, 99);
        if (adj.FreeFirstShopReroll)
            _shop.CustomModeFreeFirstShopReroll = true;

        return adj;
    }

    private void ApplyCustomModeAndMutatorDeltas(
        CustomRunRuleSet rules,
        BazaarCore.Mods.GameModeRunSetupAdjustment? adj,
        ref int startHp,
        ref int startGold,
        ref int startIncome)
    {
        if (adj != null)
        {
            startHp = Math.Clamp(startHp + adj.StartingHealthDelta, 50, 1_000_000);
            startGold = Math.Clamp(startGold + adj.StartingGoldDelta, 0, 1_000_000);
            startIncome = Math.Clamp(startIncome + adj.StartingIncomeDelta, 0, 100_000);
        }

        var mutSummary = ResolveCustomMutatorSummary(rules);
        startGold = Math.Clamp(startGold + mutSummary.StartingGoldDelta, 0, 1_000_000);
        startIncome = Math.Clamp(startIncome + mutSummary.StartingIncomeDelta, 0, 100_000);
    }

    private CardInstance? TryCreatePresetCoreCard(PresetCardSpec? spec, string? instanceId = null, bool allowEnchantment = true)
    {
        if (spec == null || string.IsNullOrWhiteSpace(spec.TemplateId)) return null;
        var coreTpl = _repo.GetCard(spec.TemplateId);
        if (coreTpl == null) return null;

        var reqTier = TierHelper.ParseTier(string.IsNullOrWhiteSpace(spec.Tier) ? coreTpl.StartingTier : spec.Tier);
        var clampedTier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, reqTier);
        string? ench = null;
        bool applyPermanentTiny = false;
        if (allowEnchantment &&
            !string.IsNullOrWhiteSpace(spec.Enchantment) &&
            Enum.TryParse<EEnchantmentType>(spec.Enchantment.Trim(), true, out var parsedEnch))
        {
            if (parsedEnch == EEnchantmentType.Tiny
                && string.Equals(coreTpl.Type, "Item", StringComparison.OrdinalIgnoreCase))
            {
                // 官方 Tiny 为永久状态属性（PermanentAdd["Tiny"]=1）而非占用普通附魔槽：
                // 避免客户端 CardTooltipData 渲染出重复「微型 · 微型」，同时缩减 EffectiveSize/SlotWidth 且保留后续祭坛附魔槽（可叠出「微型 · 炽焰」等）。
                applyPermanentTiny = true;
            }
            else
            {
                ench = parsedEnch.ToString();
            }
        }
        var ci = new CardInstance(coreTpl, clampedTier, ench, instanceId);
        if (applyPermanentTiny)
        {
            ci.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        }
        return ci;
    }

    /// <summary>猎人（Karnok）官方开局固有钻石技能：卡诺克之怒（Karnok's Rage，使用小/中/大物品分别获得 4/8/12 怒气）。</summary>
    public const string KarnokInherentStartingSkillId = "1ac7830c-8506-4e7f-a1b6-8ba302f6a8fe";

    /// <summary>查询指定英雄是否有开局固有自带技能模板 ID（无独立 PlayerEffect 触发器的英雄固有技能）。</summary>
    public static string? TryGetHeroInherentStartingSkillId(EHero hero) => hero switch
    {
        EHero.Karnok => KarnokInherentStartingSkillId,
        _ => null,
    };

    /// <summary>
    /// 发放英雄开局固有技能（如 Karnok 的钻石阶「卡诺克之怒」）：
    /// 必须在 GrantStarterPresets 之前执行，确保即便玩家在自定义开局中也手动勾选了同一技能，仍会被 P1-44 去重机制自动合并为单份。
    /// </summary>
    private void GrantHeroInherentStartingSkills(List<IGameSimEvent> events)
    {
        string? inherentSkillId = TryGetHeroInherentStartingSkillId(_run.Hero);
        if (string.IsNullOrWhiteSpace(inherentSkillId))
            return;

        foreach (var existing in _run.Cards.Values)
        {
            if (existing.Owner == ECombatantId.Player
                && existing.Type == ECardType.Skill
                && string.Equals(RunState.ResolveCoreTemplateId(existing), inherentSkillId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        var coreTpl = _repo.GetCard(inherentSkillId);
        if (coreTpl == null || !string.Equals(coreTpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
            return;

        var tier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, coreTpl.DefaultTier);
        var ci = new CardInstance(coreTpl, tier, enchantment: null, instanceId: _shop.NewId("skl"));
        if (RegisterSpawnedCoreCard(ci, null, preferredSlot: -1, emitSpawnEvent: true, events) != null)
        {
            RecalculateAurasAndSyncBoard(events);
        }
    }

    private void AppendPendingStartToast(string messageZh)
    {
        if (string.IsNullOrWhiteSpace(messageZh)) return;
        string trimmed = messageZh.Trim();
        _run.PendingStartToastZh = string.IsNullOrWhiteSpace(_run.PendingStartToastZh)
            ? trimmed
            : $"{_run.PendingStartToastZh}；{trimmed}";
    }

    private void GrantStarterPresets(CustomRunRuleSet rules, List<IGameSimEvent> events)
    {
        bool grantedAny = false;
        int skippedOverflowItems = 0;
        int skippedOverflowSkills = 0;

        // P1-44 & S-P2：全局共享已持有技能集合（含 Karnok 固有技能、StartingItems 混入技能、StartingSkills 与 golden_start 随机金技能），
        // 严格保证开局阶段任意路径绝不重复发放同名技能
        var grantedSkillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in _run.Cards.Values)
        {
            if (existing.Owner == ECombatantId.Player && existing.Type == ECardType.Skill)
                grantedSkillIds.Add(RunState.ResolveCoreTemplateId(existing));
        }

        if (rules.StartingItems is { Count: > 0 })
        {
            foreach (var spec in rules.StartingItems)
            {
                // P0-03：预设开局物品构造时即透传服务端前缀 InstanceId，彻底避免 CoreCard 退化为随机 32 位 UUID
                var presetTpl = !string.IsNullOrWhiteSpace(spec?.TemplateId) ? _repo.GetCard(spec.TemplateId) : null;
                var presetCardType = ShopEngine.ParseCardType(presetTpl?.Type);
                if (presetCardType == ECardType.Skill)
                {
                    string normSkillId = spec?.TemplateId?.Trim() ?? "";
                    if (string.IsNullOrEmpty(normSkillId) || !grantedSkillIds.Add(normSkillId))
                        continue;
                    var skillCi = TryCreatePresetCoreCard(spec, instanceId: _shop.NewId("skl"), allowEnchantment: false);
                    if (skillCi == null || MonsterPool.IsBlockedDebugOrBlankArtSkill(skillCi.Template))
                        continue;
                    grantedSkillIds.Add(skillCi.Template.Id);
                    if (RegisterSpawnedCoreCard(skillCi, null, preferredSlot: -1, emitSpawnEvent: true, events) != null)
                        grantedAny = true;
                    else
                        skippedOverflowSkills++;
                    continue;
                }

                string presetPrefix = presetCardType switch
                {
                    ECardType.SocketEffect => "skt",
                    _ => "itm",
                };
                var ci = TryCreatePresetCoreCard(spec, instanceId: _shop.NewId(presetPrefix), allowEnchantment: true);
                if (ci == null) continue;
                if (RegisterSpawnedCoreCard(ci, EInventorySection.Hand, preferredSlot: -1, emitSpawnEvent: true, events) != null)
                    grantedAny = true;
                else
                    skippedOverflowItems++;
            }
        }

        if (rules.StartingSkills is { Count: > 0 })
        {
            foreach (var spec in rules.StartingSkills)
            {
                string normId = spec?.TemplateId?.Trim() ?? "";
                if (string.IsNullOrEmpty(normId) || !grantedSkillIds.Add(normId))
                    continue;
                // P0-03：预设技能构造时即透传服务端前缀 InstanceId
                var ci = TryCreatePresetCoreCard(spec!, instanceId: _shop.NewId("skl"), allowEnchantment: false);
                if (ci == null || MonsterPool.IsBlockedDebugOrBlankArtSkill(ci.Template)) continue;
                grantedSkillIds.Add(ci.Template.Id);
                if (RegisterSpawnedCoreCard(ci, null, preferredSlot: -1, emitSpawnEvent: true, events) != null)
                    grantedAny = true;
                else
                    skippedOverflowSkills++;
            }
        }

        // 问题 4 修复：预设开局物品/技能因槽位已满溢出跳过时写入清晰中文提示，供 active-run-tendency 消费展示
        if (skippedOverflowItems > 0 || skippedOverflowSkills > 0)
        {
            var overflowParts = new List<string>(2);
            if (skippedOverflowItems > 0)
                overflowParts.Add($"{skippedOverflowItems} 件预设物品");
            if (skippedOverflowSkills > 0)
                overflowParts.Add($"{skippedOverflowSkills} 个预设技能");
            AppendPendingStartToast($"开局手牌与背包槽位已满，已自动跳过 {string.Join("、", overflowParts)}");
        }

        // 全金开局词条（golden_start）：自动发放 2 件随机 Gold 物品 + 1 个 Gold 技能
        // 特殊模式 #12 修复：统一基于 _run.MasterSeed 派生确定性随机流（完整兼容 8 位 S 种子码），并在启用 all_enchanted 时赋予合法随机附魔
        if (rules.HasMutator(MutatorCatalog.GoldenStart))
        {
            string heroName = _run.Hero == EHero.Common ? "Vanessa" : _run.Hero.ToString();
            var startRng = DailyChallengeSeedGenerator.CreateStreamRng(_run.MasterSeed, "golden_start", 1, 1, 0);
            bool allEnchanted = rules.HasMutator(MutatorCatalog.AllEnchanted);
            int skippedGoldenItems = 0;
            var itemPool = _pool.AllItems
                .Where(c => _pool.IsPlayerSpawnable(c) &&
                            (rules.SpecialModeId == ESpecialModeId.CrossHeroMayhem ||
                             c.Heroes.Length == 0 ||
                             c.Heroes.Contains(heroName, StringComparer.OrdinalIgnoreCase) ||
                             c.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase)))
                .ToList();
            var usedItemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < 2 && itemPool.Count > 0; i++)
            {
                var pick = itemPool[startRng.Next(itemPool.Count)];
                if (!usedItemIds.Add(pick.Id) && itemPool.Count > 2)
                {
                    pick = itemPool.FirstOrDefault(x => usedItemIds.Add(x.Id)) ?? pick;
                }
                var coreTpl = _repo.GetCard(pick.Id);
                if (coreTpl == null) continue;
                var tier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, CardTier.Gold);
                string? goldenEnch = null;
                if (allEnchanted)
                {
                    goldenEnch = ShopEngine.PickRandomLegalEnchantment(coreTpl, startRng);
                }
                // P0-03：全金开局物品强制透传唯一 InstanceId，杜绝 CoreCard 随机 UUID 割裂
                string instId = _shop.NewId("itm");
                var ci = new CardInstance(coreTpl, tier, goldenEnch, instId);
                if (RegisterSpawnedCoreCard(ci, EInventorySection.Hand, preferredSlot: -1, emitSpawnEvent: true, events) != null)
                    grantedAny = true;
                else
                    skippedGoldenItems++;
            }

            if (skippedGoldenItems > 0)
            {
                AppendPendingStartToast($"全金开局因手牌与背包槽位已满，已跳过 {skippedGoldenItems} 件物品");
            }

            // D6-P2-03 & S-P2：CrossHeroMayhem 跨英雄全金开局技能池必须包含 Common 通用技能（及无英雄限定技能），
            // 同时共享 grantedSkillIds 排除已持有技能（含 Karnok 固有技能与 StartingSkills）并过滤调试/空白图技能
            var skillPool = _pool.AllSkills
                .Where(c => _pool.IsPlayerSpawnable(c) &&
                            !grantedSkillIds.Contains(c.Id) &&
                            _repo.GetCard(c.Id) is { } candidateSkillTpl &&
                            !MonsterPool.IsBlockedDebugOrBlankArtSkill(candidateSkillTpl) &&
                            (rules.SpecialModeId == ESpecialModeId.CrossHeroMayhem
                                ? (c.Heroes.Length == 0
                                    || c.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase)
                                    || c.Heroes.Any(h => HeroNames.PlayableHeroes.Contains(h, StringComparer.OrdinalIgnoreCase)))
                                : (c.Heroes.Length == 0
                                    || c.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase)
                                    || c.Heroes.Contains(heroName, StringComparer.OrdinalIgnoreCase))))
                .ToList();
            if (skillPool.Count > 0)
            {
                var skPick = skillPool[startRng.Next(skillPool.Count)];
                var coreTpl = _repo.GetCard(skPick.Id);
                if (coreTpl != null && grantedSkillIds.Add(coreTpl.Id))
                {
                    var tier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, CardTier.Gold);
                    // P0-03：全金开局技能强制透传唯一 InstanceId，杜绝 CoreCard 随机 UUID 割裂
                    string instId = _shop.NewId("skl");
                    var ci = new CardInstance(coreTpl, tier, null, instId);
                    if (RegisterSpawnedCoreCard(ci, null, preferredSlot: -1, emitSpawnEvent: true, events) != null)
                        grantedAny = true;
                }
            }
        }

        if (grantedAny)
        {
            RecalculateAurasAndSyncBoard(events);
        }
    }

    /// <summary>
    /// 开局预处理官方活动（需求 2）与海克斯强化阶段 1（需求 3）：
    /// · 技能型官方活动（地下反抗军 / 安尼克西亚破坏行动）立即装备进玩家技能栏，地下反抗军额外在 Day 1 发 1 份快递包裹；
    /// · 交互型官方活动（搭档传送门 / 比约恩礼物 / 旅行社 / 许愿池 / 经典开局技能三选一等）按序排入 PendingOpeningEventIds 以 0 小时消耗串联执行；
    /// · 海克斯强化模式登记 PendingHextechStage = 1，在全部开局活动完成后以 0 小时消耗弹出原生三选一。
    /// 每日挑战强制忽略自定义官方开局活动以维持公平种子。
    /// </summary>
    private void PrepareStartingOfficialEventsAndHextech(CustomRunRuleSet rules, List<IGameSimEvent> events)
    {
        bool grantedAny = false;
        if (rules.SpecialModeId != ESpecialModeId.DailyChallenge && rules.StartingOfficialEventIds is { Count: > 0 })
        {
            var ownedSkillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in _run.Cards.Values)
            {
                if (existing.Owner == ECombatantId.Player && existing.Type == ECardType.Skill)
                    ownedSkillIds.Add(RunState.ResolveCoreTemplateId(existing));
            }

            foreach (string rawId in rules.StartingOfficialEventIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                var meta = OfficialStartingEventCatalog.TryResolve(rawId);
                int triggerDay = meta?.TriggerDay ?? 1;
                // 按原版起始天保底（#31）：TriggerDay > 1 的中后期官方奇遇（旅行社 D2 / 盛大开业 D3 / 街头庆典 D5 / 神秘教派·传送门·漫展 D6 / 神秘盲盒 D8）
                // 不在 Day 1 强塞，待跨入对应天数开日 Hour 1 前 0 耗时保底必刷。
                if (triggerDay > 1)
                    continue;

                if (meta != null && string.Equals(meta.GrantType, "skill", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(meta.CardId) && ownedSkillIds.Add(meta.CardId))
                    {
                        var coreTpl = _repo.GetCard(meta.CardId);
                        if (coreTpl != null && string.Equals(coreTpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
                        {
                            var tier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, coreTpl.DefaultTier);
                            var ci = new CardInstance(coreTpl, tier, enchantment: null, instanceId: _shop.NewId("skl"));
                            if (RegisterSpawnedCoreCard(ci, null, preferredSlot: -1, emitSpawnEvent: true, events) != null)
                                grantedAny = true;
                        }
                    }

                    // 地下反抗军技能原版触发器为 TTriggerOnDayStarted(CurrentDay<=1)，开局按当前英雄可遇商人包裹池直接发 1 份可交付包裹
                    if (string.Equals(meta.Id, OfficialStartingEventCatalog.UndergroundResistanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (GrantUndergroundResistanceStarterPackage(events))
                            grantedAny = true;
                    }
                    _run.TriggeredScheduledOfficialEventIds.Add(meta.Id);
                }
                else
                {
                    string cardId = meta != null && !string.IsNullOrWhiteSpace(meta.CardId) ? meta.CardId : rawId.Trim();
                    if (TryExecuteDirectEffectOpeningEvent(cardId, events))
                    {
                        grantedAny = true;
                        if (meta != null)
                            _run.TriggeredScheduledOfficialEventIds.Add(meta.Id);
                        continue;
                    }
                    string queueId = meta != null ? meta.Id : rawId.Trim();
                    if (!_run.PendingOpeningEventIds.Contains(queueId, StringComparer.OrdinalIgnoreCase))
                        _run.PendingOpeningEventIds.Add(queueId);
                    _run.TriggeredScheduledOfficialEventIds.Add(queueId);
                }
            }
        }

        if (rules.SpecialModeId == ESpecialModeId.HextechAugments)
        {
            _run.PendingHextechStage = 1;
        }

        if (grantedAny)
        {
            RecalculateAurasAndSyncBoard(events);
        }
    }

    /// <summary>
    /// 跨入第 N 天（day &gt; 1）时将玩家勾选且锁定于该天的官方奇遇排入 0 耗时待执行队列（按 TriggeredScheduledOfficialEventIds 去重防读档重刷）。
    /// </summary>
    private const string ThievesGuildEncounterId = ShopEngine.ThievesGuildEncounterId;

    private void EnqueueScheduledOfficialEventsForDay(int day)
    {
        if (day <= 1) return;

        // G-02（#5979-#5980）：若前一日卖出了盗贼行会徽章（Custom_12 > 0 且 Thieves Guild 已从 ExclusionSet 解锁），
        // 在次日开局（Day+1 Hour 1 正常三选一前）自动排入独立 0 耗时事件，绝不占用正常小时数。
        if (_run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_12, 0) > 0 &&
            !_run.ExclusionSet.Contains(ThievesGuildEncounterId) &&
            (_pool.IsAssetValid(ThievesGuildEncounterId) || _repo.GetCard(ThievesGuildEncounterId) != null) &&
            !_run.PendingOpeningEventIds.Contains(ThievesGuildEncounterId, StringComparer.OrdinalIgnoreCase))
        {
            _run.PendingOpeningEventIds.Insert(0, ThievesGuildEncounterId);
        }

        var rules = _run.CustomRules;
        if (rules == null || rules.SpecialModeId == ESpecialModeId.DailyChallenge || rules.StartingOfficialEventIds is not { Count: > 0 })
            return;

        foreach (string rawId in rules.StartingOfficialEventIds)
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            var meta = OfficialStartingEventCatalog.TryResolve(rawId);
            if (meta == null || meta.TriggerDay != day) continue;
            if (!_run.TriggeredScheduledOfficialEventIds.Add(meta.Id)) continue;
            if (!_run.PendingOpeningEventIds.Contains(meta.Id, StringComparer.OrdinalIgnoreCase))
                _run.PendingOpeningEventIds.Add(meta.Id);
        }
    }

    private bool GrantUndergroundResistanceStarterPackage(List<IGameSimEvent> events)
    {
        // #31 修复：不再硬编码 Stelle 专属 Aero's Package (419fe627/19f99c8c)；
        // 从地下反抗军技能（254017cc）Ab[0] Day 1 80 组官方包裹池动态抽取当前英雄/Common 可交付商人包裹，确保全 8 英雄都能交付！
        string heroName = _run.Hero.ToString();
        var candidates = new List<BazaarCore.Models.CardTemplate>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool IsHeroCompatible(BazaarCore.Models.CardTemplate tpl, string hero)
        {
            if (tpl.Heroes == null || tpl.Heroes.Count == 0) return true;
            for (int i = 0; i < tpl.Heroes.Count; i++)
            {
                string h = tpl.Heroes[i];
                if (string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(h, hero, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        static bool HasDayOverOnePrerequisite(IReadOnlyList<RuleNode>? prereqs)
        {
            if (prereqs == null || prereqs.Count == 0) return false;
            for (int i = 0; i < prereqs.Count; i++)
            {
                var p = prereqs[i];
                var cond = p?.GetSingleCondition(JsonSerializerOptions.Default);
                if (cond != null && string.Equals(cond.Type, "TRunConditionalCurrentDay", StringComparison.OrdinalIgnoreCase))
                {
                    int reqDay = cond.CurrentDay ?? 0;
                    string op = cond.ComparisonOperator ?? string.Empty;
                    if (reqDay > 1 && op.Contains("Greater", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        var skillTpl = _repo.GetCard(OfficialStartingEventCatalog.UndergroundResistanceSkillCardId);
        if (skillTpl?.Abilities != null && skillTpl.Abilities.TryGetValue("0", out var ab0))
        {
            var groups = ab0?.Action?.SpawnContext?.Groups;
            if (groups != null)
            {
                foreach (var g in groups)
                {
                    if (g == null || HasDayOverOnePrerequisite(g.Prerequisites))
                        continue;
                    var filters = g.Filters;
                    if (filters == null) continue;
                    foreach (var f in filters)
                    {
                        if (f == null || !string.Equals(f.Type, "TSpawnFilterIdList", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var ids = f.Ids;
                        if (ids == null) continue;
                        foreach (string pid in ids)
                        {
                            if (string.IsNullOrWhiteSpace(pid) || !seenIds.Add(pid)) continue;
                            var tpl = _repo.GetCard(pid);
                            if (tpl == null || !string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!IsHeroCompatible(tpl, heroName)) continue;
                            if (_pool != null && _pool.WhitelistEnabled && !_pool.IsAssetValid(tpl.Id)) continue;
                            candidates.Add(tpl);
                        }
                    }
                }
            }
        }

        // 兜底：若模板结构异常，直接从仓库扫描带 Package 隐藏标签且当前英雄可交付的 Bronze 商人包裹
        if (candidates.Count == 0)
        {
            foreach (var tpl in _repo.CardsById.Values)
            {
                if (!string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase)) continue;
                if (tpl.HiddenTags == null || !tpl.HiddenTags.Contains("Package", StringComparer.OrdinalIgnoreCase)) continue;
                if (!IsHeroCompatible(tpl, heroName)) continue;
                if (tpl.DefaultTier != CardTier.Bronze) continue;
                if (_pool != null && _pool.WhitelistEnabled && !_pool.IsAssetValid(tpl.Id)) continue;
                if (seenIds.Add(tpl.Id))
                    candidates.Add(tpl);
            }
        }

        if (candidates.Count == 0)
            return false;

        candidates.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        int masterSeed = _run.MasterSeed != 0 ? _run.MasterSeed : _run.RngSeed;
        var pkgRng = DailyChallengeSeedGenerator.CreateStreamRng(masterSeed, "underground_pkg", 1, 1, 0);
        var pkgTpl = candidates[pkgRng.Next(candidates.Count)];

        var tier = SpawnQueryEngine.ClampToSupportedTier(pkgTpl, pkgTpl.DefaultTier);
        var ci = new CardInstance(pkgTpl, tier, enchantment: null, instanceId: _shop.NewId("itm"));
        return RegisterSpawnedCoreCard(ci, EInventorySection.Hand, preferredSlot: -1, emitSpawnEvent: true, events) != null;
    }

    /// <summary>
    /// 识别并执行无 SelectionContext 的直效官方开局活动（例如 Trophy Hunt 9ddb3457，直接通过 TTriggerOnCardSelected 发放 3 件青铜野怪战利品），
    /// 彻底避免送入 DealEncounterShelf 产空货架后被静默跳过。
    /// </summary>
    private bool TryExecuteDirectEffectOpeningEvent(string cardId, List<IGameSimEvent> events)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return false;
        var coreTpl = _repo.GetCard(cardId);
        if (coreTpl == null || !string.Equals(coreTpl.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase))
            return false;
        if (coreTpl.SelectionContext != null)
            return false;
        if (coreTpl.Abilities == null || !coreTpl.Abilities.Values.Any(a => TriggerContainsType(a.Trigger, "TTriggerOnCardSelected")))
            return false;

        var encCore = CreateEncounterCoreCard(cardId);
        if (encCore == null) return false;
        var p1Sel = BuildCorePlayerFromRun();
        var selBatch = OutOfCombatController.OnCardSelected(
            p1Sel,
            encCore,
            _repo,
            _rng,
            currentEncounterId: cardId,
            activeEncounterCard: encCore);
        ApplyOutOfCombatBatch(p1Sel, selBatch, events, syncBoardDiffs: true);
        return true;
    }

    /// <summary>
    /// 消费 PendingOpeningEventIds 队头 1 个官方开局活动（0 小时消耗），直效活动立即触发、交互活动切入原生货架。
    /// </summary>
    private bool TryStartNextPendingOpeningEventToEvents(List<IGameSimEvent> events, Outcome? splitTarget)
    {
        while (_run.PendingOpeningEventIds.Count > 0)
        {
            string rawId = _run.PendingOpeningEventIds[0];
            _run.PendingOpeningEventIds.RemoveAt(0);
            if (string.IsNullOrWhiteSpace(rawId))
                continue;

            var meta = OfficialStartingEventCatalog.TryResolve(rawId);
            if (meta != null && string.Equals(meta.GrantType, "starter_skills", StringComparison.OrdinalIgnoreCase))
            {
                SplitPendingSpawnedBeforeDeal(events, splitTarget);
                _run.ActiveOpeningEventId = meta.Id;
                _run.SelectionsMadeInCurrentContext = 0;
                _run.ParentEncounterTemplateId = null;
                _run.CurrentEncounterCoreCard = null;
                // 先切换顶栏遭遇卡（使旧卡 CardDisposed 严格位于新货架 CardDealt 与 StateTransitioned 之前），再发牌并保护该顶栏卡
                string starterEncId = _shop.ResolveValidStarterEncounterId(_run.Hero);
                ActivateEncounterCard(starterEncId, selectedCard: null, events, emitPurchaseIfSelected: false);
                var starterActive = DetachActiveEncounterCardForShelfOp();
                try
                {
                    events.AddRange(_shop.DealStarterSkills(3));
                }
                finally
                {
                    RestoreActiveEncounterCardAfterShelfOp(starterActive);
                }
                if (starterActive == null && !string.IsNullOrEmpty(_run.CurrentEncounterId))
                {
                    ActivateEncounterCard(_run.CurrentEncounterId, selectedCard: null, events, emitPurchaseIfSelected: false);
                }
                return true;
            }

            string cardId = meta != null && !string.IsNullOrWhiteSpace(meta.CardId) ? meta.CardId : rawId.Trim();
            if (_repo.GetCard(cardId) == null && _pool.Get(cardId) == null)
                continue;

            // 兜底直效型官方活动（如运行时动态入队的 Trophy Hunt）：直接结算其 OnCardSelected 效果后继续消费队列
            if (TryExecuteDirectEffectOpeningEvent(cardId, events))
            {
                SplitPendingSpawnedBeforeDeal(events, splitTarget);
                continue;
            }

            bool isPartnerPortal = string.Equals(cardId, OfficialStartingEventCatalog.PartnerPortalCardId, StringComparison.OrdinalIgnoreCase);
            if (isPartnerPortal && _run.CustomRules.AllowMultiplePartnerPortals)
            {
                _run.ExclusionSet.Remove(OfficialStartingEventCatalog.PartnerPortalCardId);
            }

            SplitPendingSpawnedBeforeDeal(events, splitTarget);
            _run.ActiveOpeningEventId = meta?.Id ?? cardId;
            _run.SelectionsMadeInCurrentContext = 0;
            _run.ParentEncounterTemplateId = cardId;
            var openingEncCore = CreateEncounterCoreCard(cardId);
            _run.CurrentEncounterCoreCard = openingEncCore;

            // G-02（#5979-#5980）：次日独立弹出的盗贼行会（Thieves Guild）须同步执行其 TTriggerOnCardSelected
            // （将其自身重新加入 ExclusionSet 并将 Custom_12 减 1），避免跨天反复弹出。
            if (openingEncCore != null &&
                string.Equals(cardId, ThievesGuildEncounterId, StringComparison.OrdinalIgnoreCase) &&
                openingEncCore.Template.Abilities.Values.Any(a =>
                    string.Equals(a.Trigger?.Type, "TTriggerOnCardSelected", StringComparison.OrdinalIgnoreCase)))
            {
                var p1OpeningSel = BuildCorePlayerFromRun();
                var openingSelBatch = OutOfCombatController.OnCardSelected(
                    p1OpeningSel, openingEncCore, _repo, _rng, currentEncounterId: cardId, activeEncounterCard: openingEncCore);
                ApplyOutOfCombatBatch(p1OpeningSel, openingSelBatch, events, syncBoardDiffs: true);
            }

            var shelfEvents = DealEncounterShelfPreservingActiveEncounter(
                cardId,
                isReroll: false,
                playerState: BuildCorePlayerFromRun(),
                ownedMaxTiers: _run.GetOwnedMaxTiers());

            if (_run.SelectionSet.Count == 0)
            {
                _run.ActiveOpeningEventId = null;
                _run.ParentEncounterTemplateId = null;
                _run.CurrentEncounterCoreCard = null;
                continue;
            }

            // 先追加顶栏遭遇卡切换事件（旧顶栏卡 CardDisposed 必须严格早于新货架 CardDealt 与 StateTransitioned），再追加货架事件
            var activeEncEvents = new List<IGameSimEvent>();
            ActivateEncounterCard(cardId, selectedCard: null, activeEncEvents, emitPurchaseIfSelected: false);
            events.AddRange(activeEncEvents);
            events.AddRange(shelfEvents);
            int custom13BeforePortal = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_13, 0);
            TriggerOnEncounterEnteredAndDealt(cardId, events);
            // P2 隔离保护：Partner Portal 仅在非微缩世界时开局/重入，避免其 Ab[0] Custom_13 += 1 与微缩世界 Depleted Device / You Awaken Later 串扰
            if (isPartnerPortal && !string.Equals(_run.ActiveReplacementSetId, CardPool.ReplacementSetTinyWorldId, StringComparison.OrdinalIgnoreCase))
            {
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Custom_13, custom13BeforePortal);
            }
            return true;
        }
        return false;
    }

    private void EnterPendingHextechSelectionToEvents(List<IGameSimEvent> events, Outcome? splitTarget)
    {
        SplitPendingSpawnedBeforeDeal(events, splitTarget);
        int stage = Math.Max(1, _run.PendingHextechStage);
        // 清空可能因开局活动深层战斗/战利品路径残留的 ActiveOpeningEventId，防止后续正常商店误按开局活动 0 小时退场
        _run.ActiveOpeningEventId = null;
        _run.SelectionsMadeInCurrentContext = 0;
        _run.ParentEncounterTemplateId = null;
        _run.CurrentEncounterCoreCard = null;
        // 先挂载海克斯锚点顶栏卡（确保旧顶栏卡 CardDisposed 排在新海克斯 CardDealt 与 StateTransitioned 之前），再发牌并保护该顶栏卡
        string anchorEncId = _shop.ResolveValidStarterEncounterId(_run.Hero);
        ActivateEncounterCard(anchorEncId, selectedCard: null, events, emitPurchaseIfSelected: false);
        var hexActive = DetachActiveEncounterCardForShelfOp();
        try
        {
            events.AddRange(_shop.DealHextechAugmentOffer(stage, isReroll: false));
        }
        finally
        {
            RestoreActiveEncounterCardAfterShelfOp(hexActive);
        }
        if (hexActive == null && !string.IsNullOrEmpty(_run.CurrentEncounterId))
        {
            ActivateEncounterCard(_run.CurrentEncounterId, selectedCard: null, events, emitPurchaseIfSelected: false);
        }
    }

    /// <summary>
    /// 结算玩家刚选中的海克斯强化即时收益（金币/收入/生命上限/声望/槽位解锁/跨英雄赠卡/带附魔金卡/搭档传送门/经验/直接升级）。
    /// </summary>
    private void ApplyHextechInstantEffects(HextechAugmentMetadata aug, List<IGameSimEvent> events, HashSet<string> dirtyCardIds)
    {
        if (aug.InstantGold != 0)
        {
            MutatePlayerGold(aug.InstantGold, events, trackCustom3OnGain: aug.InstantGold > 0);
        }

        if (aug.InstantIncome != 0)
        {
            _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Income, aug.InstantIncome, minBase: 0);
            if (aug.InstantIncome > 0)
                events.Add(new GameSimEventPlayerIncomeGained((uint)aug.InstantIncome));
        }

        if (aug.InstantMaxHealth != 0)
        {
            int nextMax = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.HealthMax, aug.InstantMaxHealth, minBase: 50);
            int curHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, nextMax);
            int nextHp = aug.InstantMaxHealth > 0
                ? Math.Min(nextMax, curHp + aug.InstantMaxHealth)
                : Math.Clamp(curHp, 1, nextMax);
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, nextHp);
        }

        if (aug.InstantPrestige != 0)
        {
            int curPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
            int nextPrestige = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Prestige, aug.InstantPrestige, minBase: 1);
            if (nextPrestige != curPrestige)
                events.Add(new GameSimEventPlayerPrestigeChanged(nextPrestige - curPrestige));
        }

        if (aug.InstantUnlockAllSlots || aug.InstantUnlockSlots > 0)
        {
            UnlockHandSlotsForHextech(aug.InstantUnlockAllSlots ? 10 : aug.InstantUnlockSlots, events);
        }

        if (aug.InstantCrossHeroItems > 0)
        {
            GrantRandomBonusItemsForHextech(aug.InstantCrossHeroItems, crossHeroOnly: true, forceGoldEnchanted: false, aug.Id, events);
        }

        if (aug.InstantEnchantedGoldItems > 0)
        {
            GrantRandomBonusItemsForHextech(aug.InstantEnchantedGoldItems, crossHeroOnly: false, forceGoldEnchanted: true, aug.Id, events);
        }

        if (aug.InstantTriggerPartnerPortal)
        {
            bool canOpenPartnerPortal = _run.CustomRules.AllowMultiplePartnerPortals
                || !_run.ExclusionSet.Contains(OfficialStartingEventCatalog.PartnerPortalCardId);
            if (canOpenPartnerPortal && _repo.GetCard(OfficialStartingEventCatalog.PartnerPortalCardId) != null)
            {
                _run.PendingOpeningEventIds.Insert(0, OfficialStartingEventCatalog.PartnerPortalId);
            }
            else
            {
                MutatePlayerGold(15, events, trackCustom3OnGain: true);
                GrantRandomBonusItemsForHextech(2, crossHeroOnly: true, forceGoldEnchanted: false, aug.Id + "_fb", events);
            }
        }

        if (aug.InstantExperience > 0)
        {
            GrantExperienceToList(events, aug.InstantExperience, EExperienceType.Item);
        }

        if (aug.InstantLevelUp > 0)
        {
            ApplyDirectLevelUps(aug.InstantLevelUp, events, dirtyCardIds, EExperienceType.Item);
        }

        // H1 专项海克斯即时效果（77 枚扩展）
        if (string.Equals(aug.Id, "hex_s_potion_belt", StringComparison.OrdinalIgnoreCase))
        {
            // BUG-JBMR：炼金腰带描述为「立即获赠 1 瓶随机白银药水」；严格限定 Potion 标签与 Silver 阶（若当前英雄池无药水则放宽至全英雄可生成药水池，绝不退化成广告牌等无关物品）
            GrantRandomBonusItemsForHextechFiltered(1, crossHeroOnly: false, forceGoldEnchanted: false, aug.Id, events, requiredTag: "Potion", forcedTier: CardTier.Silver);
        }
        else if (string.Equals(aug.Id, "hex_g_black_market_loan", StringComparison.OrdinalIgnoreCase))
        {
            _run.HextechLoanZeroIncomeDaysRemaining = Math.Max(_run.HextechLoanZeroIncomeDaysRemaining, 3);
        }
        else if (string.Equals(aug.Id, "hex_p_blood_pact", StringComparison.OrdinalIgnoreCase))
        {
            int curPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
            int nextPrestige = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Prestige, -5, minBase: 1);
            if (nextPrestige != curPrestige)
                events.Add(new GameSimEventPlayerPrestigeChanged(nextPrestige - curPrestige));
            // 血契豪赌描述为「立刻获赠 2 件当前天数高 1 阶的随机附魔物品」：按本库天数自然品阶上浮 1 阶（Day 1-2 白银 / Day 3-5 黄金 / Day 6+ 钻石）
            CardTier oneTierAboveDay = _run.Day <= 2
                ? CardTier.Silver
                : (_run.Day <= 5 ? CardTier.Gold : CardTier.Diamond);
            GrantRandomBonusItemsForHextechFiltered(
                2,
                crossHeroOnly: false,
                forceGoldEnchanted: true,
                aug.Id,
                events,
                requiredTag: null,
                forcedTier: oneTierAboveDay);
        }
        else if (string.Equals(aug.Id, "hex_s_full_refund", StringComparison.OrdinalIgnoreCase))
        {
            _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Income, -1, minBase: 0);
            // Bug-04：拾取「全额退货」后立即重算全部已持有物品的权威卖价并强制同步至客户端卡面
            foreach (var ownedItem in _run.Cards.Values)
            {
                if (ownedItem.Owner != ECombatantId.Player || ownedItem.Type != ECardType.Item)
                    continue;
                int updatedSell = _run.ResolveAuthoritativeSellPrice(ownedItem, _repo.GameMode.StandardPrices);
                if (!ownedItem.Attributes.TryGetValue(ECardAttributeType.SellPrice, out int curSell) || curSell != updatedSell)
                {
                    ownedItem.Attributes[ECardAttributeType.SellPrice] = updatedSell;
                    ownedItem.PendingForceSyncAttributes[ECardAttributeType.SellPrice] = updatedSell;
                    dirtyCardIds.Add(ownedItem.InstanceId);
                }
            }
        }
        else if (string.Equals(aug.Id, HextechAugmentCatalog.QuestMasterId, StringComparison.OrdinalIgnoreCase))
        {
            // 速成宗师（hex_g_quest_master）：选到瞬间立即将手上/背包内已达到减半进度需求的存量物品任务（如 5/8 腐朽圣像）
            // 当场结算完成，并同步拉齐进度至原始 Target 与下发完成奖励事件。
            var p1Quest = BuildCorePlayerFromRun();
            var questBatch = OutOfCombatController.ReconcileQuestsForQuestMaster(
                p1Quest,
                _repo,
                _rng,
                activeEncounterCard: _run.CurrentEncounterCoreCard,
                selectionCards: CollectSelectionCoreCards(),
                forceQuestMaster: true);
            ApplyOutOfCombatBatchWithDirty(p1Quest, questBatch, events, syncBoardDiffs: true, dirtyCardIds: dirtyCardIds);
        }

        RecalculateAurasAndSyncBoard(events, dirtyCardIds);
        if (string.Equals(aug.Id, "hex_p_pocket_fold", StringComparison.OrdinalIgnoreCase))
        {
            ReconcileAndVerifyBoardInvariants("HextechPocketFold", dirtyCardIds, events);
        }
    }

    private bool IsSelectedHour3RightmostMonster(RunState.CardEntry? selectedCard)
    {
        if (selectedCard == null || _run.Hour != 3 || !selectedCard.Socket.HasValue)
            return false;
        int maxSocket = -1;
        int monsterCount = 0;
        foreach (var selId in _run.SelectionSet)
        {
            if (_run.Cards.TryGetValue(selId, out var c) && c.Type == ECardType.CombatEncounter && c.Socket.HasValue)
            {
                monsterCount++;
                int sock = (int)c.Socket.Value;
                if (sock > maxSocket) maxSocket = sock;
            }
        }
        return monsterCount >= 2 && (int)selectedCard.Socket.Value == maxSocket;
    }

    private bool IsWarForgedHighDifficultyMonster(CardPool.CardTemplate? encTpl, bool isBossRush)
    {
        if (_run.LastSelectedMonsterWasHighDifficulty || isBossRush)
            return true;
        if (!string.IsNullOrEmpty(_run.ActiveExpeditionId) || !string.IsNullOrEmpty(_run.ActiveReplacementSetId))
            return true;
        if (encTpl != null)
        {
            var coreTpl = _repo.GetCard(encTpl.Id);
            if (coreTpl != null)
            {
                if (coreTpl.RewardCombatXp >= 4)
                    return true;
                if (coreTpl.StartingTier is "Gold" or "Diamond" or "Legendary")
                    return true;
                if (!string.IsNullOrEmpty(coreTpl.InternalName) &&
                    (coreTpl.InternalName.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                     coreTpl.InternalName.Contains("Temple", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 棱彩海克斯「大宗批发（hex_p_bulk_wholesale）」：
    /// 仅在商店购买物品（Item、非免费/战利品/升级）成功后触发；
    /// 若当日触发次数 &lt; 2 且储藏箱（Stash）有足够空间，按 35% 概率在储藏箱额外免费生成 1 张同品阶、无附魔的副本；
    /// 储藏箱已满时不触发且不扣除当日次数。
    /// </summary>
    private void TryApplyBulkWholesaleOnShopPurchase(
        RunState.CardEntry boughtEntry,
        CardInstance boughtCore,
        bool wasFreeCandidate,
        List<IGameSimEvent> events,
        HashSet<string> dirtyCardIds)
    {
        if (!StartSelectionDone) return;
        if (_run.State != ERunState.Encounter) return;
        if (boughtEntry.Type != ECardType.Item) return;
        if (_run.SelectionRules.SelectionIsFree || wasFreeCandidate) return;
        if (!HextechAugmentCatalog.CanTriggerBulkWholesale(_run.ActiveHextechIds, _run.HextechWholesaleDailyProcs, hasStashSpace: true))
            return;

        var cloneCore = new CardInstance(boughtCore.Template, boughtCore.Tier, enchantment: null, _shop.NewId("itm"));
        EnsureMetadataOverridesInitialized();
        _run.MetadataOverrides?.ApplyToCard(cloneCore);

        _run.StashGrid.UnlockedMask = 1023;
        bool hasStashSpace = _run.StashGrid.CountFreeUnlockedSlots() >= cloneCore.SlotWidth;
        if (!HextechAugmentCatalog.TryRollBulkWholesaleTrigger(
                _run.ActiveHextechIds,
                _run.HextechWholesaleDailyProcs,
                hasStashSpace,
                _rng))
        {
            return;
        }

        var spawned = RegisterSpawnedCoreCardCore(
            cloneCore,
            EInventorySection.Stash,
            preferredSlot: -1,
            emitSpawnEvent: true,
            events,
            allowSectionFallback: false);
        if (spawned == null)
            return;

        _run.HextechWholesaleDailyProcs++;
        dirtyCardIds.Add(spawned.InstanceId);
        RecalculateAurasAndSyncBoard(events, dirtyCardIds);
        LogBoardAudit(
            "HextechBulkWholesale",
            spawned.InstanceId,
            spawned.TemplateId.ToString(),
            "ShopCopy",
            $"{spawned.Section}:{spawned.Socket} (daily={_run.HextechWholesaleDailyProcs}/{HextechAugmentCatalog.BulkWholesaleDailyLimit})");
    }

    private void ApplyLavishSpenderOnShopSpend(int goldSpent, List<IGameSimEvent> events, HashSet<string> dirtyCardIds)
    {
        if (goldSpent <= 0 || !_run.ActiveHextechIds.Contains("hex_p_infinite_wealth", StringComparer.OrdinalIgnoreCase))
            return;
        _run.HextechLavishSpenderGoldSpent += goldSpent;
        int procs = _run.HextechLavishSpenderGoldSpent / 10;
        if (procs <= 0) return;
        _run.HextechLavishSpenderGoldSpent -= procs * 10;

        var handItems = _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand && c.Type == ECardType.Item)
            .OrderBy(c => c.Socket ?? EContainerSocketId.Socket_0)
            .ToList();
        if (handItems.Count == 0) return;

        string[] attrs = ["DamageAmount", "ShieldApplyAmount", "BurnApplyAmount", "PoisonApplyAmount"];
        for (int i = 0; i < procs; i++)
        {
            var picked = handItems[_rng.Next(handItems.Count)];
            var core = EnsureCoreCard(picked);
            var existing = attrs.Where(a => core.GetAttribute(a) > 0).ToList();
            string chosenAttr = existing.Count > 0 ? existing[_rng.Next(existing.Count)] : "DamageAmount";
            core.ModifyAttribute(chosenAttr, "Add", 5, DurationTarget.Permanent);
            core.MarkAttributeDirty();
            events.AddRange(_run.SyncEntryFromCoreCardAndDiff(picked, _repo.GameMode.StandardPrices, emitAuraRefreshEvent: false));
            dirtyCardIds.Add(picked.InstanceId);
        }
    }

    private void ApplyObsidianForgingMorningEnchant(List<IGameSimEvent> events)
    {
        var handItems = _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Section == EInventorySection.Hand && c.Type == ECardType.Item)
            .OrderBy(c => c.Socket ?? EContainerSocketId.Socket_0)
            .ToList();
        foreach (var entry in handItems)
        {
            var core = EnsureCoreCard(entry);
            if (core.NonTinyEnchantmentCount > 0) continue;
            string? ench = ShopEngine.PickRandomLegalEnchantment(core.Template, _rng);
            if (string.IsNullOrWhiteSpace(ench)) continue;
            var morningMut = EnchantmentConvergenceHub.ApplyToEntry(
                _run,
                entry,
                ench,
                DurationTarget.Permanent,
                preventOverride: true,
                maxSlotsOverride: GetMaxEnchantmentSlots(),
                events: events,
                emitCardEnchantedEvent: true);
            if (!morningMut.Applied) continue;
            events.AddRange(_run.SyncEntryFromCoreCardAndDiff(entry, _repo.GameMode.StandardPrices));
            RecalculateAurasAndSyncBoard(events);
            break;
        }
    }

    private RunState.CardEntry CreateTransientPlayerPhantomEntry(CardInstance phantom)
    {
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var entry = CreateTransientOpponentEntry(
            phantom,
            ECardType.Item,
            EInventorySection.Hand,
            (EContainerSocketId)Math.Clamp(phantom.StartSlot, 0, 9),
            usedIds);
        entry.Owner = ECombatantId.Player;
        return entry;
    }

    private void UnlockHandSlotsForHextech(int countToUnlock, List<IGameSimEvent> events)
    {
        if (countToUnlock <= 0) return;
        // 按原版从中间向两侧对称展开顺序解锁手牌槽（2, 7, 1, 8, 0, 9, 3, 4, 5, 6）
        int[] unlockOrder = [2, 7, 1, 8, 0, 9, 3, 4, 5, 6];
        var newlyUnlocked = new HashSet<EContainerSocketId>();
        foreach (int slot in unlockOrder)
        {
            if (newlyUnlocked.Count >= countToUnlock) break;
            ushort bit = (ushort)(1 << slot);
            if ((_run.UnlockedSlots & bit) == 0)
            {
                _run.UnlockedSlots |= bit;
                newlyUnlocked.Add((EContainerSocketId)slot);
            }
        }
        if (newlyUnlocked.Count > 0)
        {
            _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
            _run.HandSocketUnlockMask = _run.UnlockedSlots;
            events.Add(new GameSimEventSocketsUnlocked(newlyUnlocked, _run.UnlockedSlots, EInventorySection.Hand));
        }
    }

    private void GrantRandomBonusItemsForHextech(
        int count,
        bool crossHeroOnly,
        bool forceGoldEnchanted,
        string seedSalt,
        List<IGameSimEvent> events)
        => GrantRandomBonusItemsForHextechFiltered(count, crossHeroOnly, forceGoldEnchanted, seedSalt, events, requiredTag: null, forcedTier: null);

    private void GrantRandomBonusItemsForHextechFiltered(
        int count,
        bool crossHeroOnly,
        bool forceGoldEnchanted,
        string seedSalt,
        List<IGameSimEvent> events,
        string? requiredTag,
        CardTier? forcedTier)
    {
        string heroName = _run.Hero == EHero.Common ? "Vanessa" : _run.Hero.ToString();
        int masterSeed = _run.MasterSeed != 0 ? _run.MasterSeed : _run.RngSeed;
        var rng = DailyChallengeSeedGenerator.CreateStreamRng(masterSeed, "hex_grant_" + seedSalt, Math.Max(1, (int)_run.Day), Math.Max(1, (int)_run.Hour), _run.ActiveHextechIds.Count);

        static bool HasRequiredTag(CardPool.CardTemplate c, string tag)
            => c.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)
            || c.HiddenTags.Contains(tag, StringComparer.OrdinalIgnoreCase);

        var baseCandidates = _pool.AllItems
            .Where(c => _pool.IsPlayerSpawnable(c)
                && (string.IsNullOrEmpty(requiredTag) || HasRequiredTag(c, requiredTag))
                && (!forceGoldEnchanted || ShopEngine.HasLegalEnchantment(_repo.GetCard(c.Id))))
            .ToList();

        var pool = baseCandidates
            .Where(c => crossHeroOnly
                ? c.Heroes.Any(h => HeroNames.PlayableHeroes.Contains(h, StringComparer.OrdinalIgnoreCase)
                                 && !string.Equals(h, heroName, StringComparison.OrdinalIgnoreCase))
                : (c.Heroes.Length == 0
                    || c.Heroes.Contains(heroName, StringComparer.OrdinalIgnoreCase)
                    || _run.CustomRules.SpecialModeId == ESpecialModeId.CrossHeroMayhem))
            .ToList();

        // 若指定了必填标签（如 Potion）但当前英雄池无匹配物品（如 Pygmalien），放宽至全英雄可生成同标签池，严禁丢掉标签退化为随机杂物
        if (pool.Count == 0 && !string.IsNullOrEmpty(requiredTag))
        {
            pool = baseCandidates;
        }

        for (int i = 0; i < count && pool.Count > 0; i++)
        {
            var pick = pool[rng.Next(pool.Count)];
            pool.Remove(pick);
            var coreTpl = _repo.GetCard(pick.Id);
            if (coreTpl == null) continue;

            var targetTier = forcedTier ?? (forceGoldEnchanted
                ? CardTier.Gold
                : (_run.Day >= 4 ? CardTier.Gold : CardTier.Silver));
            var clampedTier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, targetTier);

            string? ench = null;
            if (forceGoldEnchanted || _run.CustomRules.HasMutator(MutatorCatalog.AllEnchanted))
            {
                // P1-1：统一复用 ShopEngine.PickRandomLegalEnchantment，绝不塞废附魔（Mystical/Ethereal），绝不伪造附魔，保留合法 Tiny
                ench = ShopEngine.PickRandomLegalEnchantment(coreTpl, rng);
            }

            var ci = new CardInstance(coreTpl, clampedTier, ench, _shop.NewId("itm"));
            var registered = RegisterSpawnedCoreCard(ci, EInventorySection.Hand, preferredSlot: -1, emitSpawnEvent: true, events);
            if (registered == null)
            {
                // P1-1：手牌与仓库全满时按单一权威卖价自动折卖入账并产出金币变更触发，绝不静默吞卡
                var overflowEntry = new RunState.CardEntry
                {
                    InstanceId = ci.InstanceId,
                    TemplateId = Guid.TryParse(coreTpl.Id, out var g) ? g : Guid.Empty,
                    Type = ECardType.Item,
                    Size = ShopEngine.ParseSize(coreTpl.Size),
                    Tier = ShopEngine.ParseTier(clampedTier.ToString()),
                    CoreCard = ci,
                };
                int autoSellGold = RunState.ResolveAuthoritativeSellPrice(
                    overflowEntry,
                    ci,
                    _repo.GameMode.StandardPrices,
                    _run.CustomRules,
                    _run.ActiveHextechIds);
                if (autoSellGold > 0)
                {
                    MutatePlayerGold(autoSellGold, events, trackCustom3OnGain: true);
                }
                LogBoardAudit("HextechBonusOverflow", seedSalt, coreTpl.Id, "AutoSell", $"+{autoSellGold}g");
            }
        }
    }

    public Outcome Handle(INetCommand command)
    {
        lock (_run.SyncRoot)
        {
            return HandleCore(command);
        }
    }

    private Outcome HandleCore(INetCommand command)
    {
        _shop.ActiveRules = _run.CustomRules;
        if (_runEnded || _run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
        {
            // P1-26：终局态严格禁止原地 cheat restart（避免与 SQLite 已完结状态及客户端 EndRunAppState 脱节）
            return NotAllowed($"对局已结束（{_run.State}），无法执行指令 {command.GetType().Name}");
        }

        var wireSnapshotBefore = WireProtocolReconciler.WireFrameSnapshot.Capture(_run);
        _synthesizedEncounterCardThisCommand = false;
        _needsTailStateSyncThisCommand = false;
        _pendingDeferredPostResponseActions = null;
        try
        {
            var outcome = command switch
            {
                SelectItemCommand c => OnSelectItem(c),
                MoveItemCommand c => OnMoveItem(c),
                SelectSkillCommand c => OnSelectSkill(c),
                SelectEncounterCommand c => OnSelectEncounter(c),
                RerollCommand => OnReroll(),
                ExitCurrentStateCommand => OnExitState(),
                SellCardCommand c => OnSell(c),
                CommitToPedestalCommand c => OnCommitPedestal(c),
                CheatCommand c => OnCheat(c),
                AbandonRunCommand => OnAbandon(),
                _ => Err("暂不支持的指令类型：" + command.GetType().Name),
            };
            if (outcome.Error == null)
            {
                WireProtocolReconciler.ReconcileCommandExit(
                    _run,
                    outcome,
                    in wireSnapshotBefore,
                    _runEnded,
                    _synthesizedEncounterCardThisCommand,
                    _needsTailStateSyncThisCommand,
                    () => _shop.HasRemainingMonsterLootCandidates(),
                    (evs, dirty) => ReconcileShelfEntriesAuraDiffs(evs, dirty),
                    commandName: command.GetType().Name);

                if (!_run.TendencyLocked &&
                    (_run.Day > 1 || _run.Hour > 1 || _run.StartSelectionDone || _run.SelectionsMadeInCurrentContext > 0))
                {
                    _run.TendencyLocked = true;
                }
                _run.BumpStateVersion();
            }
            if (_pendingDeferredPostResponseActions is { Count: > 0 })
            {
                outcome.DeferredPostResponseActions = _pendingDeferredPostResponseActions;
                _pendingDeferredPostResponseActions = null;
            }
            return outcome;
        }
        finally
        {
            _synthesizedEncounterCardThisCommand = false;
            _needsTailStateSyncThisCommand = false;
            _pendingDeferredPostResponseActions = null;
            _rr.Checkpoint();
            _run.PublishPublicSummary();
        }
    }

    /// <summary>
    /// S-P1-1 / S-P1-2：检测单个 GameSim 帧内是否存在客户端事件顺序倒置高危组合：
    /// 1) 同帧兼有 SocketsUnlocked 与落入玩家 Hand/Stash 的 CardSpawned（先 Spawn 后 Unlock 易被旧掩码拒放）；
    /// 2) 同帧兼有“非新产卡自身”的同容器玩家区 CardMoved（邻卡挤位）与玩家区 CardSpawned（先 Spawn 后 Move 会触发 TryAddToContainer(force:true) 误删旧邻卡）。
    /// 排除自移动（mv.InstanceId == sp.InstanceId）与跨容器移动（Hand vs Stash），根除 B011/B013 买产卡商品或吃糖果时的多余 GameStateSync。
    /// </summary>
    public static bool FrameNeedsTailStateSyncForClientOrdering(IReadOnlyList<IGameSimEvent>? frameEvents)
        => WireProtocolReconciler.FrameNeedsTailStateSyncForClientOrdering(frameEvents);

    public static void CoalesceBoardOverriddenEvents(List<IGameSimEvent> events, string? boardIdBeforeCommand)
        => WireProtocolReconciler.CoalesceBoardOverriddenEvents(events, boardIdBeforeCommand);

    private void EnsureEmptyShelfNeverDeadlocks()
        => WireProtocolReconciler.EnsureEmptyShelfNeverDeadlocks(_run, _runEnded, () => _shop.HasRemainingMonsterLootCandidates());

    /// <summary>P2-11：官方客户端 NetErrorHandler 静默忽略锦标赛等待轮询的精确英文白名单文案。</summary>
    public const string OfficialTournamentPvpWaitMessage = "Waiting for the remaining tournament players to finish PvP.";

    private static string ResolveErrorMessageId(string? explicitId, string prefix)
        => !string.IsNullOrWhiteSpace(explicitId)
            ? explicitId
            : $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}";

    private static Outcome Err(string msg, string? messageId = null) => new()
    {
        Error = new NetMessageError(ResolveErrorMessageId(messageId, "err"), EResponseErrorType.Error, msg),
    };

    private static Outcome NotFound(string what, string? messageId = null) => new()
    {
        Error = new NetMessageError(ResolveErrorMessageId(messageId, "not_found"), EResponseErrorType.NotFound, what),
    };

    private static Outcome NotAllowed(string what, string? messageId = null) => new()
    {
        Error = new NetMessageError(ResolveErrorMessageId(messageId, "not_allowed"), EResponseErrorType.NotAllowed, what),
    };

    // ── 选卡 / 买卡 / 二合一升阶 / EncounterStep 分流 ───────────────────────

    private Outcome OnSelectItem(SelectItemCommand cmd)
    {
        string id = cmd.InstanceId.Value;
        if (string.IsNullOrEmpty(id)) return NotFound("卡牌实例 ID 不能为空");
        if (!_run.Cards.TryGetValue(id, out var card)) return NotFound("未找到对应卡牌：" + id);

        if (_runEnded || _run.State is ERunState.Combat or ERunState.PVPCombat
            or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
        {
            return NotAllowed($"当前状态（{_run.State}）不允许操作卡牌");
        }

        // 已在玩家手上的卡 → 换位（并重算光环）
        if (card.Owner == ECombatantId.Player)
        {
            return MoveOwnedCard(card, cmd.TargetSockets, cmd.Section ?? card.Section ?? EInventorySection.Hand);
        }

        if (_run.State == ERunState.Pedestal)
            return NotAllowed($"祭坛状态下无法选择未持有的卡牌：{id}");
        if (!_run.SelectionSet.Contains(id))
            return NotAllowed($"卡牌 {id} 不在当前可选列表中");

        // 若命令行/脚本通过 SelectItemCommand 点选 EncounterStep 或遭遇卡，统一校验状态后交由对应处理器
        if (card.Type == ECardType.EncounterStep)
        {
            if (_run.State is not (ERunState.Encounter or ERunState.LevelUp or ERunState.Loot))
                return NotAllowed($"当前状态（{_run.State}）无法选择奇遇分支 {id}");
            if (_shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext))
                return NotAllowed("当前阶段已达到最大选择次数");
            return ExecuteEncounterStepSelection(card);
        }
        if (card.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter)
        {
            if (_run.State is not (ERunState.Choice or ERunState.LevelUp or ERunState.Encounter))
                return NotAllowed($"当前状态（{_run.State}）无法直接选择遭遇卡 {id}");
            return ExecuteEncounterCardSelection(card);
        }

        if (_run.State is not (ERunState.Encounter or ERunState.Loot or ERunState.LevelUp))
            return NotAllowed($"当前状态（{_run.State}）无法购买或选择卡牌 {id}");
        if (_shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext))
            return NotAllowed("当前阶段已达到最大选择次数");

        // 候选区技能卡
        if (card.Type == ECardType.Skill)
        {
            return EquipCandidateSkill(card, isStarterOrFree: !StartSelectionDone || _run.SelectionRules.SelectionIsFree);
        }

        var o = new Outcome();

        // P0-22：买价直接以权威卡面 BuyPrice 为唯一真相（商店折扣与词条调价均已写入 CoreCard 并同步至卡面），移除 _activeShelfDiscounts 旁路
        int buyPrice = _run.SelectionRules.SelectionIsFree
            ? 0
            : Math.Max(0, card.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0));
        int gold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        if (gold < buyPrice) return NotAllowed($"金币不足：需要 {buyPrice}，当前仅有 {gold}");

        // 检查是否可与玩家已有同名同阶物品二合一升阶
        var fuseTarget = FindFuseTarget(card);
        if (fuseTarget != null)
        {
            int goldBeforeFuse = gold;
            if (buyPrice > 0)
                _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Gold, -buyPrice, minBase: 0);
            int goldAfterFuseSpend = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
            _run.SelectionSet.Remove(id);
            if (_run.BlindBoxInstanceIds.Remove(id))
                _run.VisualBindingsRevision++;
            _run.Cards.Remove(id); // 客户端 OnCardFusedHandler 自行清理选中源卡控制器
            if (_run.State == ERunState.Loot)
                _shop.ConsumeMonsterLootSelection(card);

            ETier nextTier = CanCardUpgrade(fuseTarget, out var computedNextTier)
                ? computedNextTier
                : fuseTarget.Tier + 1;
            // D1-P2-04 & Layer 1B 唯一收口：按有效附魔槽位上限合并双方永久附魔，按完整内容键变化判定递增 VisualBindingsRevision
            EnsureCoreCard(fuseTarget);
            var fuseEnchResult = EnchantmentConvergenceHub.MergeOnFusion(_run, fuseTarget, card);
            EEnchantmentType? finalEnchantment = fuseTarget.Enchantment
                ?? EnchantmentConvergenceHub.ParseEnchantmentOrNull(fuseEnchResult.EffectivePrimaryEnchantment);
            bool enchantmentChanged = fuseEnchResult.PrimaryChanged || fuseEnchResult.ExtraEnchantmentsChanged;
            // P2-48 & D1-P2-04：升阶前通过 CardInstance.MergeFromFusedCard 统一合入非价格类永久属性（Add/Mult/AdditiveMult）、标签与任务进度
            MergeShelfPermanentModifiersIntoFuseTarget(card, fuseTarget);
            UpgradeCardEntryToTier(fuseTarget, nextTier, o.DirtyCardIds, o.Events);
            _run.SelectionsMadeInCurrentContext++;

            // P0-19 & P1-38：物品二合一融合只发 CardFused + CardDisposed，不向源卡发 CardPurchased，
            // 也不在同帧重发 CardUpgraded/CardEnchanted（规避 EnchantManager 抢锁与重复播放升级 VFX）
            o.Events.Add(new GameSimEventCardFused(id, fuseTarget.InstanceId, nextTier, finalEnchantment));
            o.Events.Add(new GameSimEventCardDisposed(id, ECardDisposalReason.Cleared));

            // 触发购买钩子 + 升阶钩子 + 附魔钩子 + 全局光环重算与全盘同步（P0-3：传透货架卡激活商店光环；凡从货架/宝箱/战利品/升级拖入融合均视作购买，统一抑制 Upgraded 防双触）
            if (StartSelectionDone)
                _run.TrackItemPurchasedTags(card, card.CoreCard ?? fuseTarget.CoreCard);
            if (fuseTarget.CoreCard != null)
            {
                bool suppressUpgradedBecausePurchased = true;
                var selCards = CollectSelectionCoreCards();
                var p1Buy = BuildCorePlayerFromRun();
                var buyBatch = OutOfCombatController.OnItemPurchased(
                    p1Buy, fuseTarget.CoreCard, _repo, _rng, _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard,
                    isFree: _run.SelectionRules.SelectionIsFree,
                    isFusion: true,
                    selectionCards: selCards);
                ApplyOutOfCombatBatch(p1Buy, buyBatch, o.Events, syncBoardDiffs: false);

                var p1Upg = BuildCorePlayerFromRun();
                var upgBatch = OutOfCombatController.OnCardUpgraded(
                    p1Upg, fuseTarget.CoreCard, _repo, _rng, isFusion: suppressUpgradedBecausePurchased,
                    currentEncounterId: _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard,
                    selectionCards: selCards);
                ApplyOutOfCombatBatch(p1Upg, upgBatch, o.Events, syncBoardDiffs: false);

                if (enchantmentChanged)
                {
                    var p1Ench = BuildCorePlayerFromRun();
                    var enchBatch = OutOfCombatController.OnCardEnchanted(
                        p1Ench, fuseTarget.CoreCard, _repo, _rng,
                        currentEncounterId: _run.CurrentEncounterId,
                        activeEncounterCard: _run.CurrentEncounterCoreCard,
                        selectionCards: selCards);
                    ApplyOutOfCombatBatch(p1Ench, enchBatch, o.Events, syncBoardDiffs: false);
                }
            }

            if (buyPrice > 0)
                DispatchPlayerAttributeChanged("Gold", goldBeforeFuse, goldAfterFuseSpend, o.Events);

            RecordChallengeForCard("TTriggerOnCardPurchased", fuseTarget, buyPriceOverride: buyPrice, isFusion: true);
            RecordChallengeForCard("TTriggerOnCardUpgraded", fuseTarget, isFusion: true);

            RecalculateAurasAndSyncBoard(o.Events, o.DirtyCardIds);
            ReconcileAndVerifyBoardInvariants("BuyFuse", o.DirtyCardIds, o.Events);
            LogBoardAudit("BuyFuse", fuseTarget.InstanceId, fuseTarget.TemplateId.ToString(), $"Shelf:{id}", $"{fuseTarget.Section}:{fuseTarget.Socket}");
            Console.WriteLine($"[RunEngine] FUSE {card.TemplateId} -> {fuseTarget.InstanceId} tier={nextTier} ench={finalEnchantment}");
            CompletePostPurchaseFlow(o);
            return o;
        }

        // 常规放入 HandGrid 或 StashGrid（D-28：买入手牌时禁止手牌满后静默丢入 Stash；仅显式 target Stash、奇境 PurchaseDirectToStash 或手牌焊死态直入储藏箱）
        var coreCard = EnsureCoreCard(card);
        bool directToStashByShopRule = !string.IsNullOrWhiteSpace(_run.CurrentEncounterId)
            && _repo.GetCard(_run.CurrentEncounterId)?.ShopRules?.PurchaseDirectToStash == true;
        EInventorySection requestedSection = cmd.Section ?? EInventorySection.Hand;
        bool forceStashFirst = directToStashByShopRule || _run.IsHandLockedNow;
        EInventorySection targetSection = forceStashFirst
            ? EInventorySection.Stash
            : requestedSection;
        int desiredSlot = forceStashFirst
            ? (requestedSection == EInventorySection.Stash && cmd.TargetSockets is { Count: > 0 }
                ? cmd.TargetSockets.Min(s => (int)s)
                : -1)
            : (cmd.TargetSockets is { Count: > 0 } ? cmd.TargetSockets.Min(s => (int)s) : -1);
        List<EContainerSocketId>? initialTargetSockets = forceStashFirst
            ? (requestedSection == EInventorySection.Stash ? cmd.TargetSockets : null)
            : cmd.TargetSockets;

        var preMoveSnapshot = SnapshotPlayerItemPlacements();
        var movedEntries = new List<(RunState.CardEntry Entry, EContainerSocketId NewSocket, EInventorySection Section)>();
        bool placed = TryPlaceIntoSection(card, coreCard, targetSection, desiredSlot, movedEntries, out bool usedDegradedFallback, initialTargetSockets);

        // BUG-32AF：四维背包 H2 等 PurchaseDirectToStash 商店在手牌未焊死且储藏箱放不下时，
        // 自动优雅回退尝试放入手牌区（若玩家本来拖向手牌区则优先尊重 cmd.TargetSockets，否则自动寻位），
        // 仅当储藏箱与手牌区均放不下（或手牌焊死态且储藏箱已满）时才拒买。
        if (!placed && directToStashByShopRule && !_run.IsHandLockedNow)
        {
            int fallbackDesiredSlot = requestedSection == EInventorySection.Hand && cmd.TargetSockets is { Count: > 0 }
                ? cmd.TargetSockets.Min(s => (int)s)
                : -1;
            List<EContainerSocketId>? fallbackTargetSockets = requestedSection == EInventorySection.Hand
                ? cmd.TargetSockets
                : null;
            movedEntries.Clear();
            placed = TryPlaceIntoSection(card, coreCard, EInventorySection.Hand, fallbackDesiredSlot, movedEntries, out usedDegradedFallback, fallbackTargetSockets);
            if (placed)
            {
                targetSection = EInventorySection.Hand;
            }
        }

        if (!placed)
        {
            string rejectReason = directToStashByShopRule && !_run.IsHandLockedNow
                ? "储藏箱与手牌区空间均不足，无法放入该物品"
                : (targetSection == EInventorySection.Stash
                    ? "储藏箱空间不足，无法放入该物品"
                    : "手牌区空间不足，无法放入该物品");
            LogBoardAudit("BuyCard", id, card.TemplateId.ToString(), "Shelf", $"{requestedSection}:{desiredSlot}", rejectReason);
            return NotAllowed(rejectReason);
        }

        if (usedDegradedFallback)
            o.AppendStateSyncAtTail = true;

        int goldBeforeBuy = gold;
        bool wasFreeCandidate = card.IsFreeCandidate;
        if (buyPrice > 0)
            _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Gold, -buyPrice, minBase: 0);
        int goldAfterSpend = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        card.Owner = ECombatantId.Player;
        card.IsFreeCandidate = false;
        card.Section = targetSection;
        card.State = ECardState.Alive;
        coreCard.StartSlot = card.Socket.HasValue ? (int)card.Socket.Value : coreCard.StartSlot;
        EnchantmentConvergenceHub.NotifyOwnedEnchantmentOwnershipChanged(_run, card);
        _run.SelectionSet.Remove(id);
        if (_run.BlindBoxInstanceIds.Remove(id))
            _run.VisualBindingsRevision++;
        if (_run.State == ERunState.Loot)
            _shop.ConsumeMonsterLootSelection(card);
        _run.SelectionsMadeInCurrentContext++;

        o.DirtyCardIds.Add(card.InstanceId);
        o.Events.Add(new GameSimEventCardPurchased(
            id, (uint)buyPrice,
            card.Socket ?? EContainerSocketId.Socket_3,
            targetSection,
            ECombatantId.Player));

        foreach (var mv in movedEntries)
        {
            o.DirtyCardIds.Add(mv.Entry.InstanceId);
            if (mv.Entry.InstanceId == card.InstanceId) continue;
            EmitMoveEventIfNotPresent(o.Events, mv.Entry.InstanceId, mv.Section, mv.NewSocket);
        }

        // 购买完成后调用 OutOfCombatController.OnItemPurchased（凡从上方货架/战利品/升级/宝箱拖入均视作购买）+ 光环重算
        if (StartSelectionDone)
            _run.TrackItemPurchasedTags(card, coreCard);
        var p1Core = BuildCorePlayerFromRun();
        var selectionCardsAfterBuy = CollectSelectionCoreCards();
        var purchaseBatch = OutOfCombatController.OnItemPurchased(
            p1Core, coreCard, _repo, _rng, _run.CurrentEncounterId,
            activeEncounterCard: _run.CurrentEncounterCoreCard,
            isFree: _run.SelectionRules.SelectionIsFree,
            isFusion: false,
            selectionCards: selectionCardsAfterBuy,
            captureAuraSnapshots: true);
        ApplyOutOfCombatBatchWithDirty(p1Core, purchaseBatch, o.Events, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds);
        if (selectionCardsAfterBuy.Count > 0)
            SyncShelfEntriesDiff(o.Events, o.DirtyCardIds);

        if (_run.SelectionRules.SelectionIsFree &&
            coreCard.Template.Abilities.Values.Any(a => TriggerContainsType(a.Trigger, "TTriggerOnCardSelected")))
        {
            var p1Sel = BuildCorePlayerFromRun();
            var selBatch = OutOfCombatController.OnCardSelected(
                p1Sel, coreCard, _repo, _rng,
                currentEncounterId: _run.CurrentEncounterId,
                activeEncounterCard: _run.CurrentEncounterCoreCard);
            ApplyOutOfCombatBatchWithDirty(p1Sel, selBatch, o.Events, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds);
        }

        if (buyPrice > 0)
        {
            DispatchPlayerAttributeChanged("Gold", goldBeforeBuy, goldAfterSpend, o.Events);
            ApplyLavishSpenderOnShopSpend(buyPrice, o.Events, o.DirtyCardIds);
        }

        TryApplyBulkWholesaleOnShopPurchase(card, coreCard, wasFreeCandidate, o.Events, o.DirtyCardIds);

        RecordChallengeForCard("TTriggerOnCardPurchased", card, buyPriceOverride: buyPrice, isFusion: false);

        ReconcileAndVerifyBoardInvariants("BuyCard", o.DirtyCardIds, o.Events, preMoveSnapshot, skipMoveEventForId: card.InstanceId);
        SyncDisplacedCorePlacementsAndEmitDiffs(p1Core, preMoveSnapshot, o.DirtyCardIds, o.Events, skipMoveEventForId: card.InstanceId);
        LogBoardAudit("BuyCard", id, card.TemplateId.ToString(), "Shelf", $"{card.Section}:{card.Socket}");
        CompletePostPurchaseFlow(o);
        return o;
    }

    private void CompletePostPurchaseFlow(Outcome o)
    {
        bool reachedMax = _shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext);

        if (!StartSelectionDone && _run.State == ERunState.Encounter &&
            (!_run.SelectionRules.CanSelectMultiple || _run.SelectionSet.Count == 0 || reachedMax))
        {
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            StartSelectionDone = true;
            if (_run.PendingLevelUp)
            {
                ExecutePostActionTransitionWithSplit(o, next => PushChoiceAndEnterLevelUp(next.Events));
                return;
            }
            _run.SelectionsMadeInCurrentContext = 0;
            ExecutePostActionTransitionWithSplit(o, next => next.Events.AddRange(DealHourEncountersAndClearActive()));
            return;
        }

        if (_run.State == ERunState.Loot && !reachedMax && _run.SelectionRules.CanSelectMultiple &&
            _run.SelectionSet.Count == 0 && _shop.HasRemainingMonsterLootCandidates())
        {
            bool dealtNextPage = false;
            ExecutePostActionTransitionWithSplit(o, next =>
            {
                if (TryDealCurrentMonsterLootPagePreservingActiveEncounter(out var nextPageEvents))
                {
                    dealtNextPage = true;
                    next.Events.AddRange(nextPageEvents);
                    TriggerOnEncounterCardsDealtOnly(_run.CurrentEncounterId, next.Events);
                }
            });
            if (dealtNextPage)
                return;
        }

        if ((!_run.SelectionRules.CanSelectMultiple || reachedMax || (_run.State == ERunState.Loot && _run.SelectionSet.Count == 0 && !_shop.HasRemainingMonsterLootCandidates())) && _run.State is ERunState.LevelUp or ERunState.Loot)
        {
            bool leavingLoot = _run.State == ERunState.Loot;
            if (leavingLoot)
            {
                ApplyWillAutoSellOnExitIfNeeded(o.Events);
                ClearPendingExpeditionAfterLootIfNeeded(o.Events);
            }
            // D2-P1-07：退出 LevelUp / Loot 统一传 preserveActiveEncounter: false，防止残留旧顶栏遭遇卡
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
            return;
        }

        // 若单选遭遇或已达 MaxSelections 上限：先按 WillAutoSellOnExit 结算未拿取货架卡，再清空并安全退场（修复 Bug #4 & V7-2.5 & #32a）
        if ((!_run.SelectionRules.CanSelectMultiple || reachedMax) && _run.State == ERunState.Encounter)
        {
            string? exitingStepId = _run.CurrentEncounterId;
            string? exitingRootId = _run.ParentEncounterTemplateId ?? exitingStepId;
            TriggerOnEncounterExited(_run.CurrentEncounterId, o.Events);
            ApplyWillAutoSellOnExitIfNeeded(o.Events);
            FlushPendingEncounterExitXp(o.Events);
            bool hadEncounterAuras = _run.CurrentEncounterCoreCard?.ActiveAuras.Count > 0;
            _run.CurrentEncounterCoreCard = null;
            if (hadEncounterAuras)
                RecalculateAurasAndSyncBoard(o.Events);
            Guid? nextOnExit = _run.SelectionRules.NextEncounterOnExit;
            bool hasNextEnc = nextOnExit is Guid ng && ng != Guid.Empty && (_pool.IsAssetValid(ng.ToString()) || _repo.GetCard(ng.ToString()) != null);
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: hasNextEnc));
            ExecutePostActionTransitionWithSplit(o, next => ExitEncounterOrAdvance(next, nextOnExit, exitingRootId, exitingStepId));
            return;
        }

        // V7-1.5：在商店 / 多选 Encounter 内购买触发升级时只累计 PendingLevelUps，不在遭遇内抢跳打断；退出遭遇后统一进入 LevelUp。
    }

    private void FinishSingleChoiceIfNeeded(Outcome o)
    {
        if (!_run.SelectionRules.CanSelectMultiple && _run.State is ERunState.LevelUp or ERunState.Loot)
        {
            bool leavingLoot = _run.State == ERunState.Loot;
            if (leavingLoot)
            {
                ApplyWillAutoSellOnExitIfNeeded(o.Events);
                ClearPendingExpeditionAfterLootIfNeeded(o.Events);
            }
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
        }
    }

    private void ClearPendingExpeditionAfterLootIfNeeded(List<IGameSimEvent>? events = null)
    {
        if (!_run.PendingClearExpeditionAfterLoot)
            return;
        _run.PendingClearExpeditionAfterLoot = false;
        _run.ClearActiveReplacementSet();
        if (events != null)
            ResetBoardOverrideIfNeeded(events);
    }

    private void ResetBoardOverrideIfNeeded(List<IGameSimEvent> events)
    {
        if (string.IsNullOrWhiteSpace(_run.CurrentBoardId))
            return;
        _run.CurrentBoardId = null;
        events.Add(new GameSimEventBoardOverridden(null, null));
    }

    /// <summary>
    /// D2-P1-07：统一委托 BazaarCore CardInstance.CanUpgrade() 单一真源判定升阶资格，
    /// 允许 5 阶特例卡（如 Maker's Mark）与 5 阶 Mod 卡由 Diamond 升至 Legendary，同时精准拒绝无更高 Tiers 定义的卡。
    /// </summary>
    private bool CanCardUpgrade(RunState.CardEntry entry, out ETier nextTier)
    {
        nextTier = entry.Tier;
        if (entry.Type is not (ECardType.Item or ECardType.Skill))
            return false;
        // B022：海克斯虚拟技能载体（sys_hextech:*）不可升阶/不可融合
        if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(RunState.ResolveCoreTemplateId(entry), out _))
            return false;
        var core = entry.CoreCard ?? EnsureCoreCard(entry);
        if (core == null || !core.CanUpgrade())
            return false;
        CardTier coreNext = core.Tier + 1;
        nextTier = RunState.MapCoreTier(coreNext);
        return nextTier > entry.Tier;
    }

    private RunState.CardEntry? FindFuseTarget(RunState.CardEntry incoming)
    {
        if (!CanCardUpgrade(incoming, out _))
            return null;
        // P1-38 & #71：与官方 Player/CardContainer/SocketedContainer 严格对齐：
        // 物品优先匹配 Hand（按 Socket 0..9 从左至右），其次匹配 Stash（按 Socket 0..9 从左至右）；
        // 同步按 RunState.ResolveCoreTemplateId 隔离自定义 Mod 卡与借皮原版载体，杜绝不同自定义卡误合。
        string incomingCoreId = RunState.ResolveCoreTemplateId(incoming);
        return _run.Cards.Values
            .Where(c =>
                c.Owner == ECombatantId.Player &&
                c.Type == incoming.Type &&
                string.Equals(RunState.ResolveCoreTemplateId(c), incomingCoreId, StringComparison.OrdinalIgnoreCase) &&
                c.Tier == incoming.Tier &&
                CanCardUpgrade(c, out _))
            .OrderBy(c => c.Section == EInventorySection.Hand ? 0 : (c.Section == EInventorySection.Stash ? 1 : 2))
            .ThenBy(c => c.Socket.HasValue ? (int)c.Socket.Value : int.MaxValue)
            .ThenBy(c => c.InstanceId, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static EEnchantmentType? ParseEnchantmentOrNull(string? enchName)
        => !string.IsNullOrWhiteSpace(enchName) && Enum.TryParse<EEnchantmentType>(enchName, ignoreCase: true, out var parsed)
            ? parsed
            : null;

    private static EEnchantmentType? ResolveEntryPermanentEnchantment(RunState.CardEntry entry)
    {
        if (entry.CoreCard != null)
            return ParseEnchantmentOrNull(entry.CoreCard.PermanentEnchantment);
        return entry.Enchantment;
    }

    /// <summary>
    /// P2-48 &amp; D1-P2-04：买卡融合（Buy-Fusion）升阶前，统一委托 <see cref="CardInstance.MergeFromFusedCard"/>
    /// 将商店待购卡的非价格类永久加成（PermanentAdd / PermanentMult / PermanentAdditiveMult / 标签 / 任务进度）合入 <paramref name="fuseTarget"/>.CoreCard。
    /// </summary>
    private void MergeShelfPermanentModifiersIntoFuseTarget(RunState.CardEntry shelfCard, RunState.CardEntry fuseTarget)
    {
        var shelfCore = shelfCard.CoreCard;
        if (shelfCore == null) return;
        var targetCore = EnsureCoreCard(fuseTarget);
        targetCore.MergeFromFusedCard(shelfCore);
    }

    private void UpgradeCardEntryToTier(
        RunState.CardEntry entry,
        ETier nextTier,
        ICollection<string>? dirtyCardIds = null,
        List<IGameSimEvent>? uiRefreshEvents = null)
    {
        entry.Tier = nextTier;

        // 保留既有 CoreCard 上的永久成长/任务/附魔/临时层，避免直接重建覆盖
        var core = EnsureCoreCard(entry);
        core.SetTier(ShopEngine.ToCoreTier(nextTier), isTemporary: false);

        if (entry.Type == ECardType.Item)
        {
            var baseSize = ShopEngine.ParseSize(core.Template.Size);
            var (buy, sell) = ShopEngine.PriceFor(baseSize, nextTier, _repo.GameMode.StandardPrices);
            entry.Attributes[ECardAttributeType.BuyPrice] = buy;
            if (!core.BaseAttributes.ContainsKey("SellPrice") &&
                !core.PermanentAdd.ContainsKey("SellPrice"))
            {
                entry.Attributes[ECardAttributeType.SellPrice] = sell;
            }
        }
        else if (entry.Type == ECardType.Skill)
        {
            var coreTier = ShopEngine.ToCoreTier(nextTier);
            entry.Attributes[ECardAttributeType.BuyPrice] = _repo.GameMode.StandardPrices.GetSkillBuyPrice(coreTier);
            entry.Attributes[ECardAttributeType.SellPrice] = _repo.GameMode.StandardPrices.GetSkillSellPrice(coreTier);
        }

        // 将 CoreCard 升阶后变化的新基础属性同步进 entry.Attributes（不发重复 Upgrade 事件，由调用方按需派发）
        _ = _run.SyncEntryFromCoreCardAndDiff(entry, _repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);

        // V14.2 问题 6 通用根治：
        // 客户端执行 GameSimEventCardUpgraded 时会按原版载体 TemplateId 的升阶表重算面板数值；
        // 必须把服务端升阶后的全量有效属性写入 PendingForceSyncAttributes 并标脏下发 SimUpdateCard，
        // 彻底覆盖载体模板的旧阶/恒定数值，确保任意自定义卡的基础伤害、冷却与 Custom_* 随品阶同步生效。
        foreach (var (attrType, attrVal) in entry.Attributes)
            entry.PendingForceSyncAttributes[attrType] = attrVal;
        dirtyCardIds?.Add(entry.InstanceId);

        if (uiRefreshEvents != null && entry.Type == ECardType.Item)
        {
            uiRefreshEvents.Add(new GameSimEventEffectAuraExecuted
            {
                ExecutionContextId = "upg_sync_" + entry.InstanceId + "_" + nextTier,
                EffectId = "CardUpgradeAttrSync",
                AppliedTo = new HashSet<IEffectTarget>
                {
                    new EffectTargetCard { Target = new BazaarGameShared.Domain.Core.InstanceId(entry.InstanceId) },
                },
            });
        }
    }

    private bool TryPlaceIntoSection(
        RunState.CardEntry entry,
        CardInstance coreCard,
        EInventorySection section,
        int desiredSlot,
        List<(RunState.CardEntry Entry, EContainerSocketId NewSocket, EInventorySection Section)> moved,
        out bool usedDegradedFallback,
        List<EContainerSocketId>? targetSockets = null)
    {
        usedDegradedFallback = false;
        _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
        _run.StashGrid.UnlockedMask = 1023;
        SyncEntrySizeFromCore(entry, coreCard);

        BoardGrid targetGrid = section == EInventorySection.Stash ? _run.StashGrid : _run.HandGrid;
        BoardGrid? sourceGrid = ResolveCurrentGridForEntry(entry, coreCard);
        bool sameGrid = sourceGrid == targetGrid;

        var preMovePositions = SnapshotPlayerItemPlacements();
        var targetSnapshot = SnapshotGridSlots(targetGrid);
        var sourceSnapshot = sourceGrid != null && !sameGrid ? SnapshotGridSlots(sourceGrid) : null;
        int oldSlot = coreCard.StartSlot;

        List<int>? officialSockets = null;
        if (targetSockets is { Count: > 0 })
        {
            officialSockets = targetSockets.Select(s => (int)s).ToList();
        }
        else if (desiredSlot >= 0)
        {
            officialSockets = new List<int>(coreCard.SlotWidth);
            for (int i = 0; i < coreCard.SlotWidth; i++)
                officialSockets.Add(desiredSlot + i);
        }

        if (sourceGrid != null && !sameGrid)
        {
            sourceGrid.Remove(coreCard);
        }

        bool ok = false;
        if (sourceGrid == null)
        {
            // 买卡/衍生发卡：只要目标区已解锁总空位 >= 物品宽度，优先走 1:1 客户端 SocketOperations.AddItemToContainer 插入算法
            if (targetGrid.CountFreeUnlockedSlots() >= coreCard.SlotWidth)
            {
                ok = targetGrid.TryInsertIntoGridSocketOps(coreCard, officialSockets);
                if (!ok && desiredSlot >= 0)
                {
                    ok = targetGrid.TryPlaceWithDisplaceOrSwap(coreCard, desiredSlot);
                    if (ok) usedDegradedFallback = true;
                }
                if (!ok)
                {
                    ok = targetGrid.TryAddAuto(coreCard);
                    if (ok) usedDegradedFallback = true;
                }
            }
        }
        else if (sameGrid)
        {
            // 同盘移牌：优先走 1:1 客户端官方 SocketOperations.MoveCardToSocketOnSameCarpet 链表保序算法，
            // 确保服务端与客户端在满盘换位/滑动挤位后每个槽位完全一致（彻底杜绝无关卡瞬移至最左导致卖战利品打偏）。
            if (officialSockets != null)
                ok = targetGrid.TryMoveSameGridSocketOps(coreCard, officialSockets);
            if (!ok && desiredSlot >= 0)
            {
                ok = targetGrid.TryPlaceWithDisplaceOrSwap(coreCard, desiredSlot);
                if (ok) usedDegradedFallback = true;
            }
            if (!ok && desiredSlot < 0)
            {
                ok = targetGrid.TryAddAuto(coreCard);
                if (ok) usedDegradedFallback = true;
            }
        }
        else
        {
            // 跨区移牌：优先走 1:1 官方 SocketOperations.MoveCardToSocketOnDifferentCarpet；
            // 若目标区空位不足且指定了槽位，执行原子跨区换位（对齐客户端 SocketOperations.SwapItemsOnToBoard）
            if (targetGrid.CountFreeUnlockedSlots() >= coreCard.SlotWidth)
            {
                ok = targetGrid.TryInsertIntoGridSocketOps(coreCard, officialSockets);
                if (!ok && desiredSlot >= 0)
                {
                    ok = targetGrid.TryPlaceWithDisplaceOrSwap(coreCard, desiredSlot);
                    if (ok) usedDegradedFallback = true;
                }
                if (!ok)
                {
                    ok = targetGrid.TryAddAuto(coreCard);
                    if (ok) usedDegradedFallback = true;
                }
            }
            else if (desiredSlot >= 0 && sourceGrid != null)
            {
                ok = TryCrossSectionSwap(coreCard, sourceGrid, targetGrid, desiredSlot, oldSlot, officialSockets);
            }
        }

        if (!ok)
        {
            RestoreGridFromSnapshot(targetGrid, targetSnapshot);
            if (sourceGrid != null && sourceSnapshot != null)
                RestoreGridFromSnapshot(sourceGrid, sourceSnapshot);
            coreCard.StartSlot = oldSlot;
            usedDegradedFallback = false;
            return false;
        }

        WriteGridCoordinatesToEntries(_run.HandGrid, EInventorySection.Hand, preMovePositions, entry, moved);
        WriteGridCoordinatesToEntries(_run.StashGrid, EInventorySection.Stash, preMovePositions, entry, moved);
        return true;
    }

    private BoardGrid? ResolveCurrentGridForEntry(RunState.CardEntry entry, CardInstance coreCard)
    {
        if (_run.HandGrid.Cards.Contains(coreCard)) return _run.HandGrid;
        if (_run.StashGrid.Cards.Contains(coreCard)) return _run.StashGrid;
        if (entry.Owner != ECombatantId.Player) return null;
        return entry.Section == EInventorySection.Stash ? _run.StashGrid : _run.HandGrid;
    }

    /// <summary>
    /// P0-18：1:1 对齐官方 <c>SocketOperations.SwapItemsOnToBoard</c>：
    /// 1) 首行强验 <c>sockets.Count == incoming.SlotWidth</c>（经 ModifyOfficialSockets 后）；
    /// 2) 仅收集目标槽位上被压住的 blocker；
    /// 3) 回填 blocker 到源棋盘仅查找最左现成连续空槽（<c>TryPlaceAtFirstContiguousEmptySlot</c>），绝不挤位重排源棋盘。
    /// </summary>
    private bool TryCrossSectionSwap(
        CardInstance incoming,
        BoardGrid sourceGrid,
        BoardGrid targetGrid,
        int desiredSlot,
        int oldSlot,
        List<int>? officialSockets = null)
    {
        var modifiedSockets = targetGrid.ModifyOfficialSockets(officialSockets, incoming.SlotWidth);
        if (modifiedSockets == null || modifiedSockets.Count != incoming.SlotWidth)
            return false;

        var blockers = new List<CardInstance>();
        var blockerSet = new HashSet<CardInstance>();
        foreach (int s in modifiedSockets)
        {
            var occ = targetGrid.GetCardAtSlot(s);
            if (occ != null && blockerSet.Add(occ))
                blockers.Add(occ);
        }
        if (blockers.Count == 0) return false;

        int blockersWidth = blockers.Sum(b => b.SlotWidth);
        if (sourceGrid.CountFreeUnlockedSlots() < blockersWidth) return false;

        foreach (var b in blockers)
            targetGrid.Remove(b);

        // 对齐官方：先按顺序把 blocker 放入源棋盘最左现成连续空槽（不挤位），再把 incoming 放入目标棋盘
        foreach (var b in blockers)
        {
            if (!sourceGrid.TryPlaceAtFirstContiguousEmptySlot(b))
                return false;
        }

        if (!targetGrid.TryInsertIntoGridSocketOps(incoming, modifiedSockets))
            return false;

        return true;
    }

    private Dictionary<string, (EInventorySection? Section, EContainerSocketId? Socket)> SnapshotPlayerItemPlacements()
    {
        var snap = new Dictionary<string, (EInventorySection? Section, EContainerSocketId? Socket)>(StringComparer.Ordinal);
        foreach (var c in _run.Cards.Values)
        {
            if (c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
                snap[c.InstanceId] = (c.Section, c.Socket);
        }
        return snap;
    }

    private static List<(CardInstance Card, int StartSlot)> SnapshotGridSlots(BoardGrid grid)
        => grid.Cards.Select(c => (c, c.StartSlot)).ToList();

    private static void RestoreGridFromSnapshot(BoardGrid grid, List<(CardInstance Card, int StartSlot)> snapshot)
    {
        grid.Cards.Clear();
        foreach (var (card, slot) in snapshot)
        {
            card.StartSlot = slot;
            grid.Cards.Add(card);
        }
    }

    private void WriteGridCoordinatesToEntries(
        BoardGrid grid,
        EInventorySection section,
        Dictionary<string, (EInventorySection? Section, EContainerSocketId? Socket)> preSnapshot,
        RunState.CardEntry primaryEntry,
        List<(RunState.CardEntry Entry, EContainerSocketId NewSocket, EInventorySection Section)> moved)
    {
        foreach (var gridCard in grid.Cards)
        {
            var item = FindEntryByCoreCard(gridCard);
            if (item == null) continue;

            var gridSocket = (EContainerSocketId)Math.Clamp(gridCard.StartSlot, 0, 9);
            SyncEntrySizeFromCore(item, gridCard);
            item.Section = section;
            item.Socket = gridSocket;

            if (ReferenceEquals(item, primaryEntry)) continue;
            if (!preSnapshot.TryGetValue(item.InstanceId, out var prev) || prev.Section != section || prev.Socket != gridSocket)
            {
                if (!moved.Any(m => m.Entry.InstanceId == item.InstanceId))
                    moved.Add((item, gridSocket, section));
            }
        }
    }

    private static void SyncEntrySizeFromCore(RunState.CardEntry entry, CardInstance coreCard)
    {
        if (entry.Type != ECardType.Item) return;
        entry.Size = coreCard.EffectiveSize switch
        {
            CardSize.Large => ECardSize.Large,
            CardSize.Medium => ECardSize.Medium,
            _ => ECardSize.Small,
        };
    }

    private static void ApplyPocketFoldAuraToCard(RunState.CardEntry entry, CardInstance coreCard)
    {
        // Layer 1 硬红线：Tiny 仅写入属性光环层（AuraAdd["Tiny"]）+ 独立来源标记 IsPocketFoldApplied，绝不污染 ExtraTags、不占附魔槽、绝不作用于原版 Small 物品
        coreCard.AuraAdd["Tiny"] = Math.Max(1.0, coreCard.AuraAdd.GetValueOrDefault("Tiny", 0.0));
        entry.IsPocketFoldApplied = true;
        SyncEntrySizeFromCore(entry, coreCard);
        entry.Attributes[ECardAttributeType.Tiny] = 1;
    }

    private static void ClearPocketFoldAuraFromCard(RunState.CardEntry entry, CardInstance coreCard)
    {
        entry.IsPocketFoldApplied = false;
        coreCard.AuraAdd.Remove("Tiny");
        SyncEntrySizeFromCore(entry, coreCard);
        if (!coreCard.IsTiny)
        {
            entry.Attributes.Remove(ECardAttributeType.Tiny);
        }
    }

    /// <summary>
    /// #2689 &amp; BUG-N04 棱彩海克斯「折叠空间（hex_p_pocket_fold）」局外常驻缩格全盘幂等对账入口：
    /// 1) 实时选中盘面（HandGrid）最右侧 1 件非原生小型、无非光环 Tiny 的物品挂载光环层 Tiny 与独立来源标记 IsPocketFoldApplied；
    /// 2) 全盘扫描全部玩家物品（含全部 Stash 背包与非目标 Hand 卡）：凡残留 IsPocketFoldApplied 或光环层 AuraAdd["Tiny"]（绝不误清合法 Tiny 附魔或全员迷你）
    ///    一律强制剥离恢复原始尺寸，彻底杜绝反向互换挤进背包、读档丢单点引用或纯 Stash 换位早退导致的背包卡误缩；
    /// 3) 尺寸变更后立即对所在网格调用 ReconcileWidthChange 原位协调占位（零重叠防卡单格），仅在真实发生槽位迁移/跨区溢出时才标记尾部同步，避免无故撞毁客户端 TinyTransition。
    /// </summary>
    private void SyncHextechPocketFoldOutOfCombat(ICollection<string>? dirtyCardIds = null, bool flagTailSyncOnTargetSwitch = true)
    {
        bool active = _run.ActiveHextechIds.Contains("hex_p_pocket_fold", StringComparer.OrdinalIgnoreCase);
        string? prevId = _run.PocketFoldTinyTargetInstanceId;

        CardInstance? nextTargetCore = null;
        RunState.CardEntry? nextTargetEntry = null;
        if (active && _run.HandGrid.Cards.Count > 0)
        {
            var orderedHandItems = _run.HandGrid.Cards
                .Where(c => !c.IsDestroyed && string.Equals(c.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => c.StartSlot)
                .ToList();
            nextTargetCore = HextechCombatEngine.FindPocketFoldTarget(orderedHandItems);
            if (nextTargetCore != null)
            {
                nextTargetEntry = FindEntryByCoreCard(nextTargetCore);
            }
        }

        string? nextId = nextTargetEntry?.InstanceId;
        bool switched = !string.Equals(prevId, nextId, StringComparison.Ordinal);
        bool causedGridShiftOrOverflow = false;

        void ReconcileGridAfterWidthMutation(CardInstance mutatedCore, RunState.CardEntry mutatedEntry)
        {
            _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
            _run.StashGrid.UnlockedMask = 1023;
            bool inHand = _run.HandGrid.Cards.Contains(mutatedCore);
            bool inStash = _run.StashGrid.Cards.Contains(mutatedCore);
            if (!inHand && !inStash) return;

            var primary = inHand ? _run.HandGrid : _run.StashGrid;
            var overflow = inHand ? _run.StashGrid : _run.HandGrid;
            var primarySlotsBefore = primary.Cards.ToDictionary(c => c, c => c.StartSlot);
            var overflowed = primary.ReconcileWidthChange(mutatedCore, overflow);
            foreach (var c in primary.Cards)
            {
                if (!primarySlotsBefore.TryGetValue(c, out int oldS) || oldS != c.StartSlot)
                {
                    causedGridShiftOrOverflow = true;
                    var ce = FindEntryByCoreCard(c);
                    if (ce != null)
                    {
                        ce.Section = inHand ? EInventorySection.Hand : EInventorySection.Stash;
                        ce.Socket = (EContainerSocketId)Math.Clamp(c.StartSlot, 0, 9);
                        dirtyCardIds?.Add(ce.InstanceId);
                    }
                }
            }
            if (overflowed.Count > 0)
            {
                causedGridShiftOrOverflow = true;
                EInventorySection overflowSec = inHand ? EInventorySection.Stash : EInventorySection.Hand;
                foreach (var ov in overflowed)
                {
                    var ovEntry = FindEntryByCoreCard(ov);
                    if (ovEntry != null)
                    {
                        ovEntry.Section = overflowSec;
                        ovEntry.Socket = (EContainerSocketId)Math.Clamp(ov.StartSlot, 0, 9);
                        dirtyCardIds?.Add(ovEntry.InstanceId);
                    }
                }
            }
            // 若原位未移但仍处于 Stash 展开，确保 Section/Socket 同步
            if (inStash)
            {
                mutatedEntry.Section = EInventorySection.Stash;
                mutatedEntry.Socket = (EContainerSocketId)Math.Clamp(mutatedCore.StartSlot, 0, 9);
            }
        }

        // 1. 全盘幂等清理：遍历所有非 nextTarget 的玩家物品（含 Stash 与非最右 Hand），剥离任何残留折叠态（绝不误清合法 Tiny 附魔/非光环 Tiny）
        foreach (var entry in _run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player || entry.Type != ECardType.Item)
                continue;
            if (nextTargetEntry != null && ReferenceEquals(entry, nextTargetEntry))
                continue;

            var core = entry.CoreCard;
            if (core == null) continue;

            bool hasAuraTiny = core.AuraAdd.GetValueOrDefault("Tiny", 0.0) > 0;
            bool hasOrphanTinyAttr = !core.IsTiny && entry.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0) > 0;
            if (!entry.IsPocketFoldApplied && !hasAuraTiny && !hasOrphanTinyAttr)
                continue;

            var prevSize = entry.Size;
            int prevWidth = core.SlotWidth;
            bool prevWasTiny = core.IsTiny;
            bool prevHadAttr = entry.Attributes.ContainsKey(ECardAttributeType.Tiny);

            ClearPocketFoldAuraFromCard(entry, core);

            bool mutated = entry.Size != prevSize
                || core.SlotWidth != prevWidth
                || core.IsTiny != prevWasTiny
                || (prevHadAttr && !entry.Attributes.ContainsKey(ECardAttributeType.Tiny));
            if (mutated)
            {
                dirtyCardIds?.Add(entry.InstanceId);
                if (core.SlotWidth != prevWidth)
                {
                    ReconcileGridAfterWidthMutation(core, entry);
                }
                if (entry.Section == EInventorySection.Stash)
                {
                    // 背包中展开旧折叠卡时确保客户端同步最新尺寸与占位
                    causedGridShiftOrOverflow = true;
                }
            }
        }

        // 2. 为当前 Hand 最右合法目标施加折叠缩格并原位同步网格占位
        if (nextTargetEntry != null && nextTargetCore != null)
        {
            var oldSize = nextTargetEntry.Size;
            int oldWidth = nextTargetCore.SlotWidth;
            bool hadTinyAttr = nextTargetEntry.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0) > 0;
            ApplyPocketFoldAuraToCard(nextTargetEntry, nextTargetCore);
            if (nextTargetCore.SlotWidth != oldWidth)
            {
                ReconcileGridAfterWidthMutation(nextTargetCore, nextTargetEntry);
            }
            if (nextTargetEntry.Size != oldSize || !hadTinyAttr || switched)
            {
                dirtyCardIds?.Add(nextTargetEntry.InstanceId);
            }
        }

        if (flagTailSyncOnTargetSwitch && causedGridShiftOrOverflow)
        {
            _needsTailStateSyncThisCommand = true;
        }

        _run.PocketFoldTinyTargetInstanceId = nextId;
    }

    private void SyncGridNeighborSockets(
        BoardGrid grid,
        CardInstance placedCoreCard,
        EInventorySection section,
        List<(RunState.CardEntry Entry, EContainerSocketId NewSocket, EInventorySection Section)> moved)
    {
        foreach (var gridCard in grid.Cards)
        {
            if (ReferenceEquals(gridCard, placedCoreCard)) continue;
            var other = _run.Cards.Values.FirstOrDefault(x =>
                ReferenceEquals(x.CoreCard, gridCard) || x.InstanceId == gridCard.InstanceId);
            if (other == null) continue;

            var gridSocket = (EContainerSocketId)Math.Clamp(gridCard.StartSlot, 0, 9);
            if (other.Socket != gridSocket || other.Section != section)
            {
                other.Socket = gridSocket;
                other.Section = section;
                moved.Add((other, gridSocket, section));
            }
        }
    }

    private CardInstance EnsureCoreCard(RunState.CardEntry entry)
    {
        if (entry.CoreCard != null)
        {
            // P0-03：原地重签自愈历史存档或外部构造导致的 CoreCard.InstanceId != CardEntry.InstanceId 割裂，同时保持网格与引用一致
            if (!entry.HasAlignedCoreCardId)
                entry.BindAlignedCoreCard(entry.CoreCard);
            if (entry.Socket.HasValue && entry.Type is ECardType.Item or ECardType.SocketEffect)
                entry.CoreCard.StartSlot = (int)entry.Socket.Value;
            return entry.CoreCard;
        }

        string coreTplId = RunState.ResolveCoreTemplateId(entry);
        var coreTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(coreTplId)
            ?? _repo.GetCard(coreTplId);
        if (coreTpl == null)
        {
            coreTpl = new BazaarCore.Models.CardTemplate
            {
                Id = coreTplId,
                Type = entry.Type == ECardType.Skill ? "Skill" : entry.Type.ToString(),
                Size = entry.Size.ToString(),
                StartingTier = entry.Tier.ToString(),
            };
        }

        var ci = new CardInstance(coreTpl, ShopEngine.ToCoreTier(entry.Tier), entry.Enchantment?.ToString(), entry.InstanceId);
        EnchantmentConvergenceHub.RestoreCoreEnchantmentsFromEntry(ci, entry);
        if (entry.GraftedData != null)
        {
            RunState.RestoreGraftedStateOnCoreCard(ci, entry.GraftedData, _repo);
        }
        EnsureMetadataOverridesInitialized();
        if (entry.Type == ECardType.Item)
        {
            _run.MetadataOverrides?.ApplyToCard(ci);
            entry.Size = ShopEngine.ParseSize(ci.EffectiveSize.ToString());
        }

        // G-01 服务端侧（#28）：重建 CoreCard 前先以单卡预览测出无 PermanentAdd 时的自光环/附魔期望基线
        // （含 Shiny 的 Multicast +1、Golden 的 SellPrice 2x 与主动卡隐含 Multicast=1），
        // 严禁把自光环终值或隐含基数 1 烘烤进 PermanentAdd 导致 Multi=x4 / SellPrice 翻倍。
        Dictionary<string, double>? selfAuraBaselines = null;
        double selfSellAuraMult = 1.0;
        if (ci.ActiveAuras.Count > 0 || !string.IsNullOrEmpty(ci.Enchantment) || ci.ExtraEnchantments.Count > 0)
        {
            int origSlot = ci.StartSlot;
            var preview = PlayerStateFactory.CreateForQuery(
                run: _run,
                playerId: "ensure_core_preview",
                displayName: "ensure_core_preview",
                previewCards: new[] { ci },
                copyExclusionSet: false,
                applyLayeredPlayerState: true);
            if (entry.Type == ECardType.Skill)
                preview.Skills.Add(ci);
            else if (entry.Type == ECardType.SocketEffect)
                preview.SocketEffects.Add(ci);
            else
                preview.Hand.TryAddAuto(ci);

            AuraEngine.RecalculateAuras(preview, null, RuleScope.OutOfCombat, (int)_run.Day, (int)_run.Hour, _repo);
            selfAuraBaselines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (string pk in ci.EnumeratePresentAttributeKeys())
                selfAuraBaselines[pk] = ci.GetAttribute(pk, _repo.GameMode.StandardPrices);
            if (!selfAuraBaselines.ContainsKey("Multicast"))
                selfAuraBaselines["Multicast"] = ci.GetAttribute("Multicast", _repo.GameMode.StandardPrices);
            double sellAddMult = ci.AuraAdditiveMult.GetValueOrDefault("SellPrice", 0.0);
            double sellPureMult = ci.AuraMult.GetValueOrDefault("SellPrice", 1.0);
            selfSellAuraMult = Math.Max(0.0, 1.0 + sellAddMult) * sellPureMult;

            ci.AuraAdd.Clear();
            ci.AuraMult.Clear();
            ci.AuraAdditiveMult.Clear();
            ci.EnchantmentAuraAdd.Clear();
            ci.EnchantmentAuraMult.Clear();
            ci.EnchantmentAuraAdditiveMult.Clear();
            ci.StartSlot = origSlot;
        }

        foreach (var (ak, av) in entry.Attributes)
        {
            // CurrentAmmo 属于实时弹药计数而非静态基线，不可写入 PermanentAdd["Ammo"] 污染上限计算
            if (ak == ECardAttributeType.Ammo)
                continue;
            string key = ak.ToString();
            if (ak == ECardAttributeType.BuyPrice && av == 0 && !(coreTpl.Attributes?.ContainsKey("BuyPrice") ?? false))
                continue;
            if (ak == ECardAttributeType.SellPrice &&
                !ci.BaseAttributes.ContainsKey("SellPrice") &&
                !(coreTpl.Attributes?.ContainsKey("SellPrice") ?? false))
            {
                double normalizedSell = (_run.CustomRules.HasMutator(MutatorCatalog.DoubleEconomy) &&
                                         entry.Type is ECardType.Item or ECardType.Skill &&
                                         av > 0)
                    ? av / 2.0
                    : av;
                if (selfSellAuraMult > 1e-6 && Math.Abs(selfSellAuraMult - 1.0) > 1e-6)
                    normalizedSell /= selfSellAuraMult;
                int defaultSell = entry.Type == ECardType.Item
                    ? ShopEngine.PriceFor(entry.Size, entry.Tier, _repo.GameMode.StandardPrices).Sell
                    : 0;
                double sellDiff = Math.Round(normalizedSell) - defaultSell;
                if (Math.Abs(sellDiff) < 1e-6) continue;
                ci.PermanentAdd[key] = sellDiff;
                continue;
            }
            double baseVal = selfAuraBaselines != null && selfAuraBaselines.TryGetValue(key, out double selfBase)
                ? selfBase
                : ShopEngine.ResolveImplicitBaseAttribute(ci, key);
            // 防止历史污染存档中的孤立输出量级属性（卡牌模板/附魔/任务均无该输出能力）被永久固化进 PermanentAdd，导致无直伤卡持续挂出假红标伤害
            if (CardInstance.IsOutputMagnitudeAttribute(key) && !ci.HasNativeOutputAttribute(key))
                continue;
            if (Math.Abs(av - baseVal) > 1e-6)
                ci.PermanentAdd[key] = av - baseVal;
        }
        ci.RefillAmmoToMax();
        if (entry.Socket.HasValue) ci.StartSlot = (int)entry.Socket.Value;
        entry.CoreCard = ci;
        return ci;
    }

    // ── 移牌 / 选技能 / 选遭遇 / EncounterStep 执行 ─────────────────────────

    private Outcome OnMoveItem(MoveItemCommand cmd)
    {
        if (_runEnded || _run.State is ERunState.Combat or ERunState.PVPCombat
            or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
        {
            return NotAllowed($"当前状态（{_run.State}）不允许移动物品");
        }
        string id = cmd.InstanceId.Value;
        if (string.IsNullOrEmpty(id)) return NotFound("卡牌实例 ID 不能为空");
        if (!_run.Cards.TryGetValue(id, out var card)) return NotFound("未找到要移动的卡牌：" + id);
        if (card.Owner != ECombatantId.Player) return NotAllowed("无法移动非玩家拥有的卡牌：" + id);
        if (card.Type != ECardType.Item) return NotAllowed($"只能移动物品类型卡牌，当前类型为 {card.Type}");
        if (_run.IsHandLockedNow && (card.Section == EInventorySection.Hand || cmd.Section == EInventorySection.Hand))
        {
            return NotAllowed("手牌已被异界锁链焊死，完成今日对决后自动解锁（背包内仍可自由整理）");
        }
        return MoveOwnedCard(card, cmd.TargetSockets, cmd.Section);
    }

    private Outcome MoveOwnedCard(RunState.CardEntry card, List<EContainerSocketId>? targetSockets, EInventorySection targetSection)
    {
        if (_run.IsHandLockedNow && (card.Section == EInventorySection.Hand || targetSection == EInventorySection.Hand))
        {
            return NotAllowed("手牌已被异界锁链焊死，完成今日对决后自动解锁（背包内仍可自由整理）");
        }
        bool coreRecreated = card.CoreCard == null;
        var coreCard = EnsureCoreCard(card);
        EInventorySection? fromSection = card.Section;
        string fromLoc = $"{fromSection}:{card.Socket}";
        int desiredSlot = targetSockets is { Count: > 0 } ? targetSockets.Min(s => (int)s) : -1;
        var preMoveSnapshot = SnapshotPlayerItemPlacements();
        var moved = new List<(RunState.CardEntry Entry, EContainerSocketId NewSocket, EInventorySection Section)>();

        // #2689 & BUG-N04 折叠空间（hex_p_pocket_fold）：将当前正受折叠缩格的手牌拖入背包前先按原尺寸还原宽度校验背包空位；
        // 若背包空位不足以容纳展开后的完整尺寸则拒单并恢复手牌折叠态，绝不产生越界/吞格。
        bool temporarilyUnfoldedForStashMove = false;
        if (fromSection == EInventorySection.Hand
            && targetSection == EInventorySection.Stash
            && (card.IsPocketFoldApplied
                || string.Equals(_run.PocketFoldTinyTargetInstanceId, card.InstanceId, StringComparison.Ordinal)
                || coreCard.AuraAdd.GetValueOrDefault("Tiny", 0.0) > 0)
            && _run.ActiveHextechIds.Contains("hex_p_pocket_fold", StringComparer.OrdinalIgnoreCase))
        {
            ClearPocketFoldAuraFromCard(card, coreCard);
            temporarilyUnfoldedForStashMove = true;
        }

        if (!TryPlaceIntoSection(card, coreCard, targetSection, desiredSlot, moved, out bool usedDegradedFallback, targetSockets))
        {
            if (temporarilyUnfoldedForStashMove)
            {
                ApplyPocketFoldAuraToCard(card, coreCard);
            }
            LogBoardAudit("MoveCard", card.InstanceId, card.TemplateId.ToString(), fromLoc, $"{targetSection}:{desiredSlot}", "目标槽位空间不足，无法移动卡牌");
            return NotAllowed("目标槽位空间不足，无法移动该卡牌");
        }
        if (temporarilyUnfoldedForStashMove)
        {
            _run.PocketFoldTinyTargetInstanceId = null;
            _needsTailStateSyncThisCommand = true;
        }

        var o = new Outcome { AppendStateSyncAtTail = usedDegradedFallback };
        o.DirtyCardIds.Add(card.InstanceId);
        EmitMoveEventIfNotPresent(o.Events, card.InstanceId, card.Section ?? targetSection, card.Socket ?? EContainerSocketId.Socket_3);
        foreach (var mv in moved)
        {
            o.DirtyCardIds.Add(mv.Entry.InstanceId);
            EmitMoveEventIfNotPresent(o.Events, mv.Entry.InstanceId, mv.Section, mv.NewSocket);
        }

        // V13.1 拖拽加速（Top 9）+ P1-39 + BUG-N04：纯储藏箱内部换位若涉及任意 Stash 卡（含原地未动旁观光环卡）的 Stash/HandAndStash 光环，
        // 仍走完整光环刷新确保价格/属性 100% 精准；若存在折叠空间或背包内有残留折叠态，同样先做全盘幂等解折叠校验再返回。
        bool isPureStashReorder = fromSection == EInventorySection.Stash && targetSection == EInventorySection.Stash;
        if (isPureStashReorder && !HasStashRelevantAura(card, moved))
        {
            if (card.Socket.HasValue) coreCard.StartSlot = (int)card.Socket.Value;
            foreach (var mv in moved)
            {
                if (mv.Entry.CoreCard != null)
                    mv.Entry.CoreCard.StartSlot = (int)mv.NewSocket;
            }
            bool hasAnyStaleFoldInStash = _run.ActiveHextechIds.Contains("hex_p_pocket_fold", StringComparer.OrdinalIgnoreCase)
                || _run.Cards.Values.Any(e => e.Owner == ECombatantId.Player && e.Type == ECardType.Item
                    && (e.IsPocketFoldApplied || (e.CoreCard != null && e.CoreCard.AuraAdd.GetValueOrDefault("Tiny", 0.0) > 0)));
            if (hasAnyStaleFoldInStash)
            {
                SyncHextechPocketFoldOutOfCombat(o.DirtyCardIds, flagTailSyncOnTargetSwitch: true);
                if (!_run.StashGrid.ValidateInvariants(out _))
                    RebuildGridDeterministically(_run.StashGrid, _run.HandGrid, EInventorySection.Stash);
            }
            LogBoardAudit("MoveCard", card.InstanceId, card.TemplateId.ToString(), fromLoc, $"{card.Section}:{card.Socket}");
            return o;
        }

        // V13.1 拖拽加速（Top 9）：若场上、技能、货架与当前遭遇均不存在任何活跃光环源或已挂载光环修饰，
        // 直接跳过全量 CorePlayer 重建与 AuraEngine 双趟重算，仅确保网格不变量并同步移位差分。
        bool needsAuraRecalc = HasAnyRelevantAuraForMove();
        if (needsAuraRecalc)
        {
            int prevEventCount = o.Events.Count;
            var p1Core = BuildCorePlayerFromRun();
            var selectionCards = CollectSelectionCoreCards();
            var moveBatch = OutOfCombatController.OnCardMoved(
                p1Core, _repo, activeEncounterCard: _run.CurrentEncounterCoreCard,
                selectionCards: selectionCards,
                movedCard: coreCard,
                rng: _rng,
                currentEncounterId: _run.CurrentEncounterId,
                captureAuraSnapshots: true);
            ApplyOutOfCombatBatchWithDirty(p1Core, moveBatch, o.Events, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds);
            if (selectionCards.Count > 0)
                SyncShelfEntriesDiff(o.Events, o.DirtyCardIds);

            // P0-13：统一委托 RunState.CollectEventReferencedCardIds 登记全部事件引用实体 ID（含变形/还原/效果/光环/升级/附魔）
            if (o.Events.Count > prevEventCount)
            {
                RunState.CollectEventReferencedCardIds(o.Events.Skip(prevEventCount), o.DirtyCardIds);
            }

            ReconcileAndVerifyBoardInvariants("MoveCard", o.DirtyCardIds, o.Events, preMoveSnapshot);
            SyncDisplacedCorePlacementsAndEmitDiffs(p1Core, preMoveSnapshot, o.DirtyCardIds, o.Events);
        }
        else
        {
            if (card.Socket.HasValue) coreCard.StartSlot = (int)card.Socket.Value;
            foreach (var mv in moved)
            {
                if (mv.Entry.CoreCard != null)
                    mv.Entry.CoreCard.StartSlot = (int)mv.NewSocket;
            }
            if (coreRecreated)
            {
                o.Events.AddRange(_run.SyncEntryFromCoreCardAndDiff(card, _repo.GameMode.StandardPrices));
            }
            ReconcileAndVerifyBoardInvariants("MoveCard", o.DirtyCardIds, o.Events, preMoveSnapshot);
        }

        LogBoardAudit("MoveCard", card.InstanceId, card.TemplateId.ToString(), fromLoc, $"{card.Section}:{card.Socket}");
        if (_run.State == ERunState.Encounter)
            _shop.RefreshDynamicWonderlandStepPreviewsForCurrentShelf();
        return o;
    }

    /// <summary>P0-13：检查卡牌或其模板/附魔是否携带 TTriggerOnCardMoved 局外移动触发被动。</summary>
    private static bool HasMoveTriggeredAbility(CardInstance? ci, BazaarCore.Models.CardTemplate? tpl, EEnchantmentType? entryEnchantment = null)
    {
        if (ci != null)
        {
            foreach (var ab in ci.ActiveAbilities)
            {
                if (string.Equals(ab.Trigger?.Type, "TTriggerOnCardMoved", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        if (tpl?.Abilities != null)
        {
            foreach (var ab in tpl.Abilities.Values)
            {
                if (string.Equals(ab.Trigger?.Type, "TTriggerOnCardMoved", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        if (entryEnchantment.HasValue &&
            tpl?.Enchantments != null &&
            tpl.Enchantments.TryGetValue(entryEnchantment.Value.ToString(), out var enchData) &&
            enchData?.Abilities != null)
        {
            foreach (var ab in enchData.Abilities.Values)
            {
                if (string.Equals(ab.Trigger?.Type, "TTriggerOnCardMoved", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private bool HasStashRelevantAura(
        RunState.CardEntry primary,
        List<(RunState.CardEntry Entry, EContainerSocketId NewSocket, EInventorySection Section)> moved)
    {
        bool EntryNeedsStashAura(RunState.CardEntry entry)
        {
            if (entry.Enchantment.HasValue)
                return true;
            var ci = entry.CoreCard;
            if (ci != null)
            {
                if (ci.AuraAdd.Count > 0 || ci.AuraMult.Count > 0 || ci.AuraTags.Count > 0)
                    return true;
                if (HasMoveTriggeredAbility(ci, null, entry.Enchantment))
                    return true;
                foreach (var aura in ci.ActiveAuras)
                {
                    if (IsStashActiveIn(aura.ActiveIn))
                        return true;
                }
                return false;
            }
            var tpl = _repo.GetCard(RunState.ResolveCoreTemplateId(entry));
            if (HasMoveTriggeredAbility(null, tpl, entry.Enchantment))
                return true;
            if (tpl?.Auras != null)
            {
                foreach (var aura in tpl.Auras.Values)
                {
                    if (IsStashActiveIn(aura.ActiveIn))
                        return true;
                }
            }
            return false;
        }

        static bool IsStashActiveIn(string? activeIn)
            => !string.IsNullOrEmpty(activeIn) && (
                string.Equals(activeIn, "HandAndStash", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(activeIn, "Stash", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(activeIn, "StashOnly", StringComparison.OrdinalIgnoreCase) ||
                activeIn.Contains("Stash", StringComparison.OrdinalIgnoreCase));

        if (EntryNeedsStashAura(primary)) return true;
        foreach (var mv in moved)
        {
            if (EntryNeedsStashAura(mv.Entry)) return true;
        }

        // P1-39 & P0-13：扫描整个 Stash（最多 10 张）以识别原地未动的旁观光环卡或 TTriggerOnCardMoved 移动触发被动卡
        foreach (var entry in _run.Cards.Values)
        {
            if (entry.Owner == ECombatantId.Player &&
                entry.Section == EInventorySection.Stash &&
                EntryNeedsStashAura(entry))
            {
                return true;
            }
        }
        return false;
    }

    private bool HasAnyRelevantAuraForMove()
    {
        if (_run.PlayerAuraAdd.Count > 0 || _run.PlayerAuraMult.Count > 0 || _run.PlayerAuraAdditiveMult.Count > 0)
            return true;
        if (_run.CurrentEncounterCoreCard != null &&
            (HasOutOfCombatActiveAura(_run.CurrentEncounterCoreCard, null, inStash: false) ||
             HasMoveTriggeredAbility(_run.CurrentEncounterCoreCard, null)))
            return true;

        foreach (var entry in _run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player && !_run.SelectionSet.Contains(entry.InstanceId))
                continue;
            bool inStash = entry.Owner == ECombatantId.Player && entry.Section == EInventorySection.Stash;
            var ci = entry.CoreCard;
            if (ci != null)
            {
                if (HasCardAppliedAuraModifiers(ci) ||
                    HasOutOfCombatActiveAura(ci, null, inStash) ||
                    HasMoveTriggeredAbility(ci, null, entry.Enchantment))
                    return true;
            }
            else if (entry.Type is ECardType.Item or ECardType.Skill or ECardType.SocketEffect)
            {
                var tpl = _repo.GetCard(RunState.ResolveCoreTemplateId(entry));
                if (HasOutOfCombatActiveAura(null, tpl, inStash) || HasMoveTriggeredAbility(null, tpl, entry.Enchantment))
                    return true;
            }
        }
        return false;
    }

    private static bool HasCardAppliedAuraModifiers(CardInstance ci)
        => ci.AuraAdd.Count > 0 || ci.AuraMult.Count > 0 || ci.AuraAdditiveMult.Count > 0
        || ci.AuraTags.Count > 0 || ci.AuraRemovedTags.Count > 0
        || ci.HasAnyEnchantmentAuraModifiers;

    private static bool IsAuraActiveOutOfCombat(string? worksIn, string? activeIn, bool inStash)
    {
        if (string.Equals(worksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase))
            return false;
        return inStash
            ? !string.Equals(activeIn, "HandOnly", StringComparison.OrdinalIgnoreCase)
            : !string.Equals(activeIn, "StashOnly", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasOutOfCombatActiveAura(CardInstance? ci, BazaarCore.Models.CardTemplate? tpl, bool inStash)
    {
        if (ci != null)
        {
            if (ci.IsDestroyed || ci.IsDisabled) return false;
            var auras = ci.ActiveAuras;
            for (int i = 0; i < auras.Count; i++)
            {
                var aura = auras[i];
                if (IsAuraActiveOutOfCombat(aura.WorksIn, aura.ActiveIn, inStash))
                    return true;
            }
            return false;
        }
        if (tpl?.Auras is { Count: > 0 })
        {
            foreach (var aura in tpl.Auras.Values)
            {
                if (IsAuraActiveOutOfCombat(aura.WorksIn, aura.ActiveIn, inStash))
                    return true;
            }
        }
        return false;
    }

    private Outcome OnSelectSkill(SelectSkillCommand cmd)
    {
        if (_runEnded || _run.State is not (ERunState.Encounter or ERunState.Loot or ERunState.LevelUp))
            return NotAllowed($"当前状态（{_run.State}）不允许选择技能");

        string id = cmd.InstanceId.Value;
        if (string.IsNullOrEmpty(id)) return NotFound("技能实例 ID 不能为空");
        if (!_run.Cards.TryGetValue(id, out var card))
            return NotFound("未找到对应技能：" + id);
        if (card.Owner != null)
            return NotAllowed("该技能已被持有：" + id);
        if (!_run.SelectionSet.Contains(id))
            return NotAllowed("该技能不在当前可选列表中：" + id);

        if (card.Type == ECardType.EncounterStep)
        {
            if (_shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext))
                return NotAllowed("当前阶段已达到最大选择次数");
            return ExecuteEncounterStepSelection(card);
        }
        if (card.Type != ECardType.Skill)
            return NotAllowed($"卡牌 {id} 不是技能类型（当前为 {card.Type}）");
        if (_shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext))
            return NotAllowed("当前阶段已达到最大选择次数");

        return EquipCandidateSkill(card, isStarterOrFree: !StartSelectionDone || _run.SelectionRules.SelectionIsFree);
    }

    private Outcome EquipCandidateSkill(RunState.CardEntry card, bool isStarterOrFree)
    {
        var o = new Outcome();
        // 海克斯模式虚拟强化卡选择：零费用、不融合、装备进技能栏随时悬停查看，并立即结算即时收益后弹栈推进
        if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(card.CustomCardId, out string chosenHexId) &&
            HextechAugmentCatalog.TryGet(chosenHexId) is { } chosenHexMeta)
        {
            _run.SelectionSet.Remove(card.InstanceId);
            card.Owner = ECombatantId.Player;
            card.IsFreeCandidate = false;
            card.Socket = null;
            card.Section = null;
            card.Attributes[ECardAttributeType.BuyPrice] = 0;

            var hexCore = EnsureCoreCard(card);
            hexCore.BaseAttributes["BuyPrice"] = 0;
            o.DirtyCardIds.Add(card.InstanceId);

            if (!_run.ActiveHextechIds.Contains(chosenHexMeta.Id, StringComparer.OrdinalIgnoreCase))
                _run.ActiveHextechIds.Add(chosenHexMeta.Id);
        _run.VisualBindingsRevision++;
            _run.HextechStageIndex = Math.Max(_run.HextechStageIndex, Math.Max(1, _run.PendingHextechStage));
            _run.PendingHextechStage = 0;
            _run.IsInHextechSelection = false;
            _run.HextechOfferIds.Clear();
            _run.HextechRerollsLeft = 0;
            _run.HextechRerollCountInStage = 0;
            _run.VisualBindingsRevision++;

            o.Events.Add(new GameSimEventCardPurchased(card.InstanceId, 0u, null, null, ECombatantId.Player));
            o.Events.Add(new GameSimEventPlayerSkillEquipped(card.InstanceId, ECombatantId.Player));

            ApplyHextechInstantEffects(chosenHexMeta, o.Events, o.DirtyCardIds);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            _run.SelectionsMadeInCurrentContext = 0;
            ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
            return o;
        }

        // P1-41：与官方客户端 CardOperationUtility 严格对齐：缺 BuyPrice 键时按 0 金免费放行（ShopEngine/EncounterStepEngine 对收费技能均显式写入 BuyPrice）
        int buyPrice = isStarterOrFree
            ? 0
            : (card.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int explicitPrice)
                ? Math.Max(0, explicitPrice)
                : 0);
        int gold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        if (gold < buyPrice) return NotAllowed($"金币不足：需要 {buyPrice}，当前仅有 {gold}");

        // Q38/Q39：技能严格去重与升阶规则：
        //   · 同阶且 < Diamond -> 二合一升至下一阶；
        //   · 已持有更低阶同名技能（如野怪掉落更高阶）-> 原地升阶至新卡阶级（不创建第二个同名技能）；
        //   · 已持有同阶 Diamond+ 或更高阶同名技能 -> 拒绝购买/拾取（且不扣费）。
        var fuseTarget = StartSelectionDone ? FindFuseTarget(card) : null;
        bool isSameTierFuse = fuseTarget != null;
        if (fuseTarget == null)
        {
            string cardCoreId = RunState.ResolveCoreTemplateId(card);
            var existingOwnedSkill = _run.Cards.Values.FirstOrDefault(c =>
                c.Owner == ECombatantId.Player &&
                c.Type == ECardType.Skill &&
                string.Equals(RunState.ResolveCoreTemplateId(c), cardCoreId, StringComparison.OrdinalIgnoreCase));
            if (existingOwnedSkill != null)
            {
                if (existingOwnedSkill.Tier >= card.Tier)
                    return NotAllowed($"已持有更高或同品阶的同名技能（当前品阶 {existingOwnedSkill.Tier}）");
                fuseTarget = existingOwnedSkill;
            }
        }

        int goldBeforeSkill = gold;
        if (buyPrice > 0)
            _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Gold, -buyPrice, minBase: 0);
        int goldAfterSpend = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);

        if (fuseTarget != null)
        {
            string selectedId = card.InstanceId;
            _run.Cards.Remove(selectedId);
            _run.SelectionSet.Remove(selectedId);
            if (_run.State == ERunState.Loot)
                _shop.ConsumeMonsterLootSelection(card);

            // P0-19：技能二合一融合在同包 SimUpdateCard 中临时保留 selectedId 的 Placement(Owner = Player)，
            // 使客户端 BoardManager.OnCardFusedHandler (L3676) 命中原生飞入动画与技能栏刷新分支
            card.Owner = ECombatantId.Player;
            card.IsFreeCandidate = false;
            card.Section = null;
            card.Socket = null;
            o.ExtraSimCards.Add(card);
            _run.PendingTransientSimCards.Add(card);

            // P1-38 & D1-P2-04 & Layer 1B 唯一收口：按有效附魔槽位上限合并双方永久附魔，按完整内容键变化判定递增 VisualBindingsRevision
            EnsureCoreCard(fuseTarget);
            var fuseEnchResult2 = EnchantmentConvergenceHub.MergeOnFusion(_run, fuseTarget, card);
            EEnchantmentType? fusedEnchantment = fuseTarget.Enchantment
                ?? EnchantmentConvergenceHub.ParseEnchantmentOrNull(fuseEnchResult2.EffectivePrimaryEnchantment);
            bool enchantmentChanged = fuseEnchResult2.PrimaryChanged || fuseEnchResult2.ExtraEnchantmentsChanged;

            ETier nextTier = isSameTierFuse ? fuseTarget.Tier + 1 : card.Tier;
            MergeShelfPermanentModifiersIntoFuseTarget(card, fuseTarget);
            UpgradeCardEntryToTier(fuseTarget, nextTier, o.DirtyCardIds, o.Events);

            // P1-38 & P2-12：技能融合不重复发 CardUpgraded/CardEnchanted，且规范技能无网格槽位（LeftSocketId=null, Section=null）
            o.Events.Add(new GameSimEventCardPurchased(
                selectedId,
                (uint)buyPrice,
                null,
                null,
                ECombatantId.Player));
            o.Events.Add(new GameSimEventCardFused(selectedId, fuseTarget.InstanceId, nextTier, fusedEnchantment));
            o.Events.Add(new GameSimEventCardDisposed(selectedId, ECardDisposalReason.Cleared));

            if (fuseTarget.CoreCard != null)
            {
                bool suppressUpgradedBecausePurchased = StartSelectionDone;
                var selCards = CollectSelectionCoreCards();
                var p1Buy = BuildCorePlayerFromRun();
                var buyBatch = OutOfCombatController.OnItemPurchased(
                    p1Buy, fuseTarget.CoreCard, _repo, _rng, _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard,
                    isFree: isStarterOrFree,
                    isFusion: true,
                    selectionCards: selCards);
                ApplyOutOfCombatBatch(p1Buy, buyBatch, o.Events, syncBoardDiffs: false);

                var p1Upg = BuildCorePlayerFromRun();
                var upgBatch = OutOfCombatController.OnCardUpgraded(
                    p1Upg, fuseTarget.CoreCard, _repo, _rng, isFusion: suppressUpgradedBecausePurchased,
                    currentEncounterId: _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard,
                    selectionCards: selCards);
                ApplyOutOfCombatBatch(p1Upg, upgBatch, o.Events, syncBoardDiffs: false);

                if (enchantmentChanged && fusedEnchantment.HasValue)
                {
                    var p1Ench = BuildCorePlayerFromRun();
                    var enchBatch = OutOfCombatController.OnCardEnchanted(
                        p1Ench, fuseTarget.CoreCard, _repo, _rng,
                        currentEncounterId: _run.CurrentEncounterId,
                        activeEncounterCard: _run.CurrentEncounterCoreCard,
                        selectionCards: selCards);
                    ApplyOutOfCombatBatch(p1Ench, enchBatch, o.Events, syncBoardDiffs: false);
                }

                // P0-14：技能融合分支补齐 TTriggerOnCardSelected 派发并同步 ExclusionSet（解锁 Partner Portal - Forja 并排除 Partner Portal）
                if (fuseTarget.CoreCard.Template.Abilities.Values.Any(a => TriggerContainsType(a.Trigger, "TTriggerOnCardSelected")))
                {
                    var p1Sel = BuildCorePlayerFromRun();
                    var selBatch = OutOfCombatController.OnCardSelected(
                        p1Sel, fuseTarget.CoreCard, _repo, _rng,
                        currentEncounterId: _run.CurrentEncounterId,
                        activeEncounterCard: _run.CurrentEncounterCoreCard,
                        selectionCards: selCards);
                    ApplyOutOfCombatBatch(p1Sel, selBatch, o.Events, syncBoardDiffs: true);
                }
            }

            if (buyPrice > 0)
                DispatchPlayerAttributeChanged("Gold", goldBeforeSkill, goldAfterSpend, o.Events);

            RecordChallengeForCard("TTriggerOnCardPurchased", fuseTarget, buyPriceOverride: buyPrice, isFusion: true);
            RecordChallengeForCard("TTriggerOnCardUpgraded", fuseTarget, isFusion: true);

            RecalculateAurasAndSyncBoard(o.Events);
            Console.WriteLine($"[RunEngine] SKILL FUSE {card.TemplateId} -> {fuseTarget.InstanceId} tier={nextTier} ench={fusedEnchantment}");
        }
        else
        {
            // P2-12：保留原候选技能卡 InstanceId 并变更 Owner=Player（绝不先销毁），
            // 规范技能无网格槽位（CardPurchased LeftSocketId=null / Section=null，移除冗余 CardMoved(Hand, Socket_0)），
            // 由同包 SimUpdateCard.Placement(Owner=Player)（在 GameSimHandler.ProcessEvents 前生效）+ CardPurchased + PlayerSkillEquipped 驱动客户端原生装备与动画！
            _run.SelectionSet.Remove(card.InstanceId);
            card.Owner = ECombatantId.Player;
            card.IsFreeCandidate = false;
            card.Socket = null;
            card.Section = null;
            card.Attributes[ECardAttributeType.BuyPrice] = 0;
            if (_run.State == ERunState.Loot)
                _shop.ConsumeMonsterLootSelection(card);

            var skCore = EnsureCoreCard(card);
            skCore.BaseAttributes["BuyPrice"] = 0;
            o.DirtyCardIds.Add(card.InstanceId);

            o.Events.Add(new GameSimEventCardPurchased(
                card.InstanceId,
                (uint)buyPrice,
                null,
                null,
                ECombatantId.Player));
            o.Events.Add(new GameSimEventPlayerSkillEquipped(card.InstanceId, ECombatantId.Player));

            // 装备技能后触发购买钩子（开局后，含 activeEncounterCard、selectionCards、isFree、isFusion）并重算局外光环
            var p1Core = BuildCorePlayerFromRun();
            var selCards = CollectSelectionCoreCards();
            var batch = StartSelectionDone
                ? OutOfCombatController.OnItemPurchased(
                    p1Core, skCore, _repo, _rng, _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard,
                    isFree: isStarterOrFree,
                    isFusion: false,
                    selectionCards: selCards)
                : OutOfCombatController.RecalculateOutOfCombatAuras(
                    p1Core, _repo, activeEncounterCard: _run.CurrentEncounterCoreCard,
                    selectionCards: selCards);
            ApplyOutOfCombatBatch(p1Core, batch, o.Events, syncBoardDiffs: true);

            // P0-14：新装备技能分支补齐 TTriggerOnCardSelected 派发（Partner Portal 8 个免费专属技能在 OnItemPurchased 中因 isFree 早退，
            // 必须显式派发 OnCardSelected 并经 ApplyOutOfCombatBatch 同步 ps.ExclusionSet 回 _run.ExclusionSet，彻底解锁 8 座 Forja 祭坛）
            if (skCore.Template.Abilities.Values.Any(a => TriggerContainsType(a.Trigger, "TTriggerOnCardSelected")))
            {
                var p1Sel = BuildCorePlayerFromRun();
                var selBatch = OutOfCombatController.OnCardSelected(
                    p1Sel, skCore, _repo, _rng,
                    currentEncounterId: _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard,
                    selectionCards: selCards);
                ApplyOutOfCombatBatch(p1Sel, selBatch, o.Events, syncBoardDiffs: true);
            }

            if (buyPrice > 0)
                DispatchPlayerAttributeChanged("Gold", goldBeforeSkill, goldAfterSpend, o.Events);

            RecordChallengeForCard("TTriggerOnCardPurchased", card, buyPriceOverride: buyPrice, isFusion: false);

            if (selCards.Count > 0)
                SyncShelfEntriesDiff(o.Events);
        }

        _run.SelectionsMadeInCurrentContext++;
        bool reachedMax = _shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext);

        if (!StartSelectionDone)
        {
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            StartSelectionDone = true;
            if (_run.PendingLevelUp)
            {
                ExecutePostActionTransitionWithSplit(o, next => PushChoiceAndEnterLevelUp(next.Events));
                return o;
            }
            _run.SelectionsMadeInCurrentContext = 0;
            ExecutePostActionTransitionWithSplit(o, next => next.Events.AddRange(DealHourEncountersAndClearActive()));
            return o;
        }

        if (_run.State == ERunState.LevelUp && (!_run.SelectionRules.CanSelectMultiple || reachedMax))
        {
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            // P1-11 & P1-12：隔离 LevelUp 选技（PlayerSkillEquipped）与跨小时（RunHourChanged->6）+ Choice CardDealt，消除 10.1s 时钟锁死
            ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
            return o;
        }

        if (_run.State == ERunState.Loot && !reachedMax && _run.SelectionRules.CanSelectMultiple &&
            _run.SelectionSet.Count == 0 && _shop.HasRemainingMonsterLootCandidates())
        {
            bool dealtNextPage = false;
            ExecutePostActionTransitionWithSplit(o, next =>
            {
                if (TryDealCurrentMonsterLootPagePreservingActiveEncounter(out var nextPageEvents))
                {
                    dealtNextPage = true;
                    next.Events.AddRange(nextPageEvents);
                    TriggerOnEncounterCardsDealtOnly(_run.CurrentEncounterId, next.Events);
                }
            });
            if (dealtNextPage)
                return o;
        }

        if (_run.State == ERunState.Loot && (!_run.SelectionRules.CanSelectMultiple || reachedMax || (_run.SelectionSet.Count == 0 && !_shop.HasRemainingMonsterLootCandidates())))
        {
            ApplyWillAutoSellOnExitIfNeeded(o.Events);
            ClearPendingExpeditionAfterLootIfNeeded(o.Events);
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
            return o;
        }

        if ((!_run.SelectionRules.CanSelectMultiple || reachedMax) && _run.State == ERunState.Encounter)
        {
            string? exitingStepId = _run.CurrentEncounterId;
            string? exitingRootId = _run.ParentEncounterTemplateId ?? exitingStepId;
            TriggerOnEncounterExited(_run.CurrentEncounterId, o.Events);
            ApplyWillAutoSellOnExitIfNeeded(o.Events);
            FlushPendingEncounterExitXp(o.Events);
            bool hadEncounterAuras = _run.CurrentEncounterCoreCard?.ActiveAuras.Count > 0;
            _run.CurrentEncounterCoreCard = null;
            if (hadEncounterAuras)
                RecalculateAurasAndSyncBoard(o.Events);
            Guid? nextOnExit = _run.SelectionRules.NextEncounterOnExit;
            bool hasNextEnc = nextOnExit is Guid ng && ng != Guid.Empty && (_pool.IsAssetValid(ng.ToString()) || _repo.GetCard(ng.ToString()) != null);
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: hasNextEnc));
            ExecutePostActionTransitionWithSplit(o, next => ExitEncounterOrAdvance(next, nextOnExit, exitingRootId, exitingStepId));
            return o;
        }

        // V7-1.5：多选遭遇（含商店）内获得升级经验时推迟至离开遭遇后再结算 LevelUp。
        return o;
    }

    private Outcome OnSelectEncounter(SelectEncounterCommand cmd)
    {
        if (_runEnded || _run.State is ERunState.Combat or ERunState.PVPCombat or ERunState.Pedestal
            or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
        {
            return NotAllowed($"当前状态（{_run.State}）不允许选择遭遇");
        }

        string id = cmd.InstanceId.Value;
        if (string.IsNullOrEmpty(id)) return NotFound("遭遇实例 ID 不能为空");
        if (!_run.Cards.TryGetValue(id, out var card)) return NotFound("未找到对应遭遇：" + id);
        if (!_run.SelectionSet.Contains(id))
            return NotAllowed($"遭遇 {id} 不在当前可选列表中");

        if (card.Type == ECardType.EncounterStep)
        {
            if (_run.State is not (ERunState.Encounter or ERunState.LevelUp or ERunState.Loot))
                return NotAllowed($"当前状态（{_run.State}）无法选择奇遇分支 {id}");
            return ExecuteEncounterStepSelection(card);
        }

        if (card.Type is not (ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter))
            return NotAllowed($"卡牌 {id} 不是有效的遭遇卡（当前为 {card.Type}）");

        if (_run.State is not (ERunState.Choice or ERunState.LevelUp or ERunState.Encounter))
            return NotAllowed($"当前状态（{_run.State}）无法选择遭遇 {id}");

        return ExecuteEncounterCardSelection(card);
    }

    private Outcome ExecuteEncounterCardSelection(RunState.CardEntry card)
    {
        var o = new Outcome();
        bool leavingLevelUp = _run.State == ERunState.LevelUp;
        bool enteringFromHourChoice = _run.State == ERunState.Choice;
        string encId = RunState.ResolveCoreTemplateId(card);

        // 若选中的是 PvP 战斗卡且处于多真人锦标赛同步屏障期，优先校验拦截，绝不破坏当前 Choice 与棋盘
        if (card.Type == ECardType.PvpEncounter)
        {
            var barrier = CheckTournamentPvpBarrier();
            if (barrier is { CanStartPvp: false })
            {
                // P2-11：对齐客户端 NetErrorHandler 精确英文静默白名单，避免等待轮询刷屏 LogError
                return NotAllowed(OfficialTournamentPvpWaitMessage, messageId: "TournamentPvpWait");
            }
        }

        // D2-P1-07 & v17.3 一票进一次：探险房前置只读校验必须位于 OnHourStarted/OnEncounterSelected/OnCardSelected、修改 Visited* 与 ActivateEncounterCard 摘卡之前，
        // 既避免无票时产生副作用或误摘卡，又记录入房前持有的匹配门票列表，确保每次进入严格消耗且仅消耗 1 张门票。
        bool isExpeditionRoom = CardPool.IsExpeditionRoomTemplate(encId);
        List<string>? heldMatchingTicketIdsBefore = null;
        if (isExpeditionRoom)
        {
            bool requireMatchingTicket = card.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) > 0
                || (card.InstanceId?.StartsWith("exp_", StringComparison.Ordinal) == true);
            if (!_stepEngine.CanEnterExpeditionRoom(encId, requireMatchingTicket, out string? preCheckErr))
                return NotAllowed(preCheckErr ?? $"进入探险房间 {encId} 失败");
            heldMatchingTicketIdsBefore = EncounterStepEngine.FindHeldExpeditionTickets(_run)
                .Where(t => string.Equals(t.RoomEncounterId, encId, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.InstanceId)
                .ToList();
        }

        var encCore = CreateEncounterCoreCard(encId, card.InstanceId);

        // 0. B052-2：严格对齐官方时机 —— 在三选一 Choice 界面点击选定/进入当前小时的具体事件时才派发 TTriggerOnHourStarted
        //    （如汽水机产药水、图章戒指成长等），以 (Day, Hour) 幂等保护，且前置只读校验通过后才触发。
        if (enteringFromHourChoice)
        {
            var currentDayHour = (_run.Day, _run.Hour);
            if (_run.HourStartEffectsDispatchedFor != currentDayHour)
            {
                _run.HourStartEffectsDispatchedFor = currentDayHour;
                var p1Hour = BuildCorePlayerFromRun();
                var hourBatch = OutOfCombatController.OnHourStarted(
                    p1Hour, _repo, _rng, clearEndOfHourModifiers: false,
                    currentEncounterId: encId,
                    activeEncounterCard: encCore);
                ApplyOutOfCombatBatchWithDirty(
                    p1Hour, hourBatch, o.Events, syncBoardDiffs: true,
                    xpType: EExperienceType.Hour, dirtyCardIds: o.DirtyCardIds);
            }
        }

        // 1. 先派发 TTriggerOnEncounterSelected，若该遭遇卡自带 TTriggerOnCardSelected（例如 Pip / Bronze Loot +2 Gold）也同步触发
        int ticketsConsumedByTrigger = 0;
        if (encCore != null)
        {
            var p1Sel = BuildCorePlayerFromRun();
            if (isExpeditionRoom && heldMatchingTicketIdsBefore is { Count: > 1 })
            {
                // 一票进一次防双扣：官方门票自带 TTriggerOnEncounterSelected -> TActionCardDestroy(Self)；
                // 持有多张同种门票时仅保留第 1 张参与本轮触发，其余副本留待次日再进，杜绝一次进房全票清空。
                var preserveIds = new HashSet<string>(heldMatchingTicketIdsBefore.Skip(1), StringComparer.Ordinal);
                var extraHand = p1Sel.Hand.Cards.Where(c => preserveIds.Contains(c.InstanceId)).ToList();
                foreach (var ec in extraHand) p1Sel.Hand.Remove(ec);
                var extraStash = p1Sel.Stash.Cards.Where(c => preserveIds.Contains(c.InstanceId)).ToList();
                foreach (var ec in extraStash) p1Sel.Stash.Remove(ec);
            }
            var selBatch = OutOfCombatController.OnEncounterSelected(
                p1Sel, encCore, _repo, _rng, encId, activeEncounterCard: encCore);
            ApplyOutOfCombatBatchWithDirty(p1Sel, selBatch, o.Events, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds);

            if (encCore.Template.Abilities.Values.Any(a =>
                    string.Equals(a.Trigger?.Type, "TTriggerOnCardSelected", StringComparison.OrdinalIgnoreCase)))
            {
                var p1CardSel = BuildCorePlayerFromRun();
                var cardSelBatch = OutOfCombatController.OnCardSelected(
                    p1CardSel, encCore, _repo, _rng, currentEncounterId: encId, activeEncounterCard: encCore);
                ApplyOutOfCombatBatchWithDirty(p1CardSel, cardSelBatch, o.Events, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds);
            }

            if (heldMatchingTicketIdsBefore != null)
            {
                ticketsConsumedByTrigger = heldMatchingTicketIdsBefore.Count(tid => !_run.Cards.ContainsKey(tid));
            }
        }

        if (isExpeditionRoom)
        {
            string? expErr = null;
            ExecutePostActionTransitionWithSplit(o, next =>
            {
                // 前 10 天按原版固定日、10 天后启用一票进一次：仅记入当日 VisitedDayEncounterIds 防止同日重复刷进，
                // 不再写入 VisitedSingleSpawnEncounterIds，确保玩家在 10 天后（Day 11+）凭剩余或新获门票次日可再度进入。
                _run.VisitedDayEncounterIds.Add(encId);
                _run.ParentEncounterTemplateId = encId;
                ActivateEncounterCard(encId, card, next.Events, emitPurchaseIfSelected: true);
                var activeProtected = DetachActiveEncounterCardForShelfOp();
                bool needStepConsumeTicket = ticketsConsumedByTrigger == 0 && (heldMatchingTicketIdsBefore?.Count ?? 0) > 0;
                var expRes = _stepEngine.EnterExpeditionRoom(encId, consumeMatchingTicket: needStepConsumeTicket);
                RestoreActiveEncounterCardAfterShelfOp(activeProtected);
                if (!expRes.Success)
                {
                    expErr = expRes.ErrorMessage ?? $"进入探险房间 {encId} 失败";
                    return;
                }

                next.Events.AddRange(expRes.Events);
                _run.SelectionsMadeInCurrentContext = 0;
                var expTpl = _pool.Get(encId);
                _run.PendingEncounterExitXp = Math.Max(0, expTpl?.ExperienceAwardUponSelection ?? 0);
                _run.CurrentEncounterCoreCard = CreateEncounterCoreCard(encId);
                TriggerOnEncounterEnteredAndDealt(encId, next.Events);
                if (_run.State == ERunState.Encounter && _run.SelectionSet.Count == 0 && !_run.SelectionRules.CanExit)
                {
                    var rules = RunState.CloneRules(_run.SelectionRules);
                    rules.CanExit = true;
                    _run.SelectionRules = rules;
                }
            });
            if (expErr != null)
                return NotAllowed(expErr);

            if (leavingLevelUp && _run.State != ERunState.LevelUp)
            {
                var expExitTarget = o.SecondaryGameSimEvents ?? o.Events;
                if (!expExitTarget.Any(e => e is GameSimEventInterruptStateExited ixe && ixe.ExitedState == ERunState.LevelUp))
                    InsertEventBeforeFirstStateTransition(expExitTarget, new GameSimEventInterruptStateExited(ERunState.LevelUp, true));
                EmitPostLevelUpSocketsUnlockedIfNeeded(ERunState.LevelUp, expExitTarget);
            }
            return o;
        }

        // 若 OnHourStarted / OnEncounterSelected / OnCardSelected 产出了衍生卡或技能（如汽水机产药水），
        // 经 ExecutePostActionTransitionWithSplit 自动拆出前置产卡包（进战斗时自动前置并入 CombatSpawnSim.Events），
        // 彻底杜绝同包混发 CardSpawned + CardDealt 导致客户端货架翻牌跳过。
        ExecutePostActionTransitionWithSplit(o, next => TransitionToEncounterById(encId, next, selectedCard: card));
        if (leavingLevelUp && o.Error == null && _run.State != ERunState.LevelUp)
        {
            var levelExitTarget = o.CombatSpawnSim?.Events ?? o.SecondaryGameSimEvents ?? o.Events;
            bool alreadyExited = o.Events.Any(e => e is GameSimEventInterruptStateExited ixe && ixe.ExitedState == ERunState.LevelUp)
                || (o.SecondaryGameSimEvents?.Any(e => e is GameSimEventInterruptStateExited ixe && ixe.ExitedState == ERunState.LevelUp) ?? false)
                || (o.CombatSpawnSim?.Events.Any(e => e is GameSimEventInterruptStateExited ixe && ixe.ExitedState == ERunState.LevelUp) ?? false);
            if (!alreadyExited)
                InsertEventBeforeFirstStateTransition(levelExitTarget, new GameSimEventInterruptStateExited(ERunState.LevelUp, true));
            EmitPostLevelUpSocketsUnlockedIfNeeded(ERunState.LevelUp, levelExitTarget);
        }
        return o;
    }

    private void TransitionToEncounterById(string encId, Outcome o, RunState.CardEntry? selectedCard = null)
    {
        string? prevEncounterId = _run.CurrentEncounterId;
        var tpl = _pool.Get(encId);
        var coreTpl = _repo.GetCard(encId);
        string typeStr = tpl?.Type ?? coreTpl?.Type ?? "EventEncounter";
        ECardType cardType = ShopEngine.ParseCardType(typeStr);

        if (ShopEngine.IsEffectiveSingleSpawnEncounter(tpl, coreTpl))
        {
            _run.VisitedSingleSpawnEncounterIds.Add(encId);
        }
        if (!string.IsNullOrEmpty(encId))
        {
            _run.VisitedDayEncounterIds.Add(encId);
            if (!string.IsNullOrEmpty(_run.ActiveExpeditionId))
                _run.ExpeditionVisitedRoomIds.Add(encId);
        }

        _run.CurrentEncounterId = encId;

        // 1. 野怪 PvE 或 Hour 6 PvP 战斗遭遇 → 真实三段式战斗序列
        if (cardType is ECardType.CombatEncounter or ECardType.PvpEncounter)
        {
            // G-02（#5979-#5980）：若本场 PvE 战斗由 0 耗时根遭遇或独立开日事件派生（如 Thieves Guild -> Hostile Takeover -> Mr. Moo），
            // 在清空 ParentEncounterTemplateId 前记录 ZeroHourReturnAfterCombat，确保战后（含战利品/战败）回到原小时而不占小时数。
            bool fromZeroHourContext =
                GetExplicitShouldProgressHour(_run.ParentEncounterTemplateId) == false
                || GetExplicitShouldProgressHour(prevEncounterId) == false
                || !string.IsNullOrWhiteSpace(_run.ActiveOpeningEventId);
            if (fromZeroHourContext && cardType == ECardType.CombatEncounter)
            {
                _run.ZeroHourReturnAfterCombat = true;
                _run.ActiveOpeningEventId = null;
            }
            _run.ParentEncounterTemplateId = null;
            bool isPvp = encId.Equals(ShopEngine.Hour6PvpCardId, StringComparison.OrdinalIgnoreCase)
                         || (tpl?.InternalName?.Contains("PvP", StringComparison.OrdinalIgnoreCase) ?? false)
                         || (_run.Hour == 6 && cardType == ECardType.PvpEncounter)
                         || (_run.Hour == 6 && string.IsNullOrEmpty(tpl?.MonsterTemplateId));

            if (isPvp)
            {
                var barrier = CheckTournamentPvpBarrier();
                if (barrier is { CanStartPvp: false })
                {
                    // P2-11：非空 MessageId + 对齐客户端 NetErrorHandler 精确英文静默白名单
                    o.Error = new NetMessageError(
                        "TournamentPvpWait",
                        EResponseErrorType.NotAllowed,
                        OfficialTournamentPvpWaitMessage);
                    return;
                }

                // 官方协议：先发 CardPurchased(Socket=null) 使客户端 OnCardPurchased 把 PvP 对手卡移入 21 号头像槽、
                // 触发 BeginPVPTransition 并绑定 Data.CurrentEncounterController；
                // 严禁在 CombatSpawnSim 同包提前发送 CardDisposed（否则客户端 GameSimHandler 会立刻把 PvpEncounter 从
                // Data.Entities 移除，紧随其后的 CleanupVisibleCardsMissingFromEntities -> MarkStaleVisibleCardsForRemoval
                // 会绕过 IsActivePvpEncounterPortrait 将顶栏对手头像排队销毁，并导致 ReplayState/EnsureCurrentEncounterPortraitAsync 头像丢失）！
                // 正确生命周期：进战期间保留为 ActiveEncounterCardInstanceId（Owner=null, Section=null, Socket=null，绝不落对手地毯），
                // 待战后 CombatDespawnSim 离开战斗/跨天时由 ActivateEncounterCard(null) 统一发射 CardDisposed 清理。
                if (selectedCard != null)
                {
                    if (!string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId) &&
                        !string.Equals(_run.ActiveEncounterCardInstanceId, selectedCard.InstanceId, StringComparison.Ordinal) &&
                        _run.Cards.Remove(_run.ActiveEncounterCardInstanceId, out var oldActive))
                    {
                        o.Events.Add(new GameSimEventCardDisposed(oldActive.InstanceId, ECardDisposalReason.Cleared));
                    }
                    _run.SelectionSet.Remove(selectedCard.InstanceId);
                    selectedCard.Owner = null;
                    selectedCard.Section = null;
                    selectedCard.Socket = null;
                    selectedCard.State = ECardState.Alive;
                    _run.Cards[selectedCard.InstanceId] = selectedCard;
                    _run.ActiveEncounterCardInstanceId = selectedCard.InstanceId;
                    o.Events.Add(new GameSimEventCardPurchased(
                        selectedCard.InstanceId,
                        0u,
                        null,
                        null,
                        null));
                }
                FlushPendingEncounterExitXp(o.Events);
                _run.CurrentEncounterCoreCard = null;
                o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: selectedCard != null));
                RunRealCombatSequence(o, tpl, isPvp: true);
                return;
            }

            // #23 银·以战养战：在清空货架前判定本次是否选中了 Hour 3 最右侧高难野怪槽
            _run.LastSelectedMonsterWasHighDifficulty = IsSelectedHour3RightmostMonster(selectedCard);
            // PvE 野怪战斗：保留所选怪物头像卡在 Socket_5 供战后 Loot 顶栏显示，其余候选遭遇卡全数销毁
            ActivateEncounterCard(encId, selectedCard, o.Events, emitPurchaseIfSelected: selectedCard != null);
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: true));
            RunRealCombatSequence(o, tpl, isPvp: false);
            return;
        }

        // 2. 官方瞬发直效/纯 XP 事件遭遇（无 SpawnContext 与 NextEncounterOnSelection，含 TTriggerOnCardSelected 或 ExperienceAwardUponSelection > 0）：
        //    如 Candy Stash（给巧克力）/ Cache of Riches（给 5 金币）/ Borrow / Look for Spare Change / Trophy Hunt / Invest in Yourself / Study / Snack Time 等。
        //    对齐官方客户端 BoardManager._currentEncounterIsInstant = (PreviousState is ChoiceState && (CurrentState is ChoiceState || LevelUpState))：
        //    绝不落地进空 ERunState.Encounter 房间，也不将奇遇卡移入顶栏肖像槽；
        //    若直效动作产出了发卡（CardSpawned，如巧克力），经 ExecutePostActionTransitionWithSplit 自动拆为两包：
        //      - 包 1（PreSplitGameSim）：仅落地 CardSpawned 与属性同步（仍处原 Choice，无 CardDealt / 无 StateTransitioned）；
        //      - 包 2（SecondaryGameSim）：CardPurchased + 清旧 Choice 货架 + 结算 XP + StateTransitioned(Choice/LevelUp) + 下一小时 CardDealt（无 CardSpawned），
        //    既 100% 还原官方丝滑瞬发体验，又彻底杜绝同包混发 CardSpawned + CardDealt 导致的 PlayRevealAnimations skipped。
        if (cardType == ECardType.EventEncounter)
        {
            bool hasSpawnCtx = (coreTpl?.SelectionContext?.SpawnContext ?? tpl?.SelectionContext?.SpawnContext) != null;
            bool hasNextEnc = (coreTpl?.NextEncounterOnSelection is { Count: > 0 })
                           || (tpl?.NextEncounterOnSelection is { Count: > 0 });
            bool hasDirectCardSelected = coreTpl?.Abilities.Values.Any(a =>
                a.Trigger != null &&
                string.Equals(a.Trigger.Type, "TTriggerOnCardSelected", StringComparison.OrdinalIgnoreCase)) == true;
            int directXp = Math.Max(0, coreTpl?.ExperienceAwardUponSelection ?? tpl?.ExperienceAwardUponSelection ?? 0);

            if (!hasSpawnCtx && !hasNextEnc && (hasDirectCardSelected || directXp > 0))
            {
                // 保持原 Choice 态 CurrentEncounterId = null，确保拆包时的包 1（PreSplitGameSim）状态纯粹不闪现顶栏奇遇肖像
                _run.CurrentEncounterId = null;
                RecalculateAurasAndSyncBoard(o.Events);
                ReconcileAndVerifyBoardInvariants("InstantEncounterPreTransition", o.DirtyCardIds, o.Events);

                ExecutePostActionTransitionWithSplit(o, next =>
                {
                    if (selectedCard != null)
                    {
                        _run.SelectionSet.Remove(selectedCard.InstanceId);
                        next.Events.Add(new GameSimEventCardPurchased(
                            selectedCard.InstanceId,
                            0u,
                            null,
                            null,
                            null));
                        if (_run.Cards.Remove(selectedCard.InstanceId))
                            next.Events.Add(new GameSimEventCardDisposed(selectedCard.InstanceId, ECardDisposalReason.Cleared));
                    }

                    _run.PendingEncounterExitXp = directXp;
                    FlushPendingEncounterExitXp(next.Events);
                    _run.CurrentEncounterCoreCard = null;
                    _run.CurrentEncounterId = null;
                    _run.ParentEncounterTemplateId = null;
                    next.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
                    ExitEncounterOrAdvance(next, nextOnExit: null, exitingRootId: encId, exitingStepId: encId);
                });
                return;
            }
        }

        // 若前置 OnEncounterSelected / OnCardSelected 已产出玩家新卡或技能（CardSpawned / PlayerSkillEquipped），
        // 在切入新遭遇并发出新货架 CardDealt 前先拆包隔离，杜绝同包混发 CardSpawned + CardDealt 触发客户端并发重入；
        // 拍 PreSplitGameSim 前暂复原旧 CurrentEncounterId（Choice/LevelUp 为 null），防止提前泄漏目标遭遇 ID。
        if (cardType != ECardType.PedestalEncounter &&
            o.Events.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped))
        {
            _run.CurrentEncounterId = _run.State is ERunState.Choice or ERunState.LevelUp ? null : prevEncounterId;
            try
            {
                SplitPendingSpawnedBeforeDeal(o.Events, o);
            }
            finally
            {
                _run.CurrentEncounterId = encId;
            }
        }

        // 服务端 #19：进入根级 EventEncounter / PedestalEncounter 时记录 ParentEncounterTemplateId；
        // 进入子级 EncounterStep 时保留既有的 ParentEncounterTemplateId，并将 Socket_5 头像卡持续锚定在父级遭遇模板，
        // 避免客户端 EncounterController/BoardManager 因找不到 EncounterStep 肖像而清屏。
        if (cardType is ECardType.EventEncounter or ECardType.PedestalEncounter)
        {
            _run.ParentEncounterTemplateId = encId;
        }
        string portraitAnchorId = ResolvePortraitAnchorEncounterId(encId);
        RunState.CardEntry? anchorSelectedCard =
            cardType == ECardType.EncounterStep && !string.IsNullOrEmpty(_run.ParentEncounterTemplateId)
                ? null
                : selectedCard;
        ActivateEncounterCard(portraitAnchorId, anchorSelectedCard, o.Events, emitPurchaseIfSelected: anchorSelectedCard != null);

        // 3. 升阶/附魔基座 → 进入 PedestalState（经验延迟到离场结算，且禁止进门同帧抢跳 LevelUp，修复 Bug #12/#16）
        if (cardType == ECardType.PedestalEncounter)
        {
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: true));
            _run.State = ERunState.Pedestal;
            _run.CurrentEncounterId = encId;
            _run.SelectionsMadeInCurrentContext = 0;
            _run.PendingEncounterExitXp = Math.Max(0, tpl?.ExperienceAwardUponSelection ?? 0);
            _run.CurrentEncounterCoreCard = CreateEncounterCoreCard(encId);
            _run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = true,
                RerollRules = null,
            };
            // P1-34：进入 Pedestal 时显式清空刷新状态，防止继承上一家商店的 RerollCost / RerollsRemaining
            _run.BaseRerollCost = null;
            _run.FreeFirstShopRerollPending = false;
            _run.RerollCost = 0;
            _run.RerollsRemaining = 0;
            RecalculateAurasAndSyncBoard(o.Events);
            ReconcileAndVerifyBoardInvariants("EnterPedestal", o.DirtyCardIds, o.Events);
            o.Events.Add(new GameSimEventStateTransitioned(ERunState.Pedestal, _run.CurrentEncounterId));
            TriggerOnEncounterEnteredAndDealt(encId, o.Events);
            return;
        }

        // 4. 商人 / 奇遇事件遭遇（及多步链式 EncounterStep）→ 进入 EncounterState 揭开迷雾并铺开真实选项
        var prevStateBeforeEncounterDeal = _run.State;
        var prevWireRerollBeforeEncounterDeal = _run.ResolveWireRerollFields();
        _run.SelectionsMadeInCurrentContext = 0;
        var shelfEvents = DealEncounterShelfPreservingActiveEncounter(
            encId,
            isReroll: false,
            playerState: BuildCorePlayerFromRun(),
            ownedMaxTiers: _run.GetOwnedMaxTiers());
        NormalizeChildStepTransitionEvents(shelfEvents, encId);
        o.Events.AddRange(shelfEvents);

        // P1-04 & D2-P1-04：若遭遇配置了 BoardOverride，持久化 CurrentBoardId 并与 StateTransitioned 同包发射 GameSimEventBoardOverridden；
        // 若进入非 BoardOverride 新遭遇且当前不在活跃替换集中，对称复位先前残余的自定义切板。
        string? encBoardOverride = coreTpl?.BoardOverride ?? tpl?.BoardOverride;
        string? encPresentation = coreTpl?.Presentation ?? tpl?.Presentation;
        if (!string.IsNullOrWhiteSpace(encBoardOverride))
        {
            _run.CurrentBoardId = encBoardOverride;
            o.Events.Add(new GameSimEventBoardOverridden(encBoardOverride, encPresentation));
        }
        else if (!string.IsNullOrWhiteSpace(_run.CurrentBoardId) && string.IsNullOrWhiteSpace(_run.ActiveReplacementSetId))
        {
            ResetBoardOverrideIfNeeded(o.Events);
        }

        _run.PendingEncounterExitXp = Math.Max(0, tpl?.ExperienceAwardUponSelection ?? 0);
        _run.CurrentEncounterCoreCard = CreateEncounterCoreCard(encId);
        TriggerOnEncounterEnteredAndDealt(encId, o.Events);

        // G-11b（WIRE_W3_REROLL_EVENT_FILL）：遭遇入场光环/事件触发后再次校验线缆刷新能力变化，
        // 若与进入前不同（含同态 Encounter->Encounter 失能或入场光环改价）且尚无匹配事件，在上游主动补发。
        EmitUpstreamRerollCostChangedIfNeeded(o.Events, prevStateBeforeEncounterDeal, prevWireRerollBeforeEncounterDeal);

        // 安全防卡死兜底：若奇遇未产出任何选项卡且未允许退出，确保 CanExit=true
        if (_run.State == ERunState.Encounter && _run.SelectionSet.Count == 0 && !_run.SelectionRules.CanExit)
        {
            var rules = RunState.CloneRules(_run.SelectionRules);
            rules.CanExit = true;
            _run.SelectionRules = rules;
        }
    }

    /// <summary>
    /// 消费并执行 ECardType.EncounterStep 分支选项卡：
    ///   · 校验前置条件与费用、执行 TTriggerOnCardSelected 全部动作（扣费/属性/发卡/升级/附魔/变形/局部重抽/刷新）
    ///   · 重算局外光环与全盘同步
    ///   · 处理 NextEncounterOnSelection 多步链式跳转（子奇遇、基座或奇遇内直接触发 CombatEncounter 野怪战斗）
    ///   · 处理升级压栈与小时推进
    /// </summary>
    private Outcome ExecuteEncounterStepSelection(RunState.CardEntry stepEntry)
    {
        if (_shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext))
            return NotAllowed("max selections reached in current context");

        int goldBeforeStep = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int hpMaxBeforeStep = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);
        var preStepPlacements = SnapshotPlayerItemPlacements();
        var preStepPlayer = BuildCorePlayerFromRun();
        var activeProtected = DetachActiveEncounterCardForShelfOp();
        EncounterStepResult stepResult;
        var preStepStateForReroll = _run.State;
        var preStepWireReroll = _run.ResolveWireRerollFields();
        try
        {
            stepResult = _stepEngine.ExecuteStep(stepEntry, (xp, srcId) =>
            {
                var evs = new List<IGameSimEvent>();
                GrantExperienceWithSourceToList(evs, xp, EExperienceType.Hour, srcId);
                return evs;
            });
        }
        finally
        {
            RestoreActiveEncounterCardAfterShelfOp(activeProtected);
        }

        if (!stepResult.Success)
            return NotAllowed(stepResult.ErrorMessage ?? "encounter step failed");

        ApplyExclusionSetActionsFromExecutedStep(stepEntry, preStepPlayer);
        NormalizeChildStepTransitionEvents(stepResult.Events, _run.CurrentEncounterId);

        if (!stepResult.IsReselectable)
            _run.SelectionsMadeInCurrentContext++;
        // G-11a（BUG-F2GJ）：奇遇领奖产卡落入仓库（Stash）或产出自定义 Mod 卡（触发 VisualBindingsRevision 递增），
        // 且伴随退出替换集切板/跳转时，尾部追加权威 GameStateSync 确保客户端立即可见无需退出重进。
        bool spawnedStashOrCustomWithTransition =
            stepResult.SpawnedCards.Any(c => c.Section == EInventorySection.Stash || !string.IsNullOrEmpty(c.CustomCardId)) &&
            (stepResult.ExitedReplacementSet || !string.IsNullOrEmpty(stepResult.NextEncounterId) || !string.IsNullOrWhiteSpace(_run.CurrentBoardId));
        var o = new Outcome
        {
            AppendStateSyncAtTail = stepResult.NeedsTailStateSync || spawnedStashOrCustomWithTransition,
        };
        o.Events.AddRange(stepResult.Events);
        if (stepResult.ModifiedCardIds.Count > 0)
        {
            var refreshTargets = new HashSet<IEffectTarget>();
            foreach (string modId in stepResult.ModifiedCardIds)
            {
                o.DirtyCardIds.Add(modId);
                if (_run.Cards.TryGetValue(modId, out var modEntry) && modEntry.Type == ECardType.Item)
                    refreshTargets.Add(new EffectTargetCard { Target = new BazaarGameShared.Domain.Core.InstanceId(modId) });
            }
            if (refreshTargets.Count > 0)
            {
                o.Events.Add(new GameSimEventEffectAuraExecuted
                {
                    ExecutionContextId = "step_sync_" + _run.Day + "_" + _run.Hour,
                    EffectId = "EncounterStepAttrSync",
                    AppliedTo = refreshTargets,
                });
            }
        }

        // 先对 EncounterStepEngine 的变形/发卡执行单真值网格校验并校准事件坐标，
        // 再统一派发本步骤内全部非融合升阶触发器（Bug D：如绝境守赢 Fate's Legacy / B1&B2 / 奇境批量升阶触发 Chum 产食人鱼），
        // 随后重算局外光环并交由后文拆包守卫安全隔离 CardSpawned 与 CardDealt。
        ReconcileAndVerifyBoardInvariants("EncounterStep", o.DirtyCardIds, o.Events, preStepPlacements);
        ReconcileTransformedEventPlacements(o.Events);
        if (stepResult.UpgradedCardIds.Count > 0)
        {
            DispatchNonFusionCardUpgrades(stepResult.UpgradedCardIds, o.Events, o.DirtyCardIds);
        }
        RecalculateAurasAndSyncBoard(o.Events);
        ReconcileAndVerifyBoardInvariants("EncounterStepPostAura", o.DirtyCardIds, o.Events);
        SyncShelfEntriesDiff(o.Events);

        // #105 & Bug 1：奇遇步骤扣费/步骤动作扣金/步骤加金/满槽自动折卖按结构化双向明细分流派发 TTriggerOnPlayerAttributeChanged("Gold")：
        // - OverflowPaidRefund（未买到卡退费）从 buyPrice 中抵减，不误计为真实 Gold Loss 或 Gold Gain；
        // - OverflowAutoSell（满槽自动折卖入账）作为独立 Gold Gain 派发，绝不抵消真实花出的 buyPrice（确保 Bootstraps 等触发器完整生效）；
        // - 经验升级回调内产生的金币变化已由嵌套 ApplyOutOfCombatBatch 独立派发，此处不拿总余额做净差避免双算。
        int effectiveStepGoldLoss = Math.Max(0, stepResult.GoldSpent - stepResult.OverflowPaidRefundGold)
                                  + Math.Max(0, stepResult.StepActionGoldLost);
        int effectiveStepGoldGain = Math.Max(0, stepResult.StepActionGoldGained)
                                  + Math.Max(0, stepResult.OverflowAutoSellGold);
        int goldAfterStep = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        if (effectiveStepGoldLoss > 0)
        {
            int prevForLoss = Math.Max(goldBeforeStep, effectiveStepGoldLoss);
            DispatchPlayerAttributeChanged("Gold", prevForLoss, prevForLoss - effectiveStepGoldLoss, o.Events);
        }
        if (effectiveStepGoldGain > 0)
        {
            int baseForGain = Math.Max(0, goldAfterStep - effectiveStepGoldGain);
            DispatchPlayerAttributeChanged("Gold", baseForGain, baseForGain + effectiveStepGoldGain, o.Events);
        }
        int hpMaxAfterStep = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);
        if (hpMaxAfterStep != hpMaxBeforeStep)
            DispatchPlayerAttributeChanged("HealthMax", hpMaxBeforeStep, hpMaxAfterStep, o.Events);

        if (stepResult.TransformedCards.Count > 0 || stepResult.SpawnedCards.Count > 0 || o.DirtyCardIds.Count > 0)
        {
            var firstTr = stepResult.TransformedCards.FirstOrDefault() ?? stepResult.SpawnedCards.FirstOrDefault();
            LogBoardAudit(
                stepResult.TransformedCards.Count > 0 ? "Transform" : "EncounterStep",
                firstTr?.InstanceId ?? stepEntry.InstanceId,
                (firstTr?.TemplateId ?? stepEntry.TemplateId).ToString(),
                "Board",
                firstTr != null ? $"{firstTr.Section}:{firstTr.Socket}" : "Synced");
        }

        // D2-P1-09：消费奇遇步骤内直接 +Level（走完整升级加血/开槽/PendingLevelUps/OnPlayerLeveledUp 闭环）
        if (stepResult.DirectLevelsGained > 0)
        {
            ApplyDirectLevelUps(stepResult.DirectLevelsGained, o.Events, o.DirtyCardIds);
        }

        // D2-P1-09：若步骤内扣声望跌至 <= 0，统一进入 Fates 濒死救援或判负终局闭环
        if (stepResult.PrestigeReachedZero && !_runEnded)
        {
            int curPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 0);
            if (curPrestige <= _mode.FatesSpawnAtOrBelowPrestige && TryTriggerFatesOrEndDefeatFromStep(o))
            {
                return o;
            }
        }

        // 1. 存在多步链式下一跳遭遇（子奇遇 / 基座 / 直接触发野怪战斗）
        if (!string.IsNullOrEmpty(stepResult.NextEncounterId))
        {
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            // P1-11：若本步赐技/生卡（CardSpawned）且下一跳会发卡（CardDealt），拆包隔离避免客户端并发重入
            ExecutePostActionTransitionWithSplit(o, next => TransitionToEncounterById(stepResult.NextEncounterId, next));
            return o;
        }

        // 2. 若当场发出了新的替代卡（DealCards / Reroll）则重置本轮计数并刷新上限，保持在当前遭遇内继续选择，同时确保顶栏父遭遇卡锚定存在
        if (stepResult.DealtNewCards)
        {
            EnsureActiveParentPortraitCardAnchored(o.Events);
            _run.SelectionsMadeInCurrentContext = 0;
            // D2-P1-03：刷新新上下文上限，彻底清除旧步残留的 _run.CurrentMaxSelections
            if (stepResult.MaxSelections.HasValue)
                _run.CurrentMaxSelections = stepResult.MaxSelections.Value;
            else if (_run.SelectionRules.SelectionIsFree && _run.SelectionRules.CanSelectMultiple && _run.SelectionSet.Count > 0)
                _run.CurrentMaxSelections = _run.SelectionSet.Count;
            else
                _run.CurrentMaxSelections = null;

            // Bug 5 / P1-11：当奇遇步骤同时执行“直接产卡/赐技（TActionGameSpawnCards -> CardSpawned/PlayerSkillEquipped）”与
            // “原遭遇替换发牌（TActionGameDealCards -> CardDealt）”（涵盖口香糖机全部 14 步与全库 21 张同模式步骤卡）时，
            // 严禁同包混发 CardSpawned 与 CardDealt（否则 Unity 客户端 BoardManager.SpawnCards 异步并发重入并触发揭示跳过/槽位错乱）。
            // 拆分为两帧独立 NetMessageGameSim：
            //   包 1（PreSplitGameSim）：旧货架 CardDisposed + 玩家新产卡 CardSpawned/PlayerSkillEquipped + 属性/棋盘同步（暂摘除新货架卡，不泄新货架）；
            //   包 2（SecondaryGameSimEvents）：恢复新货架完整 SelectionSet 顺序 + CardDealt + OnEncounterCardsDealt 触发。
            bool hasStepSpawn = o.Events.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);
            bool hasStepDeal = o.Events.Any(e => e is GameSimEventCardDealt);
            if (hasStepSpawn && hasStepDeal && o.PreSplitGameSim == null)
            {
                var dealtIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ev in o.Events)
                {
                    if (ev is GameSimEventCardDealt dl && !string.IsNullOrEmpty(dl.InstanceId))
                        dealtIds.Add(dl.InstanceId);
                }
                foreach (var dc in stepResult.DealtCards)
                {
                    if (!string.IsNullOrEmpty(dc.InstanceId))
                        dealtIds.Add(dc.InstanceId);
                }

                var preDisposeEvents = new List<IGameSimEvent>(4);
                var preOtherEvents = new List<IGameSimEvent>(o.Events.Count);
                var dealEvents = new List<IGameSimEvent>(dealtIds.Count + 4);
                foreach (var ev in o.Events)
                {
                    if (ev is GameSimEventCardDealt || ev is GameSimEventBoardOverridden)
                        dealEvents.Add(ev);
                    else if (ev is GameSimEventCardDisposed)
                        preDisposeEvents.Add(ev);
                    else
                        preOtherEvents.Add(ev);
                }

                // BUG-N01：在包 1（PreSplitGameSim）内保证旧货架 CardDisposed 严格排在 CardSpawned/PlayerSkillEquipped 之前
                // （覆盖 Chef Brolin / Gumball Machine 等 Ab[0] SpawnCards + Ab[1] DealCards(Replace) 同构步骤），零竞态！
                var preEvents = new List<IGameSimEvent>(preDisposeEvents.Count + preOtherEvents.Count);
                preEvents.AddRange(preDisposeEvents);
                preEvents.AddRange(preOtherEvents);

                var savedSelectionSet = new List<string>(_run.SelectionSet);
                var detachedDealtEntries = new List<(string Id, RunState.CardEntry Entry)>(dealtIds.Count);
                try
                {
                    _run.SelectionSet.RemoveAll(id => dealtIds.Contains(id));
                    foreach (string dId in dealtIds)
                    {
                        if (_run.Cards.Remove(dId, out var entry))
                            detachedDealtEntries.Add((dId, entry));
                    }

                    var preExtraCards = o.ExtraSimCards.Count > 0 ? o.ExtraSimCards : null;
                    o.PreSplitGameSim = _run.BuildFullGameSim(preEvents, preExtraCards);
                    o.ExtraSimCards.Clear();
                }
                finally
                {
                    foreach (var (dId, entry) in detachedDealtEntries)
                        _run.Cards[dId] = entry;
                    _run.SelectionSet.Clear();
                    _run.SelectionSet.AddRange(savedSelectionSet);
                }

                TriggerOnEncounterCardsDealtOnly(_run.CurrentEncounterId, dealEvents);
                EmitUpstreamRerollCostChangedIfNeeded(dealEvents, preStepStateForReroll, preStepWireReroll);
                // BUG-N01：禁止将 o.SecondaryGameSimEvents 指向 o.Events 造成列表共享别名双计，改为独立新列表且清空 o.Events
                o.Events.Clear();
                o.SecondaryGameSimEvents = new List<IGameSimEvent>(dealEvents);
                return o;
            }

            TriggerOnEncounterCardsDealtOnly(_run.CurrentEncounterId, o.Events);
            EmitUpstreamRerollCostChangedIfNeeded(o.Events, preStepStateForReroll, preStepWireReroll);
            return o;
        }

        // D2-P1-03：先消耗非重选步骤卡，再依据剩余 SelectionSet.Count 判定是否留场——杜绝最后一张卡删完后停在空货架死锁
        if (!stepResult.IsReselectable && _run.SelectionSet.Contains(stepEntry.InstanceId))
        {
            _run.SelectionSet.Remove(stepEntry.InstanceId);
            _run.Cards.Remove(stepEntry.InstanceId);
            o.Events.Add(new GameSimEventCardDisposed(stepEntry.InstanceId, ECardDisposalReason.Cleared));
        }

        bool reachedMax = !stepResult.IsReselectable && _shop.HasReachedMaxSelections(_run.SelectionsMadeInCurrentContext);
        if (!stepResult.ExitedEncounter && !reachedMax && _run.SelectionSet.Count > 0 &&
            (stepResult.IsReselectable || _run.SelectionRules.CanSelectMultiple))
        {
            EnsureActiveParentPortraitCardAnchored(o.Events);
            return o;
        }

        // 3. 当前奇遇步骤完成并退出（含达到 MaxSelections 上限自动清架退出）
        if (!StartSelectionDone)
        {
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            StartSelectionDone = true;
            if (_run.PendingLevelUp)
            {
                ExecutePostActionTransitionWithSplit(o, next => PushChoiceAndEnterLevelUp(next.Events));
                return o;
            }
            _run.SelectionsMadeInCurrentContext = 0;
            ExecutePostActionTransitionWithSplit(o, next => next.Events.AddRange(DealHourEncountersAndClearActive()));
            return o;
        }

        if (_run.State is ERunState.LevelUp or ERunState.Loot)
        {
            if (_run.State == ERunState.Loot)
            {
                ApplyWillAutoSellOnExitIfNeeded(o.Events);
                ClearPendingExpeditionAfterLootIfNeeded(o.Events);
            }
            else
                FlushPendingEncounterExitXp(o.Events);
            // D2-P1-04：离开带 BoardOverride 遭遇且不在活跃替换集中时对称复位切板
            if (stepResult.ExitedReplacementSet || string.IsNullOrWhiteSpace(_run.ActiveReplacementSetId))
                ResetBoardOverrideIfNeeded(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            // P1-11（BUG-V1B-02）：升级步骤赐技（如 Inspired by Karnok）产生 CardSpawned(Skill) + PlayerSkillEquipped，
            // 严禁与后续 Choice CardDealt 同包混发，统一拆为两条独立 NetMessageGameSim 杜绝技能栏 7 分身爆炸
            ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
            return o;
        }

        string? exitingStepId = _run.CurrentEncounterId;
        string? exitingRootId = _run.ParentEncounterTemplateId ?? exitingStepId;
        bool isExitingFates = IsFatesEncounter(exitingRootId) || IsFatesEncounter(exitingStepId);
        TriggerOnEncounterExited(_run.CurrentEncounterId, o.Events);
        ApplyWillAutoSellOnExitIfNeeded(o.Events);
        FlushPendingEncounterExitXp(o.Events);
        if (stepResult.ExitedReplacementSet || string.IsNullOrWhiteSpace(_run.ActiveReplacementSetId))
            ResetBoardOverrideIfNeeded(o.Events);
        _run.CurrentEncounterCoreCard = null;
        o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));

        // P1-12（RC-HOUR6-FATES-LEVELUP-CLOCK-LOCK）：Fates 在 Hour >= HoursInADay（Hour == 6）结算获得 XP 触发升级时，
        // 严禁在 Hour == 6 当场消费 PendingLevelUp 进入 LevelUp，改为先完成跨天（Day+1, Hour=1）再于新日首态安全消费！
        if (isExitingFates && _run.Hour >= (uint)_mode.HoursInADay && _run.SuspendedStates.Count == 0)
        {
            ExecutePostActionTransitionWithSplit(o, next => AdvanceHourOrDayCore(next.Events, justCompletedPvp: true, splitTarget: next));
            return o;
        }

        // #31 P0 修复：终端子步退场推进小时以根遭遇 ShouldProgressHourOnExit 为唯一权威真源，
        // 堵住 DB 中 11 个常规 1 小时遭遇（Tiny Furry Monster->Pet It / Aurora Dome->Expand / Form·Ledger->Exploit / 6×Hasten / Economic Seminar->Renovate）
        // 因终端子步标 ShouldProgressHour=False 变成 0 耗时白嫖的漏洞，同时 100% 保住 Thieves Guild / Bjorn / Underground Resistance 真正 0 耗时。
        if (ShouldProgressHourOnExit(exitingRootId, exitingStepId))
        {
            if (_run.SuspendedStates.Count > 0 || _run.PendingLevelUp)
            {
                ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
            }
            else
            {
                // 若即将进入下一小时且经验已满足升级：AdvanceHour 内部会在新小时扣收入/经验后压栈 Choice 并切入 LevelUp
                ExecutePostActionTransitionWithSplit(o, AdvanceHour);
            }
            return o;
        }

        // ShouldProgressHour == false（如 Thieves Guild / 免费瞬时事件且无下一跳）→ 不消耗小时数，原地重开当前小时 Choice
        ExecutePostActionTransitionWithSplit(o, next => HandleNoHourProgressEncounterExit(next, exitingRootId, exitingStepId));
        return o;
    }

    private bool IsFatesEncounter(string? encId)
    {
        if (string.IsNullOrWhiteSpace(encId)) return false;
        string fatesTemplateId = !string.IsNullOrWhiteSpace(_mode.FatesTemplateId)
            ? _mode.FatesTemplateId
            : "aef5e7d8-ea0b-4e7e-8f3d-6e7ba492fa10";
        return string.Equals(encId, fatesTemplateId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(encId, "aef5e7d8-ea0b-4e7e-8f3d-6e7ba492fa10", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// P1-11 &amp; P1-12：拆包隔离守卫。
    /// 当命令前半段已发射 CardSpawned（如升级/奇遇赐技、离场赐技）或 PlayerSkillEquipped，
    /// 且后半段状态推进将下发 CardDealt（含 Choice 遭遇发牌或跨小时 RunHourChanged + CardDealt）时，
    /// 复用 PreSplitGameSim + SecondaryGameSimEvents 拆分为两条独立 NetMessageGameSim：
    /// 1) 阻断 BoardManager.SpawnCards 在 OnCardSpawned 与 OnCardDealt 同帧并发重入导致的技能栏克隆爆炸（P1-11）；
    /// 2) 阻断 LevelUp 选技（PlayerSkillEquipped）与跨小时（RunHourChanged->6）+ CardDealt 混包引发的 10.1s 时钟锁死（P1-12）。
    /// </summary>
    private void AppendPreSplitSnapshot(Outcome target, List<IGameSimEvent> events, List<RunState.CardEntry>? extraCards = null)
    {
        var snap = _run.BuildFullGameSim(events, extraCards);
        if (target.PreSplitGameSim == null)
        {
            target.PreSplitGameSim = snap;
        }
        else
        {
            target.AdditionalPreSplitGameSims ??= new List<GameSim>();
            target.AdditionalPreSplitGameSims.Add(snap);
        }
    }

    private void SplitPendingSpawnedBeforeDeal(List<IGameSimEvent> events, Outcome? splitTarget)
    {
        if (splitTarget == null || events.Count == 0)
            return;
        if (!events.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped))
            return;

        // B36：若前置事件流已含 GameSimEventBoardOverridden（例如退出神庙/探险后立即跨小时产卡或触发升级），
        // 拆包时绝不能把它滞留在无 StateTransitioned 的首包内（客户端 GameSimHandler.cs:388 会静默丢弃），
        // 先暂存移出再放回尾包 events，与后续 StateTransitioned 同包送达客户端。
        List<GameSimEventBoardOverridden>? deferredBoardOverrides = null;
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i] is GameSimEventBoardOverridden bo)
            {
                deferredBoardOverrides ??= new List<GameSimEventBoardOverridden>();
                deferredBoardOverrides.Add(bo);
                events.RemoveAt(i);
            }
        }
        deferredBoardOverrides?.Reverse();

        AppendPreSplitSnapshot(splitTarget, events);
        events.Clear();
        if (deferredBoardOverrides is { Count: > 0 })
            events.Add(deferredBoardOverrides[^1]);
        if (ReferenceEquals(events, splitTarget.Events))
            splitTarget.SecondaryGameSimEvents = events;
    }

    private void ExecutePostActionTransitionWithSplit(Outcome o, Action<Outcome> transitionAction)
    {
        bool hasPreCardSpawned = o.Events.Any(e => e is GameSimEventCardSpawned);
        bool hasPreSkillEquipped = o.Events.Any(e => e is GameSimEventPlayerSkillEquipped);
        if ((!hasPreCardSpawned && !hasPreSkillEquipped) || o.PreSplitGameSim != null)
        {
            transitionAction(o);
            return;
        }

        // 若前置事件流已含 GameSimEventBoardOverridden（例如 You Awaken Later / 远征退场复位棋盘），
        // 拆包时绝不能把它孤立留在无 StateTransitioned 的首包内（客户端 GameSimHandler.cs:388 会静默丢弃），
        // 先暂存移出：拆包时前置合入携带 StateTransitioned 的尾包，不拆包或进战斗时原样恢复。
        List<GameSimEventBoardOverridden>? deferredBoardOverrides = null;
        for (int i = o.Events.Count - 1; i >= 0; i--)
        {
            if (o.Events[i] is GameSimEventBoardOverridden bo)
            {
                deferredBoardOverrides ??= new List<GameSimEventBoardOverridden>();
                deferredBoardOverrides.Add(bo);
                o.Events.RemoveAt(i);
            }
        }
        deferredBoardOverrides?.Reverse();

        var preExtraCards = o.ExtraSimCards.Count > 0 ? o.ExtraSimCards : null;
        // P0-3：先以延迟追踪模式构建 PreSplitGameSim，若走战斗分支或不拆包则绝不污染线缆差分状态与瞬态卡队列
        var (preSplitSnapshot, commitPreSplitTracking) = _run.BuildFullGameSimDeferredTracking(o.Events, preExtraCards);

        var nextOutcome = new Outcome();
        transitionAction(nextOutcome);

        // 若后半段直接进入真实三段式战斗（CombatSpawnSim/Combat/CombatDespawnSim），保留完整战斗序列不拆散，
        // 并将前置事件（如嵌套步骤产卡/赐技/扣费/切板复位）前置合并进 CombatSpawnSim.Events，防止被 GameServerEndpoints 丢弃
        if (nextOutcome.CombatSpawnSim != null || nextOutcome.Combat != null || nextOutcome.CombatDespawnSim != null)
        {
            if (deferredBoardOverrides != null)
                o.Events.AddRange(deferredBoardOverrides);
            if (nextOutcome.CombatSpawnSim != null && o.Events.Count > 0)
            {
                for (int i = 0; i < o.Events.Count; i++)
                    nextOutcome.CombatSpawnSim.Events.Insert(i, o.Events[i]);
            }
            o.Events.AddRange(nextOutcome.Events);
            o.CombatSpawnSim = nextOutcome.CombatSpawnSim;
            o.Combat = nextOutcome.Combat;
            o.CombatDespawnSim = nextOutcome.CombatDespawnSim;
            foreach (string id in nextOutcome.DirtyCardIds) o.DirtyCardIds.Add(id);
            if (nextOutcome.ExtraSimCards.Count > 0) o.ExtraSimCards.AddRange(nextOutcome.ExtraSimCards);
            o.ForceStateSync |= nextOutcome.ForceStateSync;
            o.AppendStateSyncAtTail |= nextOutcome.AppendStateSyncAtTail;
            return;
        }

        var tailEvents = nextOutcome.SecondaryGameSimEvents ?? nextOutcome.Events;
        bool nextHasNestedSplit = nextOutcome.PreSplitGameSim != null;
        bool nextHasCardDealt = tailEvents.Any(e => e is GameSimEventCardDealt)
                             || nextOutcome.Events.Any(e => e is GameSimEventCardDealt);

        bool shouldSplit = nextHasNestedSplit || (tailEvents.Count > 0 && (
            // P1-11：凡前置含 CardSpawned 且后段含 CardDealt 一律拆包，彻底禁止同包混发
            (hasPreCardSpawned && nextHasCardDealt)
            // P1-12 & 微缩世界蕉霸修复：凡前置含 PlayerSkillEquipped 且后段含 CardDealt（含 Loot->LevelUp、Encounter->LevelUp、
            // LevelUp->LevelUp、Choice 发牌及多选战利品续页）一律拆包，阻断 OnCardPurchased(Skill) 与 SpawnCards 并发锁死
            || (hasPreSkillEquipped && nextHasCardDealt)));

        if (shouldSplit)
        {
            // 若内部未发生嵌套二次拆包（否则内部嵌套快照已将 wire tracking 推进至更新帧），此刻提交第一帧追踪状态
            if (!nextHasNestedSplit)
                commitPreSplitTracking();
            o.PreSplitGameSim = preSplitSnapshot;
            if (nextOutcome.PreSplitGameSim != null)
            {
                o.AdditionalPreSplitGameSims ??= new List<GameSim>();
                o.AdditionalPreSplitGameSims.Add(nextOutcome.PreSplitGameSim);
            }
            if (nextOutcome.AdditionalPreSplitGameSims is { Count: > 0 })
            {
                o.AdditionalPreSplitGameSims ??= new List<GameSim>();
                o.AdditionalPreSplitGameSims.AddRange(nextOutcome.AdditionalPreSplitGameSims);
            }
            if (deferredBoardOverrides != null && deferredBoardOverrides.Count > 0)
            {
                // 若尾包自身未产生更新的 BoardOverridden，则将最终待复位切板事件合入尾包，确保与 StateTransitioned 同包送达客户端
                if (!tailEvents.Any(e => e is GameSimEventBoardOverridden))
                    tailEvents.Insert(0, deferredBoardOverrides[^1]);
            }
            o.SecondaryGameSimEvents = tailEvents;
            foreach (string id in nextOutcome.DirtyCardIds) o.DirtyCardIds.Add(id);
            if (nextOutcome.ExtraSimCards.Count > 0) o.ExtraSimCards.AddRange(nextOutcome.ExtraSimCards);
            o.ForceStateSync |= nextOutcome.ForceStateSync;
            o.AppendStateSyncAtTail |= nextOutcome.AppendStateSyncAtTail;
            // G-11a（BUG-F2GJ）：拆包同时包含 CardSpawned（尤其是落入 Stash 或自定义卡）与 BoardOverridden 切板/CardDealt 时，
            // 客户端 async void OnCardSpawned 可能与次包 TransitionToBoard 竞态丢建控制器，追加尾同步强对齐仓库实体与视觉映射。
            bool splitHasStashOrBoardOverrideSpawn = hasPreCardSpawned && (
                (deferredBoardOverrides is { Count: > 0 })
                || tailEvents.Any(e => e is GameSimEventBoardOverridden)
                || preSplitSnapshot.Events.OfType<GameSimEventCardSpawned>().Any(sp =>
                    sp.Section == EInventorySection.Stash
                    || (_run.Cards.TryGetValue(sp.InstanceId, out var ce) && !string.IsNullOrEmpty(ce.CustomCardId))));
            if (splitHasStashOrBoardOverrideSpawn)
            {
                o.AppendStateSyncAtTail = true;
            }
        }
        else
        {
            if (deferredBoardOverrides != null)
                o.Events.AddRange(deferredBoardOverrides);
            o.Events.AddRange(nextOutcome.Events);
            foreach (string id in nextOutcome.DirtyCardIds) o.DirtyCardIds.Add(id);
            if (nextOutcome.ExtraSimCards.Count > 0) o.ExtraSimCards.AddRange(nextOutcome.ExtraSimCards);
            o.ForceStateSync |= nextOutcome.ForceStateSync;
            o.AppendStateSyncAtTail |= nextOutcome.AppendStateSyncAtTail;
        }
    }

    // ── 刷新 / 离开状态 ─────────────────────────────────────────────────────

    private Outcome OnReroll()
    {
        if (_runEnded)
            return NotAllowed($"对局已结束（{_run.State}），无法刷新");

        // 问题 6 修复：仅当野怪战利品实际存在多页（非空分页 > 1）时放行翻页，杜绝单页进入分页分支
        if (_run.State == ERunState.Loot &&
            (_shop.MonsterLootPages.Count(p => p.Count > 0) > 1 || _run.MonsterLootPages.Count(p => p.Count > 0) > 1))
        {
            if (!TryCycleMonsterLootPagePreservingActiveEncounter(out var pageEvents))
                return NotAllowed("当前野怪战利品没有更多可翻页的选项");

            var lootOutcome = new Outcome();
            lootOutcome.Events.AddRange(pageEvents);
            TriggerOnEncounterCardsDealtOnly(_run.CurrentEncounterId, lootOutcome.Events);
            return lootOutcome;
        }

        if (_run.State != ERunState.Encounter)
            return NotAllowed($"当前状态（{_run.State}）不支持刷新商店");

        // 海克斯模式三选一免费刷新通道（绝不被 !StartSelectionDone 或血色黑市误拦）
        if (_run.IsInHextechSelection)
        {
            bool isSandboxFreeHex = _run.IsSandboxRun && _run.CustomRules.SandboxFreeInfiniteReroll;
            if (!isSandboxFreeHex && _run.HextechRerollsLeft <= 0)
                return NotAllowed("本阶段海克斯免费刷新次数已用尽");

            if (!isSandboxFreeHex)
                _run.HextechRerollsLeft--;
            _run.HextechRerollCountInStage++;
            int activeStage = Math.Max(1, _run.PendingHextechStage);

            var hexOutcome = new Outcome();
            // P1：海克斯免费刷新同普通商店一样保护顶栏 ActiveEncounterCard 不被 ClearShelf() 误删发出 CardDisposed，
            // 避免刷新后顶栏遭遇头像框变空拱门（且 GameStateSync 无法在 Data.Entities 找回）。
            var activeEnc = DetachActiveEncounterCardForShelfOp();
            try
            {
                hexOutcome.Events.AddRange(_shop.DealHextechAugmentOffer(activeStage, isReroll: true));
            }
            finally
            {
                RestoreActiveEncounterCardAfterShelfOp(activeEnc);
            }
            if (activeEnc == null && !string.IsNullOrEmpty(_run.CurrentEncounterId))
            {
                ActivateEncounterCard(_run.CurrentEncounterId, selectedCard: null, hexOutcome.Events, emitPurchaseIfSelected: false);
            }
            _run.SetRerollCost(0, hexOutcome.Events, forceEmit: true);
            return hexOutcome;
        }

        if (!StartSelectionDone)
            return NotAllowed("开局选择阶段不允许刷新");

        string encId = _run.CurrentEncounterId ?? "";
        if (string.IsNullOrEmpty(encId))
            return NotAllowed("当前没有可刷新的活跃遭遇");

        var coreTpl = _repo.GetCard(encId);
        var poolTpl = _pool.Get(encId);
        string encName = poolTpl?.InternalName ?? coreTpl?.InternalName ?? "";
        bool isMerchant = CardArchetypeIndex.IsMerchantEncounterTemplate(encId, encName, poolTpl, coreTpl);
        bool hasRerollRules = _run.SelectionRules.RerollRules != null;
        bool hasShopGoods = _run.SelectionSet.Any(id =>
            _run.Cards.TryGetValue(id, out var ce) && ce.Type is ECardType.Item or ECardType.Skill);

        if (!hasRerollRules && !isMerchant)
            return NotAllowed("当前遭遇不支持刷新");
        if (!hasRerollRules && !hasShopGoods)
            return NotAllowed("当前商店没有可刷新的商品");

        bool isSandboxFreeReroll = _run.IsSandboxRun && _run.CustomRules.SandboxFreeInfiniteReroll;
        // 特殊模式 #7 & V4 奇境商店免刷：免费刷新优先于血色黑市扣血逻辑，绝不扣生命上限
        bool isWonderlandFreeReroll = !isSandboxFreeReroll && _run.PendingShopFreeRerollsRemaining > 0;
        bool isFreeFirstReroll = !isSandboxFreeReroll && !isWonderlandFreeReroll && _run.FreeFirstShopRerollPending;
        bool isBloodMarket = !isSandboxFreeReroll && !isWonderlandFreeReroll && !isFreeFirstReroll && _run.CustomRules.HasMutator(MutatorCatalog.BloodMarket);

        if (!isSandboxFreeReroll && _run.RerollsRemaining == 0)
            return NotAllowed("本商店剩余刷新次数已用尽");

        // P1-18：扣费前按最新 RerollCostModifier（含光环与限时层，下限 0）刷新当前有效重随费用
        _shop.RefreshEffectiveRerollCost();
        int cost = (isSandboxFreeReroll || isWonderlandFreeReroll || isFreeFirstReroll || isBloodMarket) ? 0 : (int)_run.RerollCost;
        int gold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        if (gold < cost) return NotAllowed($"金币不足以刷新商店：需要 {cost}，当前仅有 {gold}");

        var o = new Outcome();
        if (isWonderlandFreeReroll || isFreeFirstReroll)
        {
            // 免费刷新既不扣金也不触发血色黑市扣血
        }
        else if (isBloodMarket)
        {
            int curMaxHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth);
            int hpCost = Math.Max(50, (int)Math.Round(curMaxHp * 0.05));
            if (curMaxHp <= 50 || curMaxHp - hpCost < 50)
                return NotAllowed($"血色黑市：生命上限过低（当前 {curMaxHp}），无法继续献祭刷新");
            MutatePlayerHealthMax(-hpCost, o.Events, clampHealth: true);
        }
        else if (cost > 0)
        {
            MutatePlayerGold(-cost, o.Events, trackCustom3OnGain: false);
            if (cost > 0)
                ApplyLavishSpenderOnShopSpend(cost, o.Events, o.DirtyCardIds);
        }

        if (isSandboxFreeReroll)
        {
            _run.BaseRerollCost = 0;
            _run.FreeFirstShopRerollPending = false;
            _run.SetRerollCost(0);
        }
        else if (isWonderlandFreeReroll)
        {
            _run.PendingShopFreeRerollsRemaining = Math.Max(0, _run.PendingShopFreeRerollsRemaining - 1);
            uint restoredBase = _run.BaseRerollCost ?? 2u;
            _run.SetRerollCost(_shop.ComputeEffectiveRerollCost(restoredBase));
            if (_run.RerollsRemaining > 0) _run.RerollsRemaining--;
        }
        else if (isFreeFirstReroll)
        {
            // P1-7 & 特殊模式 #7：仅消费本次首次免费刷新；若同时开启血色黑市则后续保持 0 金（转扣生命上限），否则保留原商店 BaseRerollCost 不清零也不递增
            _run.FreeFirstShopRerollPending = false;
            if (_run.CustomRules.HasMutator(MutatorCatalog.BloodMarket))
            {
                _run.BaseRerollCost = 0;
                _run.SetRerollCost(0);
            }
            else
            {
                uint restoredBase = _run.BaseRerollCost ?? 2u;
                _run.SetRerollCost(_shop.ComputeEffectiveRerollCost(restoredBase));
            }
            if (_run.RerollsRemaining > 0) _run.RerollsRemaining--;
        }
        else if (isBloodMarket)
        {
            _run.BaseRerollCost = 0;
            _run.FreeFirstShopRerollPending = false;
            _run.SetRerollCost(0);
            if (_run.RerollsRemaining > 0) _run.RerollsRemaining--;
        }
        else
        {
            int costIncrease = _run.SelectionRules.RerollRules?.CostIncrease ?? 1;
            bool hasShopHalfOff = _run.CustomRules.HasMutator(MutatorCatalog.ShopHalfOff);
            // B005 修复：全库 107 个官方商人 RerollRules.CostIncrease 均为 0；严禁对 0 涨价应用 Math.Max(1, ...) 导致开启「商店全折」反而越刷越贵！
            if (costIncrease > 0 && hasShopHalfOff)
                costIncrease = Math.Max(1, (int)Math.Floor(costIncrease * 0.5));
            uint currentBase = _run.BaseRerollCost ?? _run.RerollCost;
            uint nextBase;
            if ((_run.CustomRules.IsEndlessEnabled || _run.CustomRules.SpecialModeId == ESpecialModeId.BossRush) &&
                _run.Day >= 11 &&
                _shop.IsCurrentEncounterSkillMerchant())
            {
                ShopEngine.TryComputeNextEndlessSkillRerollCost((int)_run.Day, currentBase, hasShopHalfOff, out nextBase);
            }
            else
            {
                nextBase = (uint)Math.Max(0, (int)currentBase + costIncrease);
                if (_run.SelectionRules.RerollRules?.CostMax is int costMax && costMax > 0)
                {
                    int effectiveCostMax = hasShopHalfOff ? Math.Max(1, (int)Math.Round(costMax * 0.5)) : costMax;
                    nextBase = Math.Min(nextBase, (uint)effectiveCostMax);
                }
            }
            _run.BaseRerollCost = nextBase;
            _run.SetRerollCost(_shop.ComputeEffectiveRerollCost(nextBase));
            if (_run.RerollsRemaining > 0) _run.RerollsRemaining--;
        }

        _run.DailyRerollSequence++;

        // Bug H（航空站 Aerodrome 等非商品遭遇刷新防残卡）：
        // 常规商店靠客户端 BoardStatePresentation 可视脚本在 OnCardDisposed 回收 Item/Skill；
        // 但航空站等刷新 EventEncounter/EncounterStep 的遭遇没有商人呈现脚本，且原版 ProcessPendingRemovalBeforeChoiceLayout 仅在 ChoiceState 生效、
        // CleanupVisibleCardsMissingFromEntities 又要求本帧含 StateTransitioned 才冲刷 CardsPendingRemoval。
        // 因此对含非商品（非 Item/Skill）候选卡的刷新统一拆成两帧独立 NetMessageGameSim：
        //   Frame 1 (PreSplitGameSim)：旧卡 CardDisposed + StateTransitioned(Encounter, encId)（不含新卡）→ 触发客户端同步清掉旧卡控制器；
        //   Frame 2 (SecondaryGameSimEvents)：新卡 CardDealt + RerollCostChanged → 零残留居中落位，且不附带破坏性 GameStateSync。
        bool hadNonGoodsShelfCard = _run.SelectionSet.Any(id =>
            !string.Equals(id, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal)
            && _run.Cards.TryGetValue(id, out var ce)
            && ce.Type is not (ECardType.Item or ECardType.Skill));

        var shelfEvents = DealEncounterShelfPreservingActiveEncounter(
            encId,
            isReroll: true,
            playerState: BuildCorePlayerFromRun(),
            ownedMaxTiers: _run.GetOwnedMaxTiers());
        NormalizeChildStepTransitionEvents(shelfEvents, encId);

        bool dealtNonGoodsShelfCard = _run.SelectionSet.Any(id =>
            !string.Equals(id, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal)
            && _run.Cards.TryGetValue(id, out var ce)
            && ce.Type is not (ECardType.Item or ECardType.Skill));

        if (hadNonGoodsShelfCard || dealtNonGoodsShelfCard)
        {
            var dealtIds = new HashSet<string>(StringComparer.Ordinal);
            var preEvents = new List<IGameSimEvent>(o.Events.Count + shelfEvents.Count + 1);
            var dealEvents = new List<IGameSimEvent>(shelfEvents.Count + 2);
            preEvents.AddRange(o.Events);
            foreach (var ev in shelfEvents)
            {
                if (ev is GameSimEventCardDealt dl)
                {
                    if (!string.IsNullOrEmpty(dl.InstanceId))
                        dealtIds.Add(dl.InstanceId);
                    dealEvents.Add(ev);
                }
                else
                {
                    preEvents.Add(ev);
                }
            }

            string effectiveClientEncId = ResolveClientTransitionEncounterId(encId) ?? encId;
            if (!preEvents.Any(e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Encounter))
            {
                preEvents.Add(new GameSimEventStateTransitioned(ERunState.Encounter, effectiveClientEncId));
            }

            var savedSelectionSet = new List<string>(_run.SelectionSet);
            var detachedDealtEntries = new List<(string Id, RunState.CardEntry Entry)>(dealtIds.Count);
            try
            {
                _run.SelectionSet.RemoveAll(id => dealtIds.Contains(id));
                foreach (string dId in dealtIds)
                {
                    if (_run.Cards.Remove(dId, out var entry))
                        detachedDealtEntries.Add((dId, entry));
                }

                o.PreSplitGameSim = _run.BuildFullGameSim(preEvents);
            }
            finally
            {
                foreach (var (dId, entry) in detachedDealtEntries)
                    _run.Cards[dId] = entry;
                _run.SelectionSet.Clear();
                _run.SelectionSet.AddRange(savedSelectionSet);
            }

            _run.SetRerollCost(_run.RerollCost, dealEvents, forceEmit: true);
            TriggerOnEncounterCardsDealtOnly(encId, dealEvents);
            o.Events.Clear();
            o.SecondaryGameSimEvents = dealEvents;
            return o;
        }

        o.Events.AddRange(shelfEvents);
        // P2-14：OnReroll 统一走 SetRerollCost(forceEmit: true) 保证刷新后必带 RerollCostChanged 动画反馈
        _run.SetRerollCost(_run.RerollCost, o.Events, forceEmit: true);

        TriggerOnEncounterCardsDealtOnly(encId, o.Events);
        return o;
    }

    private Outcome OnExitState()
    {
        var o = new Outcome();

        // P2-35：终局态已由 Handle() L578 统一前置拦截，此处不再保留不可达死代码

        if (!StartSelectionDone)
        {
            if (!_run.SelectionRules.CanExit && _run.SelectionSet.Count > 0)
                return NotAllowed("开局选择阶段必须先做出选择，无法直接退出");

            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            StartSelectionDone = true;
            if (_run.PendingLevelUp)
            {
                PushChoiceAndEnterLevelUp(o.Events);
                return o;
            }
            _run.SelectionsMadeInCurrentContext = 0;
            o.Events.AddRange(DealHourEncountersAndClearActive());
            return o;
        }

        // V7-1.6：允许空 Choice（SelectionSet.Count == 0）安全退出推进；仍有可选项时禁止跳过 Choice
        if (_run.State == ERunState.Choice)
        {
            if (_run.SelectionSet.Count > 0)
                return NotAllowed("必须先选择一个遭遇，无法直接跳过当前时段");

            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            if (_run.PendingLevelUp || _run.SuspendedStates.Count > 0)
            {
                AdvanceAfterSubState(o);
            }
            else
            {
                AdvanceHour(o);
            }
            return o;
        }

        if (_run.State is ERunState.Combat or ERunState.PVPCombat)
            return NotAllowed("战斗进行中无法退出当前状态");

        if (_run.State is ERunState.Loot or ERunState.LevelUp)
        {
            if (!_run.SelectionRules.CanExit && _run.SelectionSet.Count > 0)
                return NotAllowed($"当前阶段（{_run.State}）必须先完成选择后方可退出");

            if (_run.State == ERunState.Loot)
            {
                ApplyWillAutoSellOnExitIfNeeded(o.Events);
                ClearPendingExpeditionAfterLootIfNeeded(o.Events);
            }
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            ExecutePostActionTransitionWithSplit(o, AdvanceAfterSubState);
            return o;
        }

        if (_run.State is ERunState.Encounter or ERunState.Pedestal)
        {
            if (!_run.SelectionRules.CanExit && _run.SelectionSet.Count > 0)
                return NotAllowed($"当前遭遇（{_run.State}）不允许直接退出");
        }

        // Encounter / Pedestal 退出 → 派发 TTriggerOnEncounterExited + WillAutoSellOnExit + 结算延迟经验，检查 NextEncounterOnExit
        string? exitingEncId = _run.CurrentEncounterId;
        string? exitingRootId = _run.ParentEncounterTemplateId ?? exitingEncId;
        Guid? nextOnExit = _run.SelectionRules.NextEncounterOnExit;
        if (_run.State is ERunState.Encounter or ERunState.Pedestal)
        {
            TriggerOnEncounterExited(exitingEncId, o.Events);
            ApplyWillAutoSellOnExitIfNeeded(o.Events);
            FlushPendingEncounterExitXp(o.Events);
            bool hadEncounterAuras = _run.CurrentEncounterCoreCard?.ActiveAuras.Count > 0;
            _run.CurrentEncounterCoreCard = null;
            if (hadEncounterAuras)
                RecalculateAurasAndSyncBoard(o.Events);
        }

        bool hasNextEnc = nextOnExit is Guid ng && ng != Guid.Empty && (_pool.IsAssetValid(ng.ToString()) || _repo.GetCard(ng.ToString()) != null);
        o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: hasNextEnc));
        bool isExitingFates = IsFatesEncounter(exitingRootId) || IsFatesEncounter(exitingEncId);
        if (!hasNextEnc && isExitingFates && _run.Hour >= (uint)_mode.HoursInADay && _run.SuspendedStates.Count == 0)
        {
            // P1-12：从 Fates 退出且处于 Hour >= HoursInADay 时先完成跨天（Day+1, Hour=1），绝不在 Hour == 6 直接进入 LevelUp
            ExecutePostActionTransitionWithSplit(o, next => AdvanceHourOrDayCore(next.Events, justCompletedPvp: true, splitTarget: next));
            return o;
        }
        // P1-11：若 TriggerOnEncounterExited 赐予了新技能/新卡，拆包隔离 CardSpawned 与下一阶段 CardDealt
        ExecutePostActionTransitionWithSplit(o, next => ExitEncounterOrAdvance(next, nextOnExit, exitingRootId, exitingEncId));
        return o;
    }

    private void ExitEncounterOrAdvance(
        Outcome o,
        Guid? nextOnExit = null,
        string? exitingRootId = null,
        string? exitingStepId = null)
    {
        if (nextOnExit is Guid nextGuid && nextGuid != Guid.Empty)
        {
            string nextId = nextGuid.ToString();
            if (_pool.IsAssetValid(nextId) || _repo.GetCard(nextId) != null)
            {
                TransitionToEncounterById(nextId, o);
                return;
            }
        }

        // P1-4：海克斯空货架退场收尾分支（防退出后因 PendingHextechStage 未清零导致死循环重入海克斯选择界面）
        if (_run.IsInHextechSelection)
        {
            _run.HextechStageIndex = Math.Max(_run.HextechStageIndex, Math.Max(1, _run.PendingHextechStage));
            _run.PendingHextechStage = 0;
            _run.IsInHextechSelection = false;
            _run.HextechOfferIds.Clear();
            _run.HextechRerollsLeft = 0;
            _run.HextechRerollCountInStage = 0;
            _run.VisualBindingsRevision++;
            if (string.IsNullOrEmpty(_run.ActiveReplacementSetId) && string.IsNullOrEmpty(_run.ActiveExpeditionId))
                ResetBoardOverrideIfNeeded(o.Events);
            AdvanceAfterSubState(o);
            return;
        }

        // 开局串联官方活动退场：强制 0 小时消耗并交由 AdvanceAfterSubState 衔接下一项开局活动 / 海克斯 / Day 1 Choice
        if (!string.IsNullOrWhiteSpace(_run.ActiveOpeningEventId))
        {
            _run.ActiveOpeningEventId = null;
            if (string.IsNullOrEmpty(_run.ActiveReplacementSetId) && string.IsNullOrEmpty(_run.ActiveExpeditionId))
                ResetBoardOverrideIfNeeded(o.Events);
            AdvanceAfterSubState(o);
            return;
        }

        if (!ShouldProgressHourOnExit(exitingRootId, exitingStepId))
        {
            if (string.IsNullOrEmpty(_run.ActiveReplacementSetId) && string.IsNullOrEmpty(_run.ActiveExpeditionId))
                ResetBoardOverrideIfNeeded(o.Events);
            HandleNoHourProgressEncounterExit(o, exitingRootId, exitingStepId);
            return;
        }

        if (string.IsNullOrEmpty(_run.ActiveReplacementSetId) && string.IsNullOrEmpty(_run.ActiveExpeditionId))
            ResetBoardOverrideIfNeeded(o.Events);

        if (_run.PendingLevelUp || _run.SuspendedStates.Count > 0)
        {
            AdvanceAfterSubState(o);
            return;
        }

        // 常规 Encounter / Pedestal 退出 → 推进下一小时
        AdvanceHour(o);
    }

    private bool? GetExplicitShouldProgressHour(string? encId)
    {
        if (string.IsNullOrWhiteSpace(encId)) return null;
        var poolTpl = _pool.Get(encId);
        var coreTpl = _repo.GetCard(encId);
        string? typeStr = poolTpl?.Type ?? coreTpl?.Type;
        if (string.Equals(typeStr, "CombatEncounter", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(typeStr, "PvpEncounter", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return coreTpl?.ShouldProgressHour ?? poolTpl?.ShouldProgressHour;
    }

    private bool IsEncounterTemplateId(string encId)
    {
        string? typeStr = _pool.Get(encId)?.Type ?? _repo.GetCard(encId)?.Type;
        return string.Equals(typeStr, "EventEncounter", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(typeStr, "PedestalEncounter", StringComparison.OrdinalIgnoreCase);
    }

    private bool ShouldProgressHourOnExit(string? rootEncId, string? currentEncId)
    {
        if (string.IsNullOrWhiteSpace(rootEncId) && string.IsNullOrWhiteSpace(currentEncId))
            return true;

        bool? rootFlag = GetExplicitShouldProgressHour(rootEncId);
        // G-02（#5979-#5980）：凡根遭遇显式声明 ShouldProgressHour=false（如 Thieves Guild / B1&B2 / Rit / Bjorn / Underground Resistance），
        // 整条子步链退出一律 0 耗时，严禁被子步默认 ShouldProgressHour=true 覆写消耗小时数；
        // 普通 1 小时根遭遇（rootFlag == true）则继续推进小时，保持 #31 P0 防白嫖契约。
        if (rootFlag == false)
            return false;
        bool? curFlag = GetExplicitShouldProgressHour(currentEncId);
        if (rootFlag == null && curFlag == false)
            return false;
        return true;
    }

    /// <summary>G-11b（WIRE_W3_REROLL_EVENT_FILL）：上游统一校验并按需主动补发 GameSimEventRunRerollCostChanged。</summary>
    private void EmitUpstreamRerollCostChangedIfNeeded(
        List<IGameSimEvent> events,
        ERunState prevState,
        (uint? RerollCost, uint? RerollsRemaining) prevWireReroll)
    {
        if (_runEnded) return;
        var wireAfter = _run.ResolveWireRerollFields();
        bool rerollChanged = wireAfter != prevWireReroll || _run.State != prevState;
        bool needEmitActive = wireAfter.RerollCost.HasValue && rerollChanged;
        bool needEmitExhaustedSameState = !wireAfter.RerollCost.HasValue
            && prevWireReroll.RerollCost.HasValue
            && _run.State == prevState
            && _run.State is ERunState.Encounter or ERunState.Loot;
        if (!needEmitActive && !needEmitExhaustedSameState)
            return;

        uint expectedCost = wireAfter.RerollCost ?? _run.RerollCost;
        GameSimEventRunRerollCostChanged? lastEv = null;
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i] is GameSimEventRunRerollCostChanged rc)
            {
                lastEv = rc;
                break;
            }
        }
        if (lastEv == null || lastEv.NewCost != expectedCost)
            events.Add(new GameSimEventRunRerollCostChanged(expectedCost));
    }

    private void HandleNoHourProgressEncounterExit(Outcome o, string? rootEncId, string? currentEncId)
    {
        if (!string.IsNullOrWhiteSpace(rootEncId) && IsEncounterTemplateId(rootEncId))
            _run.VisitedDayEncounterIds.Add(rootEncId);
        if (!string.IsNullOrWhiteSpace(currentEncId) && IsEncounterTemplateId(currentEncId))
            _run.VisitedDayEncounterIds.Add(currentEncId);

        if (_run.SuspendedStates.Count > 0)
        {
            AdvanceAfterSubState(o);
            return;
        }

        if (_run.PendingLevelUp)
        {
            // P1-12：若已处于 Hour >= HoursInADay 且已完成当日 PvP（或刚结束 Fates），严禁在 Hour == 6 进入 LevelUp，改为先跨天至 Day+1 Hour 1
            if (_run.Hour >= (uint)_mode.HoursInADay &&
                (HasCompletedPvpForCurrentDay() || !RequiresPvpOnDay(_run.Day) || IsFatesEncounter(rootEncId) || IsFatesEncounter(currentEncId)))
            {
                AdvanceHourOrDayCore(o.Events, justCompletedPvp: true, splitTarget: o);
                return;
            }
            // 先压入空 Choice 快照再进入升级：升级完成后回到当前小时重新发牌，绝不误跨下一小时
            PushChoiceAndEnterLevelUp(o.Events);
            return;
        }

        _run.SelectionsMadeInCurrentContext = 0;
        o.Events.AddRange(DealHourEncountersAndClearActive());
    }

    private void AdvanceAfterSubState(Outcome o) => AdvanceAfterSubStateToEventsCore(o.Events, splitTarget: o);

    private void AdvanceAfterSubStateToEvents(List<IGameSimEvent> events)
        => AdvanceAfterSubStateToEventsCore(events, splitTarget: null);

    private void AdvanceAfterSubStateToEventsCore(List<IGameSimEvent> events, Outcome? splitTarget)
    {
        // 夺舍镜像战利品退场：严格遵守 P1-12（不在 Hour 6 当场消费升级），
        // 挂起栈清空后优先按 PvP 胜后跨天推进至 Day+1 Hour 1，再由新日首态安全消费升级与海克斯。
        if (_run.PendingAdvanceDayAfterMirrorLoot && _run.SuspendedStates.Count == 0)
        {
            _run.PendingAdvanceDayAfterMirrorLoot = false;
            _run.PendingAdvanceHourAfterLevelUp = false;
            ERunState prevMirrorState = _run.State;
            AdvanceHourOrDayCore(events, justCompletedPvp: true, splitTarget: splitTarget);
            EmitPostLevelUpSocketsUnlockedIfNeeded(prevMirrorState, events);
            return;
        }

        if (_run.PendingLevelUp)
        {
            // P2-34 & P1-3：统一由 ConsumeNextPendingLevelUpToEvents 发射成对 InterruptStateEntered，并透传 splitTarget 防止跨天产卡与新日发牌混包
            ConsumeNextPendingLevelUpToEvents(events, splitTarget);
            return;
        }

        // 开局串联官方活动队列：以 0 小时消耗逐个弹出执行
        if (_run.PendingOpeningEventIds.Count > 0 && TryStartNextPendingOpeningEventToEvents(events, splitTarget))
        {
            return;
        }

        // 海克斯强化三选一待触发阶段（Day 1 / Day 4 / Day 7 及无尽追加阶段）：0 小时消耗弹出原生三选一
        if (_run.PendingHextechStage > 0)
        {
            EnterPendingHextechSelectionToEvents(events, splitTarget);
            return;
        }

        // 优先从 SuspendedStates 弹出恢复原商店/奇遇/Day-start Hour 1 Choice 现场
        if (_run.SuspendedStates.Count > 0)
        {
            ERunState exitingState = _run.State;
            string? boardBeforePop = _run.CurrentBoardId;
            var restored = _run.SuspendedStates.Pop();
            _run.State = restored.State;
            bool restoringNonEncounterChoice = restored.State is ERunState.Choice or ERunState.LevelUp;
            _run.CurrentEncounterId = restoringNonEncounterChoice ? null : restored.CurrentEncounterId;
            _run.ParentEncounterTemplateId = restoringNonEncounterChoice ? null : restored.ParentEncounterTemplateId;
            if (restoringNonEncounterChoice)
            {
                _run.ActiveEncounterCardInstanceId = null;
            }
            _run.CurrentEncounterCoreCard = restored.State is ERunState.Encounter or ERunState.Pedestal && !string.IsNullOrEmpty(restored.CurrentEncounterId)
                ? CreateEncounterCoreCard(restored.CurrentEncounterId)
                : null;
            _run.SelectionRules = RunState.CloneRules(restored.SelectionRules);
            _run.BaseRerollCost = restored.BaseRerollCost;
            _run.SetRerollCost(restored.RerollCost);
            _run.RerollsRemaining = restored.RerollsRemaining;
            _run.SelectionsMadeInCurrentContext = restored.SelectionsMadeInCurrentContext;
            _run.CurrentMaxSelections = restored.CurrentMaxSelections;
            _run.PendingEncounterExitXp = restored.PendingEncounterExitXp;
            _run.CurrentEncounterSeenTemplateIds.Clear();
            foreach (string seenTplId in restored.CurrentEncounterSeenTemplateIds)
                _run.CurrentEncounterSeenTemplateIds.Add(seenTplId);
            _run.SelectionSet.Clear();

            // D2-P1-04：恢复挂起栈持久化 CurrentBoardId，仅当与弹栈前不同时发射 BoardOverridden
            if (!string.Equals(boardBeforePop ?? "", restored.CurrentBoardId ?? "", StringComparison.OrdinalIgnoreCase))
            {
                _run.CurrentBoardId = restored.CurrentBoardId;
                events.Add(new GameSimEventBoardOverridden(restored.CurrentBoardId, null));
            }
            else
            {
                _run.CurrentBoardId = restored.CurrentBoardId;
            }

            // D2-P1-14：恢复挂起栈内分页怪物战利品状态
            if (restored.MonsterLootPages.Count > 0)
            {
                _run.MonsterLootPages.Clear();
                foreach (var page in restored.MonsterLootPages)
                    _run.MonsterLootPages.Add(new List<RunState.MonsterLootPageItemState>(page));
                _run.MonsterLootPageIndex = Math.Clamp(restored.MonsterLootPageIndex, 0, _run.MonsterLootPages.Count - 1);
                _shop.RestoreMonsterLootPagesFromRun();
            }

            if (exitingState == ERunState.LevelUp)
            {
                events.Add(new GameSimEventInterruptStateExited(ERunState.LevelUp, true));
            }

        if (!restoringNonEncounterChoice && !string.IsNullOrEmpty(restored.CurrentEncounterId))
        {
            string anchorEncId = ResolvePortraitAnchorEncounterId(restored.CurrentEncounterId);
            ActivateEncounterCard(anchorEncId, selectedCard: null, events, emitPurchaseIfSelected: false);
        }
        else
        {
            _run.ParentEncounterTemplateId = null;
            ActivateEncounterCard(null, selectedCard: null, events, emitPurchaseIfSelected: false);
        }

        string? transitionEncId = restoringNonEncounterChoice ? null : ResolveClientTransitionEncounterId(restored.CurrentEncounterId);

            if (restored.State == ERunState.Choice)
            {
                // P2 兜底：弹栈回归 Choice 态时清空可能因深层子战斗/战利品路径残留的开局活动与零耗时战斗标记，避免后续正常商店 0 小时退场
                _run.ActiveOpeningEventId = null;
                _run.ZeroHourReturnAfterCombat = false;
            }

            // 非 Choice 态（如升级/商店/奇遇）卖出重掷代币或罗盘后，弹栈回归常规小时遭遇 Choice 时自动重掷并清零标记
            if (restored.State == ERunState.Choice &&
                _run.PendingRerollNextChoiceEncounters &&
                _run.Hour != (uint)_mode.HoursInADay &&
                IsSuspendedSnapshotEncounterChoice(restored))
            {
                _run.PendingRerollNextChoiceEncounters = false;
                RecordSuspendedChoiceEncountersAsOffered(restored);
                _run.ActiveShelfDiscounts.Clear();
                _run.ActiveShelfOriginalPrices.Clear();
                _shop.RestoreActiveShelfDiscountsFromRun();
                _run.SelectionsMadeInCurrentContext = 0;
                events.AddRange(DealHourEncountersAndClearActive());
                EmitPostLevelUpSocketsUnlockedIfNeeded(exitingState, events);
                return;
            }

            // V13.1 Hour 6 保底（根因 #5）：若恢复目标是 Hour 6 Choice（如在 Hour 6 桌面卖经验道具触发中途升级后返回），
            // 严禁复用已被 GameSimEventCardDisposed 销毁过的旧 pvp_xxxx InstanceId（避免与客户端 DisposedCards 竞态吞卡），
            // 强制重新发一张全新 InstanceId 的 PvpEncounter 并同步锁定对手镜像！
            if (restored.State == ERunState.Choice && _run.Hour == (uint)_mode.HoursInADay)
            {
                _run.ActiveShelfDiscounts.Clear();
                _run.ActiveShelfOriginalPrices.Clear();
                _shop.RestoreActiveShelfDiscountsFromRun();
                _run.SelectionsMadeInCurrentContext = 0;
                events.AddRange(DealHourEncountersAndClearActive());
                EnsurePendingHour6PvpOpponentLocked(events);
                EmitPostLevelUpSocketsUnlockedIfNeeded(exitingState, events);
                return;
            }

            var idRemap = new Dictionary<string, string>(StringComparer.Ordinal);
            if (restored.SuspendedCards.Count > 0)
            {
                // P1-32：对所有非 Hour 6 弹栈挂起卡一律重签全新 InstanceId，防止客户端 DisposedCards 缓存拒绝已销毁旧 ID
                foreach (var ce in restored.SuspendedCards)
                {
                    string oldId = ce.InstanceId;
                    string freshId = _shop.NewId(ResolveSuspendedCardPrefix(ce.Type));
                    idRemap[oldId] = freshId;
                    var reissued = CloneCardEntryWithNewInstanceId(ce, freshId);
                    _run.Cards[freshId] = reissued;
                    _run.SelectionSet.Add(freshId);
                    events.Add(new GameSimEventCardDealt(freshId, reissued.TemplateId.ToString(), reissued.Type));
                }
                RestoreSuspendedShelfDiscounts(restored.ActiveShelfDiscounts, restored.ActiveShelfOriginalPrices, idRemap);
                events.Add(new GameSimEventStateTransitioned(restored.State, transitionEncId));
            }
            else if (restored.SelectionSet.Count > 0 && restored.SelectionSet.All(id => _run.Cards.ContainsKey(id)))
            {
                foreach (string id in restored.SelectionSet)
                {
                    _run.SelectionSet.Add(id);
                    var ce = _run.Cards[id];
                    events.Add(new GameSimEventCardDealt(ce.InstanceId, ce.TemplateId.ToString(), ce.Type));
                }
                RestoreSuspendedShelfDiscounts(restored.ActiveShelfDiscounts, restored.ActiveShelfOriginalPrices, idRemap);
                events.Add(new GameSimEventStateTransitioned(restored.State, transitionEncId));
            }
            else if (restored.State == ERunState.Encounter && !string.IsNullOrEmpty(restored.CurrentEncounterId))
            {
                _run.SelectionsMadeInCurrentContext = 0;
                var shelfEvents = DealEncounterShelfPreservingActiveEncounter(
                    restored.CurrentEncounterId,
                    isReroll: false,
                    playerState: BuildCorePlayerFromRun(),
                    ownedMaxTiers: _run.GetOwnedMaxTiers());
                NormalizeChildStepTransitionEvents(shelfEvents, restored.CurrentEncounterId);
                events.AddRange(shelfEvents);
                _run.BaseRerollCost = restored.BaseRerollCost;
                _run.RerollCost = restored.RerollCost;
                _run.RerollsRemaining = restored.RerollsRemaining;
                _run.SelectionRules = RunState.CloneRules(restored.SelectionRules);
            }
            else if (restored.State == ERunState.Choice)
            {
                _run.ActiveShelfDiscounts.Clear();
                _run.ActiveShelfOriginalPrices.Clear();
                _shop.RestoreActiveShelfDiscountsFromRun();
                _run.SelectionsMadeInCurrentContext = 0;
                events.AddRange(DealHourEncountersAndClearActive());
            }
            else
            {
                RestoreSuspendedShelfDiscounts(restored.ActiveShelfDiscounts, restored.ActiveShelfOriginalPrices, idRemap);
                events.Add(new GameSimEventStateTransitioned(restored.State, transitionEncId));
            }
            // BUG-Y45B：从升级/子态弹栈回归带有效刷新能力的 Encounter / Loot 时，必须确保上游主动下发 GameSimEventRunRerollCostChanged，
            // 避免因上方已先写入 restored.RerollCost 导致 RefreshEffectiveRerollCost 判定费用未变而漏发、触发 WIRE_W3_REROLL_EVENT_FILL。
            bool restoredRerollEligibleState = _run.State is ERunState.Encounter or ERunState.Loot;
            bool emittedRerollOnRefresh = _shop.RefreshEffectiveRerollCost(restoredRerollEligibleState ? events : null);
            if (restoredRerollEligibleState && _run.HasActiveWireRerollCapability() && !emittedRerollOnRefresh)
            {
                GameSimEventRunRerollCostChanged? lastRerollEv = null;
                for (int ei = events.Count - 1; ei >= 0; ei--)
                {
                    if (events[ei] is GameSimEventRunRerollCostChanged rc)
                    {
                        lastRerollEv = rc;
                        break;
                    }
                }
                if (lastRerollEv == null || lastRerollEv.NewCost != _run.RerollCost)
                {
                    events.Add(new GameSimEventRunRerollCostChanged(_run.RerollCost));
                }
            }
            EmitPostLevelUpSocketsUnlockedIfNeeded(exitingState, events);
            if (_run.State == ERunState.Choice && _run.Hour == (uint)_mode.HoursInADay)
                EnsurePendingHour6PvpOpponentLocked(events);
            return;
        }

        ERunState prevSubState = _run.State;
        // P2-34：非栈式离开 LevelUp 同样对称补发 InterruptStateExited(LevelUp, true)
        if (prevSubState == ERunState.LevelUp)
        {
            events.Add(new GameSimEventInterruptStateExited(ERunState.LevelUp, true));
        }
        // Wave 4A #1：清除延迟推进至 Hour 6 PvP 标记，继续完成延后的 AdvanceHourOrDay（此时所有连升已清空，安全切至 Hour 6 Choice）
        if (_run.PendingAdvanceHourAfterLevelUp)
        {
            _run.PendingAdvanceHourAfterLevelUp = false;
        }
        // G-02（#5979-#5980）：由零耗时根遭遇派生的战斗（如 Thieves Guild -> Hostile Takeover -> Mr. Moo）在战利品/升级收尾后，
        // 严禁调用 AdvanceHourOrDayCore 消耗小时数，原地重开当前小时 Choice。
        if (_run.ZeroHourReturnAfterCombat)
        {
            _run.ZeroHourReturnAfterCombat = false;
            _run.SelectionsMadeInCurrentContext = 0;
            events.AddRange(DealHourEncountersAndClearActive());
            EmitPostLevelUpSocketsUnlockedIfNeeded(prevSubState, events);
            return;
        }
        AdvanceHourOrDayCore(events, justCompletedPvp: false, splitTarget: splitTarget);
        EmitPostLevelUpSocketsUnlockedIfNeeded(prevSubState, events);
    }

    // ── 真实三段式战斗（BazaarCore.CombatSimulator + 50ms CombatSimConverter + 永久回写）──

    private void RunRealCombatSequence(Outcome o, CardPool.CardTemplate? encTpl, bool isPvp)
    {
        _shop.ActiveRules = _run.CustomRules;
        CleanupSelectionAndEncountersBeforeCombat(o.Events, preserveActiveMonsterPortrait: true);
        ReconcileAndVerifyBoardInvariants("PreCombat", o.DirtyCardIds, o.Events);

        // 1. 构建玩家 BazaarCore 权威战斗状态（保留已有 CoreCard 全部永久层与任务进度，避免光环双计）
        var (p1Core, _) = BuildCorePlayerAndMapFromRun();

        // 2. 解析锦标赛匹配（若处于锦标赛大厅）与敌方战斗状态
        var tourneyLobby = isPvp
            ? _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId)
            : null;
        MatchupAssignment? tourneyAssignment = null;
        bool isRealHumanOpp = isPvp; // 非锦标赛单人幽灵战沿用标准 Fates 二次致死规则
        bool botPrestigeLock = false;
        int combatSeed = _run.CustomRules.FixedRunSeed is int dailyFixedSeed && dailyFixedSeed != 0
            ? DailyChallengeSeedGenerator.DeriveSubSeed(
                dailyFixedSeed,
                DailyChallengeSeedGenerator.StreamCombat,
                (int)_run.Day,
                (int)_run.Hour)
            : _rng.Next(1, int.MaxValue);

        LockedPvpBoard? selfLockedBoard = null;
        if (isPvp && tourneyLobby != null && !string.IsNullOrWhiteSpace(_run.AccountId))
        {
            // P0-4 / P0-40 并发安全与对称性：进入 PvP 前先将本方当前盘面不可变锁入 ITournamentPvpCoordinator 并取回权威不可变快照
            if (tourneyLobby.TournamentSessionId is Guid lockSid && lockSid != Guid.Empty)
            {
                var proposedSelfBoard = BuildLockedPvpBoardSnapshot();
                _pvpCoordinator?.LockPlayerBoardForDay(lockSid, _run.Day, proposedSelfBoard);
                selfLockedBoard = _pvpCoordinator?.TryGetLockedBoard(lockSid, _run.Day, _run.AccountId) ?? proposedSelfBoard;
            }

            tourneyAssignment = _lobbies!.EnsureAndGetAssignment(tourneyLobby, _run.Day, _run.AccountId, _sessions);
            if (tourneyAssignment != null)
            {
                isRealHumanOpp = !tourneyAssignment.OpponentIsBot;
                botPrestigeLock = tourneyLobby.Matchmaker.ShouldSuppressLethalElimination(
                    _run.AccountId, _run.Day, _run.CustomRules);
                combatSeed = tourneyAssignment.BattleSeed;
            }
        }

        // 3. 构建对手 BazaarCore 战斗状态 + 客户端展示用的临时 Opponent 卡牌实体
        PlayerState p2Core;
        var oppEntries = new List<RunState.CardEntry>();
        SimPvpOpponent? pvpInfo = null;
        Data.MonsterTemplate? monster = null;
        bool isDayStartMirrorBoss = false;
        bool isPoolGhostBoss = false;
        CardTemplate? combatCoreEncTpl = encTpl != null ? _repo.GetCard(encTpl.Id) : null;
        Dictionary<string, GraftedCardData>? poolGhostBossGraftedMap = null;
        Dictionary<string, string>? poolGhostBossHistoricalMap = null;
        LockedPvpBoard? lockedOppBoard = null;
        bool usedPinnedGhost = false;
        int oppGold = 0;
        int oppIncome = Math.Max(0, tourneyLobby?.Rules?.StartingIncome ?? _run.CustomRules?.StartingIncome ?? _mode.StartingIncome);
        string ghostPartition = PvpGhostPool.ResolveGhostPoolPartitionLocal(
            _run.CustomRules,
            PvpGhostPool.HasTrueCustomCard(_run),
            _modHost);

        if (isPvp)
        {
            // P0-4 根治：彻底禁止无锁跨会话直读对方 RunState；仅通过 ITournamentPvpCoordinator 读取同日不可变锁板快照
            if (tourneyLobby != null &&
                tourneyLobby.TournamentSessionId is Guid oppLockSid && oppLockSid != Guid.Empty &&
                tourneyAssignment != null &&
                !tourneyAssignment.OpponentIsBot &&
                _pvpCoordinator != null)
            {
                lockedOppBoard = _pvpCoordinator.TryGetLockedBoard(
                    oppLockSid,
                    _run.Day,
                    tourneyAssignment.OpponentAccountId);
            }

            if (lockedOppBoard != null && tourneyAssignment != null)
            {
                p2Core = BuildOpponentPlayerStateFromLockedBoard(lockedOppBoard);
                oppGold = Math.Max(0, lockedOppBoard.Gold);
                oppIncome = lockedOppBoard.Income >= 0 ? lockedOppBoard.Income : oppIncome;
                EHero lockedHero = PvpGhostPool.ParseHero(lockedOppBoard.Hero);
                pvpInfo = BuildRichSimPvpOpponent(
                    displayName: tourneyAssignment.OpponentUsername,
                    accountId: tourneyAssignment.OpponentAccountId,
                    hero: lockedHero,
                    victories: lockedOppBoard.Victories,
                    prestige: Math.Max(1, lockedOppBoard.Prestige),
                    level: Math.Max(1, lockedOppBoard.Level),
                    rating: 1200 + (int)lockedOppBoard.Victories * 40);
                Console.WriteLine($"[RunEngine] PVP Match Day={_run.Day}: vs LOCKED HUMAN {tourneyAssignment.OpponentUsername} (HP={p2Core.HealthMax}, items={p2Core.Hand.Cards.Count})");
            }
            else
            {
                var lockedGhost = _run.PendingPvpGhost;
                // V13.2 修复问题 #8：自定义规则模式允许回落抽取标准池幽灵（lockedGhost.PoolPartition="standard" 而 ghostPartition="custom"），
                // 严禁在此错误比对 PoolPartition 导致点击 Hour 6 对手头像时丢弃已锁定预览幽灵、重抽一名完全不同的英雄！
                // 镜像池指南 B2：统一按 IsGhostDayValidForRunDay 判定天数合法性（非无尽 Day 16+ 接受全部 Day >= 13，不设 15 天上限），
                // 并按镜像自身真实天数 Math.Max(1, lockedGhost.Day) 校验血量，防止误杀 Day 13/14 正常盘与 Day 16+ 高血盘。
                bool partitionCompatible = lockedGhost != null && (
                    string.Equals(lockedGhost.PoolPartition, ghostPartition, StringComparison.OrdinalIgnoreCase)
                    || (_run.IsCustomRuleRun && string.Equals(lockedGhost.PoolPartition, PvpGhostPool.StandardPartition, StringComparison.OrdinalIgnoreCase)));
                bool canUseLockedGhost = lockedGhost != null
                                      && IsGhostDayValidForRunDay((int)_run.Day, lockedGhost.Day, _run.CustomRules.SpecialModeId, isEndless: _run.CustomRules.IsEndlessEnabled)
                                      && partitionCompatible
                                      && IsLockedGhostCompliant(lockedGhost)
                                      && (_run.IsCustomRuleRun || (!lockedGhost.IsCustomRule && Storage.Persistence.IsSaneGhostForDay(Math.Max(1, lockedGhost.Day), lockedGhost.HealthMax)));
                var ghostRng = tourneyAssignment != null
                    ? new Random(combatSeed)
                    : (_run.CustomRules.FixedRunSeed is int dSeed && dSeed != 0
                        ? DailyChallengeSeedGenerator.CreateStreamRng(dSeed, DailyChallengeSeedGenerator.StreamPvpOpponent, (int)_run.Day, (int)_run.Hour)
                        : Random.Shared);
                var pinned = tourneyAssignment == null ? TryResolvePinnedGhostForDay((int)_run.Day) : null;
                usedPinnedGhost = pinned != null;
                PvpGhostPool.GhostBoard? bossRushMilestoneGhost = (pinned == null && !canUseLockedGhost
                    && _run.CustomRules.SpecialModeId == ESpecialModeId.BossRush
                    && BossRushCatalog.GetWave((int)_run.Day).IsMilestonePvpWave)
                    ? _ghosts.PickTieredOpponentForDay((int)_run.Day, maxTier: 1, ghostRng, _repo)
                    : null;
                var ghost = pinned ?? bossRushMilestoneGhost ?? (canUseLockedGhost
                    ? lockedGhost!
                    : _ghosts.PickOpponent(
                        (int)_run.Day,
                        (int)_run.Victories,
                        (int)_run.Defeats,
                        ghostRng,
                        _repo,
                        includeCustomRuleGhosts: _run.IsCustomRuleRun,
                        poolPartition: ghostPartition,
                        recentOpponentHeroes: _run.RecentPvpOpponentHeroes,
                        filter: BuildGhostMatchFilter()));
                _run.PendingPvpGhost = ghost;
                p2Core = PvpGhostPool.ToPlayerState(ghost, _repo);
                if (tourneyLobby == null
                    && _run.CustomRules.CanonicalPrimaryMode == ESpecialModeId.AllMini
                    && !(ghost.PoolPartition?.StartsWith("all_mini", StringComparison.OrdinalIgnoreCase) == true))
                {
                    ApplyAllMiniPvpColdStartReinforcements(p2Core, (int)_run.Day, combatSeed, _run.CustomRules.AllMiniSizePolicy);
                }
                oppGold = Math.Max(0, p2Core.Gold);
                oppIncome = Math.Max(0, p2Core.Income);
                if (p2Core.Hand.Cards.Count == 0)
                {
                    var fallbackTpl = _repo.AlwaysSpawnableItems.FirstOrDefault() ?? _repo.CardsById.Values.FirstOrDefault(c => c.Type == "Item");
                    if (fallbackTpl != null)
                    {
                        p2Core.Hand.TryAddAuto(new CardInstance(fallbackTpl, CardTier.Bronze, null, "pvp_fb_0"));
                        p2Core.PrepareForCombat();
                    }
                }
                if (tourneyLobby != null && tourneyAssignment != null && tourneyAssignment.OpponentIsBot)
                {
                    // #15 锦标赛 AI 机器人公平同步房间开局预设（血量差值、初始装备、初始技能）
                    ApplyTournamentRulesToAiBot(p2Core, tourneyLobby.Rules);
                }
                EHero oppHero = PvpGhostPool.ParseHero(ghost.Hero);
                // Wave 4A #1 (H-1) & #11：非锦标赛幽灵 accountId 嵌入 Day 与 BoardId 确保跨天必异触发客户端原生 PvpOpponentChanged；
                // 名牌优先展示剧本自定义 DisplayName，无则展示干净英雄名（锦标赛保留 OpponentUsername）。
                string oppAccountId = tourneyAssignment?.OpponentAccountId
                    ?? (pinned == null && canUseLockedGhost ? _run.CurrentPvpOpponent?.PlayerLoadout?.accountId : null)
                    ?? $"ghost_{oppHero}_d{_run.Day}_{(!string.IsNullOrWhiteSpace(ghost.BoardId) ? ghost.BoardId : Guid.NewGuid().ToString("N"))}";
                string oppDisplayName = tourneyAssignment != null
                    ? tourneyAssignment.OpponentUsername
                    : (!string.IsNullOrWhiteSpace(ghost.DisplayName)
                        ? ghost.DisplayName
                        : (string.IsNullOrWhiteSpace(ghost.Hero) ? "Challenger" : ghost.Hero));
                pvpInfo = BuildRichSimPvpOpponent(
                    displayName: oppDisplayName,
                    accountId: oppAccountId,
                    hero: oppHero,
                    victories: (uint)Math.Max(0, ghost.Wins),
                    prestige: Math.Max(1, ghost.Prestige),
                    level: Math.Max(1, ghost.Level),
                    rating: 1000 + (int)(ghost.EstimatedWinRate * 500));

                Console.WriteLine($"[RunEngine] PVP Match Day={_run.Day}: vs {oppDisplayName} [{ghost.BoardId}] (Bot={tourneyAssignment?.OpponentIsBot}, Partition={ghostPartition}, HP={p2Core.HealthMax}, items={p2Core.Hand.Cards.Count})");
            }
        }
        else
        {
            var coreEncTpl = combatCoreEncTpl;
            if (PlayerStateFactory.IsDayStartPlayerMirrorEncounter(coreEncTpl))
            {
                isDayStartMirrorBoss = true;
                monster = null;
                p2Core = BuildDayStartMirrorBossPlayer(coreEncTpl!, p1Core, combatSeed);
            }
            else if (PlayerStateFactory.IsPoolGhostBossEncounter(coreEncTpl))
            {
                isPoolGhostBoss = true;
                monster = null;
                p2Core = PlayerStateFactory.BuildPoolGhostBossPlayer(
                    coreEncTpl!,
                    (int)_run.Day,
                    _ghosts,
                    _repo,
                    combatSeed,
                    _modHost?.HistoricalCatalog,
                    BuildFallbackMonsterPlayer,
                    out poolGhostBossGraftedMap,
                    out poolGhostBossHistoricalMap);
            }
            else
            {
                monster = ResolveMonster(encTpl);
                if (monster != null && _repo.MonstersById.TryGetValue(monster.Id, out var coreMonster))
                {
                    p2Core = CombatSimulator.BuildMonsterPlayerState(_repo, coreMonster);
                }
                else
                {
                    p2Core = BuildFallbackMonsterPlayer();
                }
            }

            // BUG-MVH8 & V4 根治：开天镜像终局 Boss（镜中之我）与奇境池镜像 Boss（PoolGhostBoss）均已按同天/镜像基线精准定标，
            // 严禁再叠加 BossRush / 无尽 PvE 野怪 / 全员迷你 PvE 增援倍率导致血量与伤害暴走撞顶。
            if (!isDayStartMirrorBoss && !isPoolGhostBoss)
            {
                // Boss 车轮战：按波次强化首领装备最低品阶与额外强化技能
                if (_run.CustomRules.SpecialModeId == ESpecialModeId.BossRush)
                {
                    ApplyBossRushWaveReinforcements(p2Core, BossRushCatalog.GetWave((int)_run.Day), combatSeed);
                }
                else if (_run.CustomRules.IsEndlessEnabled && _run.Day >= 11)
                {
                    ApplyEndlessPveMonsterReinforcements(p2Core, (int)_run.Day);
                }
                if (_run.CustomRules.CanonicalPrimaryMode == ESpecialModeId.AllMini)
                {
                    ApplyAllMiniPveMonsterReinforcements(p2Core, (int)_run.Day, combatSeed, _run.CustomRules.AllMiniSizePolicy);
                }
            }

            Console.WriteLine($"[RunEngine] PVE Match Day={_run.Day}: vs {p2Core.DisplayName} (mode={_run.CustomRules.SpecialModeId}, HP={p2Core.HealthMax}, items={p2Core.Hand.Cards.Count})");
        }

        // P3-08：统一剔除敌方（野怪/BossRush/镜像）中 SpawningEligibility=="Never" 且 ArtKey 为空的官方调试技能，根治客户端空路径加载报错
        if (p2Core.Skills.RemoveAll(s => MonsterPool.IsBlockedDebugOrBlankArtSkill(s.Template)) > 0)
            p2Core.PrepareForCombat();

        // 统一保障敌方（PvP 镜像与野怪）所有上阵物品/技能/槽位效果具备唯一 InstanceId，
        // 避免同模板多实例或外部传入重复键在战斗模拟及构表阶段发生碰撞；同时严禁任何 Encounter 卡混入 oppEntries。
        EnsureUniqueOpponentCardIds(p2Core);

        // V4「时光回溯沙漏」开战联动：若玩家手牌持有时光回溯沙漏，开战前将敌方最左侧拥有历史版本的物品打回随机旧版
        if (_modHost?.HistoricalCatalog is { IsLoaded: true } hourglassCatalog
            && p2Core.Hand.Cards.Count > 0
            && p1Core.Hand.Cards.Any(c => string.Equals(c.Template.Id, "wonderland-expeditions:item_time_hourglass", StringComparison.OrdinalIgnoreCase)))
        {
            var oppLeftmost = p2Core.Hand.Cards.OrderBy(c => c.StartSlot).First();
            var hgRng = new Random(HashCode.Combine(combatSeed, _run.Day, _run.Hour, "chrono_hourglass"));
            if (HistoricalChaosService.TryPickRandomHistoricalRevision(hourglassCatalog, oppLeftmost.Template.Id, null, hgRng, out string? revSk, out _)
                && !string.IsNullOrWhiteSpace(revSk)
                && hourglassCatalog.TryBuildPatch(oppLeftmost.Template.Id, revSk!, out var hgPatch)
                && hgPatch != null)
            {
                var patchedTpl = hgPatch.ApplyToTemplate(oppLeftmost.Template, BazaarCore.Mods.HistoricalCardCatalog.SyntheticModId);
                var clampedTier = SpawnQueryEngine.ClampToSupportedTier(patchedTpl, oppLeftmost.Tier);
                var reverted = new CardInstance(patchedTpl, clampedTier, oppLeftmost.Enchantment, oppLeftmost.InstanceId);
                int slot = oppLeftmost.StartSlot;
                p2Core.Hand.Remove(oppLeftmost);
                if (!p2Core.Hand.TryPlaceOrShift(reverted, Math.Clamp(slot, 0, 9)))
                    p2Core.Hand.TryAddAuto(reverted);
                poolGhostBossHistoricalMap ??= new Dictionary<string, string>(StringComparer.Ordinal);
                poolGhostBossHistoricalMap[reverted.InstanceId] = $"hist:{oppLeftmost.Template.Id}@{revSk}";
            }
        }

        // 棱彩军械库对称机制（S017 #1543）：玩家持有棱彩军械库时，对手盘面每件物品也随机追加 1 层不重复的合法附魔
        var activeHexForCombat = _run.ActiveHextechIds.Count > 0
            ? HextechAugmentCatalog.ResolveSummary(_run.ActiveHextechIds)
            : HextechActiveSummary.Empty;
        p2Core.MaxEnchantmentSlots = Math.Max(p2Core.MaxEnchantmentSlots, GetMaxEnchantmentSlots());
        if (activeHexForCombat.OpponentRandomBonusEnchantment && p2Core.Hand.Cards.Count > 0)
        {
            var oppEnchRng = new Random(HashCode.Combine(combatSeed, _run.Day, _run.Hour, "prismatic_armory_opp"));
            bool oppEnchantedAny = false;
            foreach (var oppItem in p2Core.Hand.Cards)
            {
                if (!string.Equals(oppItem.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                    continue;
                int oppMaxSlots = Math.Max(CardInstance.HardMaxEnchantmentSlots, GetMaxEnchantmentSlots());
                int targetCap = Math.Clamp(oppItem.NonTinyEnchantmentCount + 1, 1, oppMaxSlots);
                if (oppItem.NonTinyEnchantmentCount >= oppMaxSlots)
                    continue;
                string? bonusEnch = ShopEngine.PickRandomLegalEnchantment(oppItem.Template, oppEnchRng, oppItem.GetAllEnchantments());
                if (string.IsNullOrWhiteSpace(bonusEnch))
                    continue;
                oppItem.TryApplyEnchantmentUnified(bonusEnch, DurationTarget.Permanent, targetCap, preventOverride: false);
                oppEnchantedAny = true;
            }
            if (oppEnchantedAny)
            {
                p2Core.PrepareForCombat();
                _run.VisualBindingsRevision++;
            }
        }

        // #865-#872 战前快照光环预求值契约：
        // 原版客户端战后 ReplayState.OnEnter() 销毁战中卡后直接从 CombatSpawnSim.Cards 重建对手卡牌与悬停数值。
        // 必须在构造 oppEntries 前先行对 (p1Core, p2Core) 执行局外光环求值，确保敌方任务奖励光环（如丝绸围巾 Quest_1 +275 护盾）、
        // 自算光环（如广告牌 SellPrice*Custom_0 护盾、尖刺圆盾 Damage=Shield）及邻位技能加成准确写入 CombatSpawnSim.Cards！
        // #70 折叠空间（hex_p_pocket_fold）先于 #77 幻镜复刻与战前光环：
        // 既让幻镜复刻感知被折叠腾出的空位，又保证战前 AuraEngine.RecalculateAuras 前后 P1/P2 均完整维持缩格，
        // 彻底避免 CombatSpawnSim 下发未缩格 2 格卡而在战中第 0 帧误触 Tiny 动画换框。
        bool p1HasPocketFold = _run.ActiveHextechIds.Contains("hex_p_pocket_fold", StringComparer.OrdinalIgnoreCase);
        if (p1HasPocketFold)
        {
            SyncHextechPocketFoldOutOfCombat(dirtyCardIds: null, flagTailSyncOnTargetSwitch: false);
        }
        CardInstance? p1MirrorPhantom = null;
        if (_run.ActiveHextechIds.Count > 0)
        {
            var p1HexSet = new HashSet<string>(_run.ActiveHextechIds, StringComparer.OrdinalIgnoreCase);
            p1MirrorPhantom = HextechCombatEngine.TrySpawnMirrorClonerPhantom(p1Core, p1HexSet);
        }
        var p2SkillHexIds = HextechAugmentCatalog.ExtractActiveIdsFromSkills(p2Core.Skills);
        if (p2SkillHexIds.Count > 0)
        {
            var p2HexSet = new HashSet<string>(p2SkillHexIds, StringComparer.OrdinalIgnoreCase);
            if (p2HexSet.Contains("hex_p_pocket_fold"))
            {
                var p2Fold = HextechCombatEngine.FindPocketFoldTarget(p2Core);
                if (p2Fold != null && !p2Fold.IsTiny)
                    p2Fold.ApplyAuraAttribute("Tiny", "Add", 1.0);
            }
            HextechCombatEngine.TrySpawnMirrorClonerPhantom(p2Core, p2HexSet);
        }
        AuraEngine.RecalculateAuras(p1Core, p2Core, RuleScope.OutOfCombat, (int)_run.Day, (int)_run.Hour, _repo);
        if (p1HasPocketFold)
        {
            // 兜底保障：即便测试/极端路径仅注入 ActiveHextechIds 而未生成虚拟技能卡，仍保持 entry.Size 与 AuraAdd["Tiny"] 一致
            SyncHextechPocketFoldOutOfCombat(dirtyCardIds: null, flagTailSyncOnTargetSwitch: false);
        }
        var usedOppEntryIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in p2Core.Hand.Cards)
        {
            if (IsEncounterTypeName(c.Template.Type)) continue;
            oppEntries.Add(CreateTransientOpponentEntry(c, ECardType.Item, EInventorySection.Hand, (EContainerSocketId)Math.Clamp(c.StartSlot, 0, 9), usedOppEntryIds));
        }
        foreach (var s in p2Core.Skills)
        {
            if (IsEncounterTypeName(s.Template.Type)) continue;
            oppEntries.Add(CreateTransientOpponentEntry(s, ECardType.Skill, null, null, usedOppEntryIds));
        }
        foreach (var se in p2Core.SocketEffects)
        {
            if (IsEncounterTypeName(se.Template.Type)) continue;
            int seSlot = se.StartSlot is >= 0 and <= 9 ? se.StartSlot : 0;
            oppEntries.Add(CreateTransientOpponentEntry(se, ECardType.SocketEffect, EInventorySection.Hand, (EContainerSocketId)seSlot, usedOppEntryIds));
        }

        // 记录本场战斗敌方（PvP 幽灵/锦标赛对手/自定义野怪）所有自定义 Mod 与历史/原位 Patch 物品与技能的实例映射，
        // 让客户端 /api/mods/active-bindings 在战斗中与战后复盘均能正确呈现对手的贴图、文案、版本角标、预览与数值徽章。
        bool hadPrevOppCustom = _run.ActiveCombatOpponentCustomCardIds.Count > 0 || _run.ActiveCombatOpponentGraftedData.Count > 0;
        _run.ActiveCombatOpponentCustomCardIds.Clear();
        _run.ActiveCombatOpponentGraftedData.Clear();
        if (poolGhostBossGraftedMap != null)
        {
            foreach (var (instId, gData) in poolGhostBossGraftedMap)
                _run.ActiveCombatOpponentGraftedData[instId] = gData.Clone();
        }
        if (poolGhostBossHistoricalMap != null)
        {
            foreach (var (instId, histLookup) in poolGhostBossHistoricalMap)
                _run.ActiveCombatOpponentCustomCardIds[instId] = histLookup;
        }
        for (int i = 0; i < oppEntries.Count; i++)
        {
            var oe = oppEntries[i];
            if (oe.CoreCard?.GraftedData != null && !_run.ActiveCombatOpponentGraftedData.ContainsKey(oe.InstanceId))
            {
                _run.ActiveCombatOpponentGraftedData[oe.InstanceId] = oe.CoreCard.GraftedData.Clone();
            }
            if (!string.IsNullOrWhiteSpace(oe.InstanceId) &&
                !_run.ActiveCombatOpponentCustomCardIds.ContainsKey(oe.InstanceId) &&
                TryResolveVisualOverrideLookupId(oe, out string? oppLookupId) &&
                !string.IsNullOrWhiteSpace(oppLookupId))
            {
                _run.ActiveCombatOpponentCustomCardIds[oe.InstanceId] = oppLookupId!;
            }
        }
        // 同时保留本场自定义/原位 Patch PvE 遭遇卡（CombatEncounter）的实例映射，确保战斗中与战后复盘顶栏 Boss 立绘持续命中 /api/mods/active-bindings
        if (!isPvp &&
            !string.IsNullOrWhiteSpace(_run.ActiveEncounterCardInstanceId) &&
            _run.Cards.TryGetValue(_run.ActiveEncounterCardInstanceId, out var activeCombatEnc) &&
            TryResolveVisualOverrideLookupId(activeCombatEnc, out string? activeEncLookupId) &&
            !string.IsNullOrWhiteSpace(activeEncLookupId))
        {
            _run.ActiveCombatOpponentCustomCardIds[activeCombatEnc.InstanceId] = activeEncLookupId!;
        }
        if (hadPrevOppCustom || _run.ActiveCombatOpponentCustomCardIds.Count > 0 || _run.ActiveCombatOpponentGraftedData.Count > 0)
        {
            _run.VisualBindingsRevision++;
        }

        _lastCombatMonster = monster;

        // 4. 构造模式/词条/无尽/BossRush 战斗修正器并执行 BazaarCore 完整规则战斗模拟（50ms 采样直降内存与包体积）
        bool isBossRush = _run.CustomRules.SpecialModeId == ESpecialModeId.BossRush;
        Guid symResolveSid = tourneyLobby?.TournamentSessionId ?? Guid.Empty;
        bool isSymmetricHumanPvp = isPvp
            && tourneyLobby != null
            && symResolveSid != Guid.Empty
            && tourneyAssignment != null
            && !tourneyAssignment.OpponentIsBot
            && lockedOppBoard != null
            && selfLockedBoard != null
            && _pvpCoordinator != null
            && !string.IsNullOrWhiteSpace(_run.AccountId);

        int? endlessGhostSourceDay = (isPvp && !isSymmetricHumanPvp)
            ? (usedPinnedGhost ? (int)_run.Day : _run.PendingPvpGhost?.EffectiveSourceDay)
            : null;
        IReadOnlyCollection<string>? nonSymP2HextechIds = !isSymmetricHumanPvp
            ? HextechAugmentCatalog.ExtractActiveIdsFromSkills(p2Core.Skills)
            : null;
        var combatModifiers = isDayStartMirrorBoss
            ? PlayerStateFactory.BuildMirrorBossCombatModifiers(
                _run.CustomRules,
                (int)_run.Day,
                customMutators: GetEffectiveCustomMutators(),
                p1HextechIds: _run.ActiveHextechIds,
                p2HextechIds: nonSymP2HextechIds)
            : CombatModifiers.FromRulesAndDay(
                _run.CustomRules,
                (int)_run.Day,
                isBossRush: isBossRush,
                isPve: !isPvp,
                bossRushWave: (int)_run.Day,
                isSymmetricHumanPvp: isSymmetricHumanPvp,
                endlessGhostSourceDay: endlessGhostSourceDay,
                customMutators: GetEffectiveCustomMutators(),
                activeHextechIds: _run.ActiveHextechIds,
                p2HextechIds: nonSymP2HextechIds);

        // V4 叠加奇境遭遇 CombatRules 与 H4 试用故障模块（TrialFaultModuleId 仅作用于当日终局战，战后自动清零）
        if (!isPvp && combatCoreEncTpl?.CombatRules != null)
        {
            combatModifiers = combatModifiers.WithEncounterCombatRules(combatCoreEncTpl.CombatRules);
        }
        if (!isPvp && !string.IsNullOrWhiteSpace(_run.TrialFaultModuleId))
        {
            combatModifiers = ApplyTrialFaultModuleToCombatModifiers(combatModifiers, _run.TrialFaultModuleId);
        }
        bool p1HasLagBurstRelic = p1Core.Hand.Cards.Any(c =>
            string.Equals(c.Template.Id, "wonderland-expeditions:item_lag_burst_box", StringComparison.OrdinalIgnoreCase));
        int effectiveOpeningLagBurstMs = Math.Max(
            combatCoreEncTpl?.CombatRules?.OpeningLagBurstMs ?? 0,
            Math.Max(combatModifiers.P1OpeningLagBurstMs, p1HasLagBurstRelic ? 1000 : 0));
        if (effectiveOpeningLagBurstMs > 0)
        {
            _run.OpeningLagBurstMs = effectiveOpeningLagBurstMs;
            if (_run.AddStageEffect("OpeningLagOverlay"))
                _run.VisualBindingsRevision++;
        }
        bool sandstormEnabled = (encTpl?.SandstormEnabled ?? true) && combatModifiers.SandstormEnabled;

        // P0-22（合流胶水 #4）：自定义模式钩子战前修正回调（异常隔离；同步 PvP 改在规范 (canonP1, canonP2) 与规范修正器上触发以确保双端严格对称）
        var combatModeHook = ResolveActiveGameModeHook();
        if (combatModeHook != null && !isSymmetricHumanPvp)
        {
            try
            {
                combatModeHook.OnCombatModifiersBuilt(combatModifiers, (int)_run.Day, isPvp);
                combatModeHook.OnCombatStarting(p1Core, p2Core, ref sandstormEnabled);
                AuraEngine.RecalculateAuras(p1Core, p2Core, RuleScope.OutOfCombat, (int)_run.Day, (int)_run.Hour, _repo);
                if (p1HasPocketFold)
                {
                    SyncHextechPocketFoldOutOfCombat(dirtyCardIds: null, flagTailSyncOnTargetSwitch: false);
                }
                _run.SyncAllEntriesFromCoreCardsAndDiff(_repo.GameMode.StandardPrices, oppEntries, emitSyntheticRefreshEvent: false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RunEngine] IGameModeHook({combatModeHook.ModeId}).OnCombat* failed: {ex.Message}");
            }
        }

        // P1-05：在 CombatSimulator.Simulate 之前先快照对手开战初值（避免模拟过程中修改 p2Core.Attributes 污染开战快照）
        _combatTransientCustomCardIds.Clear();
        var p2InitialAttributes = new Dictionary<string, double>(p2Core.Attributes, StringComparer.OrdinalIgnoreCase);

        CombatResult result;
        CombatSim? prebuiltSymmetricSim = null;
        PlayerState? reportSimP1 = null;
        PlayerState? reportSimP2 = null;
        CombatMetricsSummary? prebuiltReportMetricsSummary = null;
        bool selfIsCanonicalP1 = true;
        bool win;
        bool isSyncDraw = false;
        const string SyncDrawWinnerSentinel = "__draw__";

        if (isSymmetricHumanPvp)
        {
            // P0-40：锦标赛真人同步 PvP 绝对对称管线：
            // 1) 统一大小写归一化账号键决定规范顺序（消除 Ordinal vs OrdinalIgnoreCase 反转冲突）；
            // 2) 双端严格从不可变 LockedPvpBoard.RunSnapshotJson 重建 (canonP1, canonP2)，固定 PlayerId = "player" / "opponent"；
            // 3) 先对双端完成 EnsureUniqueCardIds 再构建双向映射表 p1ToP2CardIdMap；
            // 4) 仅跑唯一规范模拟 + FlipPerspective 生成镜像动画并写入 CachedCombatSimForP1/P2；
            // 5) 后手方命中缓存零重复生成动画，并用同一对不可变锁板跑轻量无时间轴规范模拟提取 permSync，战后仍回写至活局 p1Core！
            string selfNormKey = NormalizeAccountIdKey(_run.AccountId);
            string oppNormKey = NormalizeAccountIdKey(tourneyAssignment!.OpponentAccountId);
            selfIsCanonicalP1 = StringComparer.OrdinalIgnoreCase.Compare(selfNormKey, oppNormKey) <= 0;

            string canonicalP1Id = selfIsCanonicalP1 ? _run.AccountId : tourneyAssignment.OpponentAccountId;
            string canonicalP2Id = selfIsCanonicalP1 ? tourneyAssignment.OpponentAccountId : _run.AccountId;
            LockedPvpBoard canonP1Board = selfIsCanonicalP1 ? selfLockedBoard! : lockedOppBoard!;
            LockedPvpBoard canonP2Board = selfIsCanonicalP1 ? lockedOppBoard! : selfLockedBoard!;

            var canonP1 = BuildPlayerStateFromLockedBoard(
                canonP1Board,
                simPlayerId: "player",
                cardIdPrefix: "",
                out var canonP1Entries,
                out var canonP1CoreMap);
            var canonP2 = BuildPlayerStateFromLockedBoard(
                canonP2Board,
                simPlayerId: "opponent",
                cardIdPrefix: "opp_",
                out var canonP2Entries,
                out var canonP2CoreMap);

            // 先对双端完成唯一 ID 保障，再构建双射映射表 p1ToP2CardIdMap（战中新生成未在表内 ID 将由 FlipPerspective 原样透传）
            EnsureUniquePlayerCardIds(canonP1, "p1");
            EnsureUniquePlayerCardIds(canonP2, "opp");
            AuraEngine.RecalculateAuras(canonP1, canonP2, RuleScope.OutOfCombat, (int)_run.Day, (int)_run.Hour, _repo);
            RefreshBoardEntriesAndMapFromPlayer(canonP1, ECombatantId.Player, canonP1Entries, canonP1CoreMap);
            RefreshBoardEntriesAndMapFromPlayer(canonP2, ECombatantId.Opponent, canonP2Entries, canonP2CoreMap);
            reportSimP1 = canonP1;
            reportSimP2 = canonP2;
            var p1ToP2CardIdMap = BuildSymmetricCardIdRemap(canonP1, canonP2);

            // P0-1 + P0-40：锦标赛同步真人 PvP 严格从不可变双端锁板 (canonP1Board, canonP2Board) 构造唯一规范 CombatModifiers，
            // 确保双方各自海克斯严格绑定到对应的 P1 / P2 侧，无论谁先结算、缓存命中或服务重启重跑，双端模拟结果 100% 镜像对称。
            var canonP1HexIds = ResolveHextechIdsFromLockedBoard(canonP1Board, canonP1);
            var canonP2HexIds = ResolveHextechIdsFromLockedBoard(canonP2Board, canonP2);
            var symmetricCombatModifiers = CombatModifiers.FromRulesAndDay(
                _run.CustomRules,
                (int)_run.Day,
                isBossRush: isBossRush,
                isPve: false,
                bossRushWave: (int)_run.Day,
                isSymmetricHumanPvp: true,
                endlessGhostSourceDay: null,
                customMutators: GetEffectiveCustomMutators(),
                activeHextechIds: canonP1HexIds,
                p2HextechIds: canonP2HexIds);
            bool symmetricSandstormEnabled = (encTpl?.SandstormEnabled ?? true) && symmetricCombatModifiers.SandstormEnabled;
            if (combatModeHook != null)
            {
                try
                {
                    combatModeHook.OnCombatModifiersBuilt(symmetricCombatModifiers, (int)_run.Day, isPvp: true);
                    combatModeHook.OnCombatStarting(canonP1, canonP2, ref symmetricSandstormEnabled);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RunEngine] IGameModeHook({combatModeHook.ModeId}).OnCombat* (symmetric) failed: {ex.Message}");
                }
            }

            static CombatSim? TryReadCachedCombatSim(byte[]? cachedBytes)
            {
                if (cachedBytes == null || cachedBytes.Length == 0) return null;
                try
                {
                    if (BazaarServer.Protocol.Codec.ReadMessage(cachedBytes) is NetMessageCombatSim msg)
                        return msg.Data;
                }
                catch { }
                return null;
            }

            var resolved = _pvpCoordinator!.TryGetResolvedMatch(
                symResolveSid,
                _run.Day,
                _run.AccountId,
                tourneyAssignment.OpponentAccountId);

            if (resolved != null)
            {
                int authSeed = resolved.BattleSeed != 0 ? resolved.BattleSeed : combatSeed;
                byte[]? cachedBytes = selfIsCanonicalP1 ? resolved.CachedCombatSimForP1 : resolved.CachedCombatSimForP2;
                prebuiltSymmetricSim = TryReadCachedCombatSim(cachedBytes);

                if (prebuiltSymmetricSim != null)
                {
                    // 后手命中缓存：使用完全相同的双端不可变锁板 (canonP1, canonP2) + 规范 symmetricCombatModifiers + authSeed 跑轻量规范模拟仅提取 permSync / TemporaryTransforms / PostCombatOps，
                    // 并顺手挂接零分配 CombatMetricsSink 采集每日复盘摘要（严格零二次模拟）
                    bool collectCachedReport = _db != null && !_run.IsSandboxRun && _run.CustomRules.SpecialModeId != ESpecialModeId.SandboxLab;
                    var cachedReportSink = collectCachedReport ? new CombatMetricsSink(trackCardAndEdgeDetails: true) : null;
                    result = CombatSimulator.Simulate(
                        _repo,
                        canonP1,
                        canonP2,
                        seed: authSeed,
                        combatType: "PVP",
                        recordTimeline: false,
                        recordEvents: false,
                        syncPermanentChanges: false,
                        modifiers: symmetricCombatModifiers,
                        sandstormEnabled: symmetricSandstormEnabled,
                        mechanicDefinitionsOverride: _modRuntimeContext?.MechanicsById,
                        pipelineInterceptorsOverride: _modRuntimeContext?.PipelineInterceptors,
                        metricsSink: cachedReportSink);
                    if (cachedReportSink != null)
                        prebuiltReportMetricsSummary = cachedReportSink.BuildSummary(canonP1, canonP2);
                }
                else
                {
                    // 服务重启 DB 回源缓存为空：按双端不可变锁板 + 规范 symmetricCombatModifiers + authSeed + 规范序确定性重跑并精确镜像
                    result = CombatSimulator.Simulate(
                        _repo,
                        canonP1,
                        canonP2,
                        seed: authSeed,
                        combatType: "PVP",
                        recordTimeline: true,
                        recordEvents: true,
                        syncPermanentChanges: false,
                        modifiers: symmetricCombatModifiers,
                        sandstormEnabled: symmetricSandstormEnabled,
                        timelineSampleIntervalMs: CombatSimConverter.FrameStepMs,
                        mechanicDefinitionsOverride: _modRuntimeContext?.MechanicsById,
                        pipelineInterceptorsOverride: _modRuntimeContext?.PipelineInterceptors);

                    bool resolvedIsDraw = string.IsNullOrEmpty(resolved.WinnerAccountId)
                        || string.Equals(resolved.WinnerAccountId, SyncDrawWinnerSentinel, StringComparison.OrdinalIgnoreCase);
                    var simForP1 = CombatSimConverter.ToCombatSim(
                        result, _repo, canonP1CoreMap, canonP2CoreMap, canonP1Entries, canonP2Entries,
                        pveGoldReceived: 0,
                        pveXpReceived: 0,
                        isDrawOverride: resolvedIsDraw,
                        resolveWireTemplateGuid: ResolveCombatWireTemplateGuid,
                        onRuntimeCardTransformed: OnCombatRuntimeCardTransformed);
                    prebuiltSymmetricSim = selfIsCanonicalP1
                        ? simForP1
                        : CombatSimConverter.FlipPerspective(simForP1, p1ToP2CardIdMap);
                }
            }
            else
            {
                // 先手方首次结算：唯一规范模拟 + 一次性生成双端严格镜像动画并随裁决写入缓存
                result = CombatSimulator.Simulate(
                    _repo,
                    canonP1,
                    canonP2,
                    seed: combatSeed,
                    combatType: "PVP",
                    recordTimeline: true,
                    recordEvents: true,
                    syncPermanentChanges: false,
                    modifiers: symmetricCombatModifiers,
                    sandstormEnabled: symmetricSandstormEnabled,
                    timelineSampleIntervalMs: CombatSimConverter.FrameStepMs,
                    mechanicDefinitionsOverride: _modRuntimeContext?.MechanicsById,
                    pipelineInterceptorsOverride: _modRuntimeContext?.PipelineInterceptors);

                bool canonicalIsDraw = result.IsDraw
                    || (result.Player1RemainingHp <= 0 && result.Player2RemainingHp <= 0)
                    || (result.Player1RemainingHp > 0 && result.Player2RemainingHp > 0);
                bool canonicalP1Won = !canonicalIsDraw &&
                    string.Equals(result.WinnerPlayerId, "player", StringComparison.OrdinalIgnoreCase);

                var simForP1 = CombatSimConverter.ToCombatSim(
                    result, _repo, canonP1CoreMap, canonP2CoreMap, canonP1Entries, canonP2Entries,
                    pveGoldReceived: 0,
                    pveXpReceived: 0,
                    isDrawOverride: canonicalIsDraw,
                    resolveWireTemplateGuid: ResolveCombatWireTemplateGuid,
                    onRuntimeCardTransformed: OnCombatRuntimeCardTransformed);
                var simForP2 = CombatSimConverter.FlipPerspective(simForP1, p1ToP2CardIdMap);

                byte[] bytesForP1 = BazaarServer.Protocol.Codec.WriteMessage(new NetMessageCombatSim(simForP1));
                byte[] bytesForP2 = BazaarServer.Protocol.Codec.WriteMessage(new NetMessageCombatSim(simForP2));

                string winnerId = canonicalIsDraw ? SyncDrawWinnerSentinel : (canonicalP1Won ? canonicalP1Id : canonicalP2Id);
                string loserId = canonicalIsDraw ? SyncDrawWinnerSentinel : (canonicalP1Won ? canonicalP2Id : canonicalP1Id);

                var proposed = new SymmetricHumanPvpOutcome(
                    WinnerAccountId: winnerId,
                    LoserAccountId: loserId,
                    BattleSeed: combatSeed,
                    LoserPrestigeDamage: canonicalIsDraw ? 0 : (int)_run.Day,
                    ReplayId: $"pvp_{symResolveSid:N}_d{_run.Day}_{combatSeed}",
                    CachedCombatSimForP1: bytesForP1,
                    CachedCombatSimForP2: bytesForP2);
                resolved = _pvpCoordinator.RecordOrGetResolvedMatch(
                    symResolveSid,
                    _run.Day,
                    _run.AccountId,
                    tourneyAssignment.OpponentAccountId,
                    proposed);

                byte[]? authoritativeBytes = selfIsCanonicalP1 ? resolved.CachedCombatSimForP1 : resolved.CachedCombatSimForP2;
                prebuiltSymmetricSim = TryReadCachedCombatSim(authoritativeBytes)
                    ?? (selfIsCanonicalP1 ? simForP1 : simForP2);
            }

            isSyncDraw = string.IsNullOrEmpty(resolved.WinnerAccountId)
                || string.Equals(resolved.WinnerAccountId, SyncDrawWinnerSentinel, StringComparison.OrdinalIgnoreCase);
            win = !isSyncDraw && string.Equals(resolved.WinnerAccountId, _run.AccountId, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // W1-A P0-17 接缝：透传局级不可变 ModRuntimeContext，彻底切断向全局静态 ModRuntimeHooks 串台回退
            result = CombatSimulator.Simulate(
                _repo,
                p1Core,
                p2Core,
                seed: combatSeed,
                combatType: isPvp ? "PVP" : "PVE",
                recordTimeline: true,
                recordEvents: true,
                syncPermanentChanges: false,
                modifiers: combatModifiers,
                sandstormEnabled: sandstormEnabled,
                timelineSampleIntervalMs: CombatSimConverter.FrameStepMs,
                mechanicDefinitionsOverride: _modRuntimeContext?.MechanicsById,
                pipelineInterceptorsOverride: _modRuntimeContext?.PipelineInterceptors);

            win = string.Equals(result.WinnerPlayerId, "player", StringComparison.OrdinalIgnoreCase);
        }

        // Layer 2 黑匣子 v2：自动落盘 CombatCheckpoint（复用 RunSnapshotSerializer DTO 防漏字段）
        BazaarServer.Diagnostics.FlightRecorderService.Current?.RecordCombatCheckpoint(
            _run,
            result,
            isPvp ? "PVP" : (_run.CurrentEncounterId ?? "PVE"),
            isPvp,
            combatSeed);

        // 4. 预先计算 PvE 胜负金币/经验，供 CombatSimConverter 生成血条刻度与跳币/飞经验事件
        //    V13.1 问题 #1 权威对齐（Wiki / Mobalytics）：
        //    - Hour 6 PvP 战斗本身给 0 战斗 XP 与 0 战斗金币（严禁再读取 DB 占位残留 RewardCombatXp=3 白送 3 XP！），
        //      保留小时门控未置位，交由战后 AdvanceHourOrDay 跨日推进时自然发放 +1 小时 XP（标准一天总计精确 8 XP，打钻/传怪 9 XP）；
        //    - Hour 3 PvE 野怪战斗发放 RewardCombatXp（铜/银/金=3 XP，钻/传=4 XP）并同步关闭小时双门控，绝不额外叠加 +1 小时 XP。
        int goldGain;
        int xpGain;
        int pveGoldForSim = 0;
        int pveXpForSim = 0;
        int pveGoldPoolForSim = 0;
        int pveXpPoolForSim = 0;

        if (isPvp)
        {
            goldGain = 0;
            xpGain = 0;
        }
        else
        {
            _run.GainedHourXpThisHour = true;
            _run.GainedAdvanceHourXpThisHour = true;

            // 战败掉血比例必须基于真实战中最大血量（优先 Timeline[0].P2MaxHp，兜底 p2Core.HealthMax），
            // 根治无尽/全员迷你/Boss 车轮战等血量放大模式下 Math.Clamp 把 damageRatio 钳成 0 的缺陷。
            int actualMonsterMaxHp = result.Timeline.Count > 0 && result.Timeline[0].P2MaxHp > 0
                ? result.Timeline[0].P2MaxHp
                : Math.Max(1, p2Core.HealthMax);
            int monsterRemHp = Math.Clamp(result.Player2RemainingHp, 0, actualMonsterMaxHp);
            int baseCombatGold = Math.Max(0, encTpl?.RewardCombatGold ?? 3);
            int baseCombatXp = Math.Max(0, encTpl?.RewardCombatXp ?? 3);
            pveGoldPoolForSim = baseCombatGold;
            pveXpPoolForSim = baseCombatXp;

            if (win)
            {
                int victoryGold = encTpl?.RewardVictory?.GoldReward ?? encTpl?.RewardVictoryGold ?? 0;
                goldGain = baseCombatGold + victoryGold;
                xpGain = baseCombatXp;

                if (isBossRush)
                {
                    var waveCfg = BossRushCatalog.GetWave((int)_run.Day);
                    _run.BossRushWavesCleared++;
                    goldGain += waveCfg.BonusGoldReward;
                    xpGain += waveCfg.BonusXpReward;
                }
                // #23 银·以战养战：击败 Hour 3 最右高难槽、下山金/钻/传说野怪或神庙/探险 Boss 额外 +8 金 +2 经验
                if (_run.ActiveHextechIds.Contains("hex_s_war_forged", StringComparer.OrdinalIgnoreCase) &&
                    IsWarForgedHighDifficultyMonster(encTpl, isBossRush))
                {
                    goldGain += 8;
                    xpGain += 2;
                }
                pveGoldForSim = baseCombatGold;
                pveXpForSim = baseCombatXp;
            }
            else
            {
                int defeatGoldBonus = encTpl?.RewardDefeat?.GoldReward ?? encTpl?.RewardDefeatGold ?? 0;
                int defeatXpBonus = encTpl?.RewardDefeat?.ExperienceReward ?? encTpl?.RewardDefeatXp ?? 0;
                var defeatRewards = ShopEngine.CalculateMonsterDefeatRewards(
                    actualMonsterMaxHp,
                    monsterRemHp,
                    baseCombatGold,
                    baseCombatXp,
                    defeatGoldBonus,
                    defeatXpBonus);
                goldGain = defeatRewards.GoldAwarded;
                xpGain = defeatRewards.XpAwarded;
                pveGoldForSim = Math.Clamp(defeatRewards.GoldAwarded - defeatGoldBonus, 0, baseCombatGold);
                pveXpForSim = Math.Clamp(defeatRewards.XpAwarded - defeatXpBonus, 0, baseCombatXp);
            }
            if (_run.CustomRules.HasMutator(MutatorCatalog.DoubleEconomy))
            {
                goldGain *= 2;
            }
            _run.LastSelectedMonsterWasHighDifficulty = false;
        }

        // 5. 构造第 1 条消息：SpawnMessage（必须带 Combat/PVPCombat 状态 + 敌方初始血量 + 敌方盘面卡）
        ERunState combatState = isPvp ? ERunState.PVPCombat : ERunState.Combat;
        _run.State = combatState;
        _run.CurrentPvpOpponent = pvpInfo;
        _run.OpponentHero = pvpInfo?.Hero ?? EHero.Common;
        _run.OpponentAttributes = RunState.CreateDefaultCombatantAttributes(
            p2Core.HealthMax, p2Core.HealthMax,
            prestige: pvpInfo?.Prestige ?? 20,
            level: p2Core.Level,
            gold: oppGold,
            income: oppIncome);
        // P1-05：完整同步野怪/对手开战前 p2InitialAttributes 至 _run.OpponentAttributes（覆盖 HealthRegen / Income / RageMax / EnragedDurationMax / TempoGainCooldownMax / Custom_* 等稀有属性），
        // 解决 CombatSimConverter 帧间差分发送导致开战恒定属性整场不显示的缺陷，同时保留 Health = HealthMax。
        foreach (var (attrKey, attrVal) in p2InitialAttributes)
        {
            if (string.Equals(attrKey, "Health", StringComparison.OrdinalIgnoreCase))
                continue;
            if (Enum.TryParse<EPlayerAttributeType>(attrKey, ignoreCase: true, out var attrEnum))
            {
                _run.OpponentAttributes[attrEnum] = (int)Math.Round(attrVal);
            }
        }
        _run.OpponentAttributes[EPlayerAttributeType.HealthMax] = p2Core.HealthMax;
        _run.OpponentAttributes[EPlayerAttributeType.Health] = p2Core.HealthMax;

        // P1-03（RC-COMBAT-SPAWN-HP-MULT-MISSING）+ Wave 4A #5：
        // 优先以 Timeline[0] 扣除 TimeMs==0 瞬发事件后的开战初值（经 DailyChallenge titan_vitality ×2.5 / glass_cannon / EndlessTower / Mod 倍率缩放）
        // 同步双方 Health / HealthMax 与静态上限（RageMax / EnragedDurationMax / TempoGainCooldownMax），
        // 其中玩家侧仅覆写 CombatSpawnSim 快照，严禁污染 _run.PlayerAttributes / BasePlayerAttributes（确保战后回店还原局外原值）。
        bool flipTimelinePerspective = isSymmetricHumanPvp && !selfIsCanonicalP1;
        int? combatSpawnPlayerMaxHp = null;
        int? combatSpawnPlayerHp = null;
        if (result.Timeline.Count > 0)
        {
            var initialBaseline = CombatSimConverter.CreateInitialPlayerBaseline(result.Timeline[0], result.Events);
            int selfInitMaxHp = flipTimelinePerspective ? initialBaseline.P2MaxHp : initialBaseline.P1MaxHp;
            int selfInitHp = flipTimelinePerspective ? initialBaseline.P2Hp : initialBaseline.P1Hp;
            int oppInitMaxHp = flipTimelinePerspective ? initialBaseline.P1MaxHp : initialBaseline.P2MaxHp;
            int oppInitHp = flipTimelinePerspective ? initialBaseline.P1Hp : initialBaseline.P2Hp;
            int oppInitShield = flipTimelinePerspective ? initialBaseline.P1Shield : initialBaseline.P2Shield;
            int oppInitBurn = flipTimelinePerspective ? initialBaseline.P1Burn : initialBaseline.P2Burn;
            int oppInitPoison = flipTimelinePerspective ? initialBaseline.P1Poison : initialBaseline.P2Poison;
            int oppInitRegen = flipTimelinePerspective ? initialBaseline.P1Regen : initialBaseline.P2Regen;
            int oppInitPdr = flipTimelinePerspective ? initialBaseline.P1PercentDamageReduction : initialBaseline.P2PercentDamageReduction;
            int oppInitRageMax = flipTimelinePerspective ? initialBaseline.P1RageMax : initialBaseline.P2RageMax;
            int oppInitEnragedDurMax = flipTimelinePerspective ? initialBaseline.P1EnragedDurationMax : initialBaseline.P2EnragedDurationMax;
            int oppInitTempoCdMax = flipTimelinePerspective ? initialBaseline.P1TempoGainCooldownMax : initialBaseline.P2TempoGainCooldownMax;

            if (oppInitMaxHp > 0)
            {
                _run.OpponentAttributes[EPlayerAttributeType.HealthMax] = oppInitMaxHp;
                _run.OpponentAttributes[EPlayerAttributeType.Health] = oppInitHp > 0
                    ? Math.Min(oppInitHp, oppInitMaxHp)
                    : oppInitMaxHp;
            }
            if (oppInitShield > 0)
                _run.OpponentAttributes[EPlayerAttributeType.Shield] = oppInitShield;
            if (oppInitBurn > 0)
                _run.OpponentAttributes[EPlayerAttributeType.Burn] = oppInitBurn;
            if (oppInitPoison > 0)
                _run.OpponentAttributes[EPlayerAttributeType.Poison] = oppInitPoison;
            if (oppInitRegen > 0)
                _run.OpponentAttributes[EPlayerAttributeType.HealthRegen] = oppInitRegen;
            if (oppInitPdr > 0)
                _run.OpponentAttributes[EPlayerAttributeType.PercentDamageReduction] = oppInitPdr;
            if (selfInitMaxHp > 0)
            {
                combatSpawnPlayerMaxHp = selfInitMaxHp;
                combatSpawnPlayerHp = selfInitHp > 0
                    ? Math.Min(selfInitHp, selfInitMaxHp)
                    : selfInitMaxHp;
            }

            _run.OpponentAttributes[EPlayerAttributeType.RageMax] = oppInitRageMax;
            if (oppInitEnragedDurMax > 0)
                _run.OpponentAttributes[EPlayerAttributeType.EnragedDurationMax] = oppInitEnragedDurMax;
            if (oppInitTempoCdMax > 0)
                _run.OpponentAttributes[EPlayerAttributeType.TempoGainCooldownMax] = oppInitTempoCdMax;
        }

        var spawnEvents = new List<IGameSimEvent>(o.Events);
        o.Events.Clear();
        spawnEvents.Add(new GameSimEventPlayerInitialized
        {
            CombatantId = ECombatantId.Opponent,
            Hero = pvpInfo?.Hero ?? EHero.Common,
        });
        spawnEvents.Add(new GameSimEventStateTransitioned(combatState, _run.CurrentEncounterId));
        foreach (var oe in oppEntries)
        {
            spawnEvents.Add(new GameSimEventCardSpawned(
                oe.InstanceId,
                oe.TemplateId.ToString(),
                oe.Type,
                ECombatantId.Opponent,
                oe.Section,
                oe.Socket));
        }
        RunState.CardEntry? p1PhantomEntry = null;
        if (p1MirrorPhantom != null)
        {
            p1PhantomEntry = CreateTransientPlayerPhantomEntry(p1MirrorPhantom);
            spawnEvents.Add(new GameSimEventCardSpawned(
                p1PhantomEntry.InstanceId,
                p1PhantomEntry.TemplateId.ToString(),
                p1PhantomEntry.Type,
                ECombatantId.Player,
                p1PhantomEntry.Section,
                p1PhantomEntry.Socket));
        }
        var extraSpawnCards = p1PhantomEntry != null
            ? oppEntries.Concat(new[] { p1PhantomEntry }).ToList()
            : oppEntries;
        o.CombatSpawnSim = _run.BuildFullGameSim(spawnEvents, extraSpawnCards, pvpInfo);
        if (combatSpawnPlayerMaxHp is int scaledPlayerMaxHp && scaledPlayerMaxHp > 0 && o.CombatSpawnSim.Player?.Attributes != null)
        {
            o.CombatSpawnSim.Player.Attributes[EPlayerAttributeType.HealthMax] = scaledPlayerMaxHp;
            o.CombatSpawnSim.Player.Attributes[EPlayerAttributeType.Health] = combatSpawnPlayerHp ?? scaledPlayerMaxHp;
        }

        // 6. 构造第 2 条消息：CombatSim（同步真人 PvP 复用唯一规范模拟与严格镜像缓存；其余战斗常规转换）
        if (prebuiltSymmetricSim != null)
        {
            o.Combat = prebuiltSymmetricSim;
        }
        else
        {
            var p1BoardEntries = _run.Cards.Values
                .Where(c => c.Owner == ECombatantId.Player &&
                            c.Type is ECardType.Item or ECardType.Skill or ECardType.SocketEffect)
                .ToList();
            if (p1PhantomEntry != null)
                p1BoardEntries.Add(p1PhantomEntry);
            var p1ByInst = BuildSafeCoreCardMap(p1BoardEntries, "p1");
            var p2ByInst = BuildSafeCoreCardMap(oppEntries, "p2");

            o.Combat = CombatSimConverter.ToCombatSim(
                result, _repo, p1ByInst, p2ByInst, p1BoardEntries, oppEntries,
                pveGoldReceived: pveGoldForSim,
                pveXpReceived: pveXpForSim,
                isDrawOverride: isSyncDraw ? true : null,
                resolveWireTemplateGuid: ResolveCombatWireTemplateGuid,
                onRuntimeCardTransformed: OnCombatRuntimeCardTransformed,
                pveGoldPool: pveGoldPoolForSim,
                pveXpPool: pveXpPoolForSim,
                openingLagBurstMs: effectiveOpeningLagBurstMs);
        }

        // 战报自动入库（沙盒对局除外）：持久化双方盘面摘要、真实 TournamentSessionId/P2AccountId/平局、自定义卡视觉绑定与压缩后 CombatSim MsgPack 载荷
        string? pvpLoadoutAccId = pvpInfo?.PlayerLoadout?.accountId;
        string? replayOppAccountId = (tourneyAssignment != null && !tourneyAssignment.OpponentIsBot)
            ? tourneyAssignment.OpponentAccountId
            : (!string.IsNullOrWhiteSpace(pvpLoadoutAccId) && !pvpLoadoutAccId.StartsWith("ghost_", StringComparison.OrdinalIgnoreCase)
                ? pvpLoadoutAccId
                : null);
        SaveCombatReplayIfEligible(
            isPvp: isPvp,
            win: win,
            combatSeed: combatSeed,
            result: result,
            p1Core: p1Core,
            p2Core: p2Core,
            pvpInfo: pvpInfo,
            lobbyId: tourneyLobby?.LobbyId,
            combatSim: o.Combat,
            isDraw: isSyncDraw,
            opponentAccountId: replayOppAccountId,
            oppEntries: oppEntries);

        // 整局离线交互式复盘书每日战后归档（严格零二次模拟，沙盒与竞技场严禁入库，必须在 ClearNonCombatOpponentState 之前完成快照）
        int? reportOppStartHp = _run.OpponentAttributes.TryGetValue(EPlayerAttributeType.HealthMax, out int oppSpawnMaxHp) && oppSpawnMaxHp > 0
            ? oppSpawnMaxHp
            : (int?)null;
        SaveRunDailyReportIfEligible(
            isPvp: isPvp,
            win: win,
            isDraw: isSyncDraw,
            result: result,
            prebuiltSummary: prebuiltReportMetricsSummary,
            simP1: reportSimP1 ?? p1Core,
            simP2: reportSimP2 ?? p2Core,
            selfCore: p1Core,
            oppCore: p2Core,
            playerIsSimSide2: isSymmetricHumanPvp && !selfIsCanonicalP1,
            pvpInfo: pvpInfo,
            encTpl: encTpl,
            monster: monster,
            playerHpStartOverride: combatSpawnPlayerMaxHp,
            opponentHpStartOverride: reportOppStartHp);

        Console.WriteLine(
            $"[RunEngine] CombatSim done: {(isSyncDraw ? "DRAW" : (win ? "WIN" : "LOSE"))} dur={result.DurationMs}ms " +
            $"frames={o.Combat.Frames.Count} p1RemHp={result.Player1RemainingHp}/{p1Core.HealthMax} " +
            $"p2RemHp={result.Player2RemainingHp}/{p2Core.HealthMax} pveGold={pveGoldForSim} pveXp={pveXpForSim}");

        // 7. 构造第 3 条消息：DespawnMessage（清理敌方临时卡 + 战斗永久成长回写 + 临时变形还原 + OnFightEnded + 奖励/战利品）
        string? boardBeforeDespawn = _run.CurrentBoardId;
        var despawnEvents = new List<IGameSimEvent>();
        foreach (var oe in oppEntries)
            despawnEvents.Add(new GameSimEventCardDisposed(oe.InstanceId, ECardDisposalReason.Cleared));
        if (p1PhantomEntry != null)
            despawnEvents.Add(new GameSimEventCardDisposed(p1PhantomEntry.InstanceId, ECardDisposalReason.Cleared));

        // 4.3 记录实际交手的 PvP 对手镜像（供蓝图导出与收藏）以及对手英雄历史（供后续天数防连碰同英雄），
        // 必须在 ClearNonCombatOpponentState 清空 PendingPvpGhost 之前落库
        if (isPvp)
        {
            string facedHeroName = pvpInfo != null && pvpInfo.Hero != EHero.Common
                ? pvpInfo.Hero.ToString()
                : (_run.PendingPvpGhost?.Hero ?? "");
            if (!string.IsNullOrWhiteSpace(facedHeroName))
            {
                _run.RecentPvpOpponentHeroes.Add(PvpGhostPool.ParseHero(facedHeroName).ToString());
                if (_run.RecentPvpOpponentHeroes.Count > 32)
                    _run.RecentPvpOpponentHeroes.RemoveRange(0, _run.RecentPvpOpponentHeroes.Count - 32);
            }
        }
        if (isPvp && !IsTournamentRun() && _run.PendingPvpGhost is { } faced)
        {
            if (!string.IsNullOrWhiteSpace(faced.BoardId))
            {
                _run.RecentPvpOpponentBoardIds.Add(faced.BoardId.Trim());
                if (_run.RecentPvpOpponentBoardIds.Count > 64)
                    _run.RecentPvpOpponentBoardIds.RemoveRange(0, _run.RecentPvpOpponentBoardIds.Count - 64);
            }
            if (DeferPostResponsePersistence && _db != null)
            {
                var dbRef = _db;
                string runIdSnap = _run.RunId;
                int daySnap = (int)_run.Day;
                var facedSnap = faced;
                EnqueueDeferredPostResponseAction(() =>
                {
                    try { dbRef.SaveRunGhost(runIdSnap, daySnap, "faced", facedSnap); } catch { }
                });
            }
            else
            {
                try { _db?.SaveRunGhost(_run.RunId, (int)_run.Day, "faced", faced); } catch { }
            }
        }

        // P1-09（RC-PVP-DESPAWN-OPP-HP-RESET）：
        // 战后清场同步清空 OpponentHero、CurrentPvpOpponent、PendingPvpGhost 与非战斗态对手实体属性，
        // 严禁再将 OpponentAttributes 重置为 100/100 下发至客户端引爆全英雄「最大生命值 -300~-4600」虚假飘字。
        _run.ClearNonCombatOpponentState();

        // V4 战后奇境状态收口：
        // 1) H4 试用故障模块仅作用于本场终局战，战后自动清零；
        // 2) 击败失控缝合体（PoolGhostAutoGraftTopTwo）授予缝合稳定器；
        // 3) 瞬态 1s 卡顿覆盖气泡在战后自动归零；
        // 4) 当日 PvP 结束瞬间自动解除手牌焊死锁链。
        bool stagePostCombatChanged = false;
        if (!isPvp && !string.IsNullOrWhiteSpace(_run.TrialFaultModuleId))
        {
            _run.TrialFaultModuleId = null;
            stagePostCombatChanged = true;
        }
        if (!isPvp && win && combatCoreEncTpl?.CombatRules?.PoolGhostAutoGraftTopTwo == true)
        {
            _run.GraftStabilizerOwned = true;
        }
        bool removedLagOverlay = _run.RemoveStageEffect("OpeningLagOverlay");
        if (_run.OpeningLagBurstMs > 0 || removedLagOverlay)
        {
            _run.OpeningLagBurstMs = 0;
            stagePostCombatChanged = true;
        }
        if (isPvp && (_run.IsHandLockedNow || _run.HandLockedUntilPvpDay.HasValue))
        {
            _run.ClearRealmStageState(clearHandLock: true);
            stagePostCombatChanged = false; // ClearRealmStageState 已自增 VisualBindingsRevision
        }
        if (stagePostCombatChanged)
        {
            _run.VisualBindingsRevision++;
        }

        // Bug-03（hex_p_mirror_cloner 幻镜复刻）：在永久同步与 OnFightEnded 之前先将玩家侧战时临时幻影从 p1Core 彻底摘除，
        // 严禁 hex_phantom_* 泄漏进 _run.Cards 或被战后触发器误扫。
        RemoveCombatTemporaryCardsFromPlayerCore(p1Core);

        // 7a. 战后永久状态回写（P0-40：严格传入持 _run.Cards[*].CoreCard 活引用的 p1Core；canonicalP2 走独立槽位并剥离 "opp_" 前缀）
        int custom9BeforeCombatSync = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0);
        bool syncAsCanonicalP2 = isSymmetricHumanPvp && !selfIsCanonicalP1;
        string selfSimPlayerId = syncAsCanonicalP2 ? "opponent" : "player";
        string? stripPrefix = syncAsCanonicalP2 ? "opp_" : null;
        var permSync = CombatSimulator.SyncPermanentChangesBack(
            result,
            p1Core,
            syncPlayer2: syncAsCanonicalP2,
            stripSimIdPrefix: stripPrefix);
        ApplyPostCombatPermanentSync(p1Core, permSync, despawnEvents);

        // 7a-0. P1-10 / P0-40 / BUG-D5MK：消费 TemporaryTransforms（含链式临时变形全链折叠与敌方临时变形清理），
        // 再对本次 CombatSim 全帧实际下发过的战中变形产物做零泄漏对账补齐 CardDisposed，彻底杜绝 Data.Entities 残留 Owner==null 幽灵卡。
        EmitPostCombatTemporaryTransformRevertsWithOwner(
            result.TemporaryTransforms,
            despawnEvents,
            o.DirtyCardIds,
            selfSimPlayerId: selfSimPlayerId,
            stripSimIdPrefix: stripPrefix);
        DisposeUnreclaimedCombatRuntimeCards(o.Combat, despawnEvents);

        // 7a-0b. #92 动态附魔还原：仅消费当前玩家侧的 TemporaryEnchantments（含敌方灵能扩散/实验车库施加的临时附魔），
        // 按需剥离 "opp_" 前缀并在 OnFightEnded 前发射 GameSimEventCardEnchanted(IsReverted=true) 还原客户端附魔文字与卡面光效
        EmitPostCombatTemporaryEnchantmentRevertsWithOwner(
            result.TemporaryEnchantments,
            despawnEvents,
            o.DirtyCardIds,
            selfSimPlayerId: selfSimPlayerId,
            stripSimIdPrefix: stripPrefix);

        // 7a-1. V14 / P0-40：开放自定义机制战后受控结转（按当前玩家侧归属校验与前缀剥离，绝不串改对手卡）
        ApplyPostCombatMechanicOps(p1Core, result.PostCombatOps, despawnEvents, stripSimIdPrefix: stripPrefix);

        // 7a-2. 记录官方 [PlayerAttributes] 战斗胜负追踪（Custom_5 总胜场 / Custom_6 总败场 / Custom_7 PvE 败 / Custom_8 PvP 败）
        // 并同步战中可能变更的 Gold / Custom_3 / Custom_9 到 p1Core，确保 OnFightEnded 光环重算读取最新值
        if (isSyncDraw)
        {
            // P1-55：同步 PvP 平局不计入胜场也不计入败场
        }
        else if (win)
        {
            _run.IncrementPlayerAttribute(EPlayerAttributeType.Custom_5, 1);
            p1Core.Attributes["Custom_5"] = _run.BasePlayerAttributes.GetValueOrDefault(
                "Custom_5", _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_5, 0));
        }
        else
        {
            _run.IncrementPlayerAttribute(EPlayerAttributeType.Custom_6, 1);
            p1Core.Attributes["Custom_6"] = _run.BasePlayerAttributes.GetValueOrDefault(
                "Custom_6", _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_6, 0));
            EPlayerAttributeType splitLossAttr = isPvp ? EPlayerAttributeType.Custom_8 : EPlayerAttributeType.Custom_7;
            _run.IncrementPlayerAttribute(splitLossAttr, 1);
            string splitLossKey = splitLossAttr.ToString();
            p1Core.Attributes[splitLossKey] = _run.BasePlayerAttributes.GetValueOrDefault(
                splitLossKey, _run.PlayerAttributes.GetValueOrDefault(splitLossAttr, 0));
        }
        // SA-03：改为基于 BasePlayerAttributes 同步 Gold / Custom_3 / Custom_9（避免有效展示层/光环烘烤污染基础层），
        // 并在派发 OnFightEnded 前刷新 CoreBuildBaseSnapshots[p1Core]，消除战中永久增量在战后重复累加。
        p1Core.Attributes["Gold"] = _run.BasePlayerAttributes.GetValueOrDefault(
            "Gold", _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0));
        p1Core.Attributes["Custom_3"] = _run.BasePlayerAttributes.GetValueOrDefault(
            "Custom_3", _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_3, 0));
        p1Core.Attributes["Custom_9"] = _run.BasePlayerAttributes.GetValueOrDefault(
            "Custom_9", _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0));
        _run.RefreshCoreBuildBaseSnapshot(p1Core);
        int custom9AfterCombatSync = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0);
        if (custom9AfterCombatSync != custom9BeforeCombatSync)
        {
            DispatchPlayerAttributeChanged("Custom_9", custom9BeforeCombatSync, custom9AfterCombatSync, despawnEvents);
            p1Core.Attributes["Custom_9"] = _run.BasePlayerAttributes.GetValueOrDefault(
                "Custom_9", _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0));
            _run.RefreshCoreBuildBaseSnapshot(p1Core);
        }

        // 7b. 派发 TTriggerOnFightEnded（必须传入 opponent: p2Core，使 Langxian 等含 TargetMode="Opponent" 条件的卡生效；
        // #6391 根治：PvE 战斗同时传入本场击败的野怪遭遇卡实例 encounterCard，使 Monster Tracker 等按 TriggerSource 品阶判定的技能正常生效）
        CardInstance? foughtEncounterCard = null;
        if (!isPvp)
        {
            if (!string.IsNullOrWhiteSpace(_run.ActiveEncounterCardInstanceId)
                && _run.Cards.TryGetValue(_run.ActiveEncounterCardInstanceId, out var activeEncEntry))
            {
                if (activeEncEntry.CoreCard != null)
                {
                    foughtEncounterCard = activeEncEntry.CoreCard;
                }
                else if (combatCoreEncTpl != null)
                {
                    CardTier? encTier = Enum.TryParse<CardTier>(activeEncEntry.Tier.ToString(), ignoreCase: true, out var parsedTier)
                        ? parsedTier
                        : null;
                    foughtEncounterCard = new CardInstance(
                        combatCoreEncTpl,
                        tierOverride: encTier,
                        instanceId: activeEncEntry.InstanceId);
                }
            }
            else if (combatCoreEncTpl != null)
            {
                foughtEncounterCard = new CardInstance(combatCoreEncTpl);
            }
        }
        string fightOutcomeStr = isSyncDraw ? "Draw" : (win ? "Win" : "Lose");
        var fightEndedBatch = OutOfCombatController.OnFightEnded(
            p1Core,
            combatType: isPvp ? "PVP" : "PVE",
            combatOutcome: fightOutcomeStr,
            _repo,
            _rng,
            opponent: p2Core,
            encounterCard: foughtEncounterCard);
        ApplyOutOfCombatBatchWithDirty(p1Core, fightEndedBatch, despawnEvents, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds, xpType: EExperienceType.Combat);
        if (custom9AfterCombatSync != custom9BeforeCombatSync)
        {
            RecalculateAurasAndSyncBoard(despawnEvents, o.DirtyCardIds);
        }
        RecordChallengeFightEnded(isPvp, fightOutcomeStr);

        // 7b-2. 清除战斗临时状态（Freeze/Slow/Haste/Flying/Heated/Chilled/CombatAdd），并登记战后首帧显式归零下发
        ClearPostCombatTransientStatusAndSync(despawnEvents, o.DirtyCardIds);

        // 7b-3. 海克斯「赏金契约」：每赢得 1 场 PvE 或 PvP 战斗额外发放赏金金币
        if (win && !isSyncDraw && _run.ActiveHextechIds.Count > 0)
        {
            int bountyGold = HextechAugmentCatalog.ResolveSummary(_run.ActiveHextechIds).CombatWinBonusGold;
            if (bountyGold > 0)
            {
                MutatePlayerGold(bountyGold, despawnEvents, trackCustom3OnGain: true);
            }
        }

        // 7c. 结算胜负、Fates（Scheme A 1-声望 AI Bot 锁血）与本场金币/经验
        // #80 & P1-36：锦标赛达到 Day 25 硬上限（isPvp && Day >= maxAllowedDay）时直接跳过 Fates 复活走安全帽完赛，
        // 绝不同时出现“声望复活为 1 + 当帧 CrownDefeat”矛盾；标准非锦标赛局保持 P1-36 首次濒死 Fates 复活豁免。
        int hardMaxDay = _run.IsSandboxRun ? 99 : 25;
        bool suppressFatesForTournamentDayCap = IsTournamentRun() && isPvp && (int)_run.Day >= hardMaxDay;
        bool triggeredFates = false;
        if (isPvp)
        {
            // P0-16：权威记录本局已完成 PvP 结算的最高天数（覆盖胜/负/同步 PvP 平局及触发 Fates 复活前）
            _run.LastCompletedPvpDay = Math.Max(_run.LastCompletedPvpDay, _run.Day);
            if (isSyncDraw)
            {
                // P1-55：同步 PvP 平局双方均不加胜负计数、不扣声望
            }
            else if (win)
            {
                _run.Victories++;
            }
            else
            {
                _run.Defeats++;
                int rawPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
                int loss;
                if (_run.CustomRules.IsEndlessEnabled && _run.Day >= 11)
                {
                    int maxPrestige = Math.Max(_mode.PrestigeMax, Math.Max(_run.CustomRules.StartingPrestige, rawPrestige));
                    loss = Math.Max(5, (int)Math.Floor(maxPrestige * 0.30));
                }
                else
                {
                    loss = (int)_run.Day;
                }
                int prestige = rawPrestige - loss;
                int clampedPrestige = Math.Max(0, prestige);

                if (!suppressFatesForTournamentDayCap && clampedPrestige <= _mode.FatesSpawnAtOrBelowPrestige && !_run.FatesUsed)
                {
                    // Scheme A：首次声望 <= 0（无论对手是 AI 还是真人），均触发 Fates 并设置 Prestige = 1
                    _run.FatesUsed = true;
                    clampedPrestige = Math.Max(1, _mode.FatesAfterPrestige);
                    triggeredFates = true;
                    Console.WriteLine($"[RunEngine] FATES triggered! Prestige set to {clampedPrestige}, template={_mode.FatesTemplateId}");
                }
                else if (!suppressFatesForTournamentDayCap && _run.FatesUsed && botPrestigeLock && !isRealHumanOpp && clampedPrestige <= 0)
                {
                    // Scheme A：Fates 已用过且对手为非致死 AI Bot 时，强制锁血 Prestige >= 1，绝不因 Bot 淘汰
                    clampedPrestige = 1;
                }

                int actualPrestigeDelta = clampedPrestige - rawPrestige;
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, clampedPrestige);
                despawnEvents.Add(new GameSimEventPlayerPrestigeChanged(actualPrestigeDelta));
            }
        }
        else if (!win && (_mode.PrestigeLossFromMonsters > 0 ||
                 (_run.CustomRules.SpecialModeId == ESpecialModeId.BossRush && !_run.CustomRules.BossRushIncludeMilestonePvp)))
        {
            // P2-04 & D6-P1-14：PvE 战败分支接入 PrestigeLossFromMonsters > 0 以及无里程碑 PvP 的 BossRush 败场扣声望，
            // 杜绝无 PvP 模式下 Boss 战败既不扣声望也不触发 Fates/淘汰的不死局。
            int pveLoss = _mode.PrestigeLossFromMonsters > 0
                ? _mode.PrestigeLossFromMonsters
                : Math.Max(1, (int)_run.Day);
            int rawPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
            int clampedPrestige = Math.Max(0, rawPrestige - pveLoss);
            int actualPrestigeDelta = clampedPrestige - rawPrestige;
            if (actualPrestigeDelta != 0)
            {
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, clampedPrestige);
                despawnEvents.Add(new GameSimEventPlayerPrestigeChanged(actualPrestigeDelta));
            }
        }

        // 兜底：即使在 OnFightEnded 等阶段将 Prestige 扣至 <= 0 且尚未使用过 Fates，同样触发一次 Last Chance；
        // 若处于已使用 Fates 的 AI Bot 非致死锁血保护期，则兜底锁血 Prestige = 1
        if (!triggeredFates && !suppressFatesForTournamentDayCap)
        {
            int curPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
            if (!_run.FatesUsed && curPrestige <= _mode.FatesSpawnAtOrBelowPrestige)
            {
                _run.FatesUsed = true;
                int rescued = Math.Max(1, _mode.FatesAfterPrestige);
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, rescued);
                despawnEvents.Add(new GameSimEventPlayerPrestigeChanged(rescued - curPrestige));
                triggeredFates = true;
                Console.WriteLine($"[RunEngine] FATES fallback triggered! Prestige {curPrestige} -> {rescued}");
            }
            else if (_run.FatesUsed && isPvp && botPrestigeLock && !isRealHumanOpp && curPrestige <= 0)
            {
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 1);
                despawnEvents.Add(new GameSimEventPlayerPrestigeChanged(1 - curPrestige));
            }
        }

        if (goldGain > 0)
        {
            MutatePlayerGold(goldGain, despawnEvents, trackCustom3OnGain: true);
            RecalculateAurasAndSyncBoard(despawnEvents);
        }
        if (xpGain > 0)
        {
            GrantExperienceToList(despawnEvents, xpGain, EExperienceType.Combat);
        }

        // D6-P1-16：同步真人 PvP 平局同样回调 RecordHumanMatchResolution（使用 "__draw__" 哨兵，避免匹配器缺失本轮交手记录）
        if (isPvp && tourneyLobby != null && !string.IsNullOrWhiteSpace(_run.AccountId) &&
            tourneyAssignment != null && !tourneyAssignment.OpponentIsBot)
        {
            string winnerId = isSyncDraw
                ? "__draw__"
                : (win ? _run.AccountId : tourneyAssignment.OpponentAccountId);
            int prestigeDmg = (isSyncDraw || win) ? 0 : (int)_run.Day;
            tourneyLobby.Matchmaker.RecordHumanMatchResolution(
                _run.Day,
                _run.AccountId,
                tourneyAssignment.OpponentAccountId,
                winnerId,
                prestigeDmg,
                tourneyAssignment.BattleSeed);
        }

        // 7d. 检查胜负终局条件（含 LastHumanStandingMode & D6-P1-14 BossRush 第 10 波里程碑 PvP 必须获胜）；P1-36：triggeredFates=true 时豁免当回合天数上限判负
        string fatesTemplateId = !string.IsNullOrWhiteSpace(_mode.FatesTemplateId)
            ? _mode.FatesTemplateId
            : "aef5e7d8-ea0b-4e7e-8f3d-6e7ba492fa10";
        bool ended = TryEndRunToEventsCore(despawnEvents, justFinishedPvp: isPvp, triggeredFates: triggeredFates, lastPvpWon: isPvp ? win : false);

        if (isPvp && tourneyLobby != null && !string.IsNullOrWhiteSpace(_run.AccountId))
        {
            _lobbies!.RecordRunProgress(tourneyLobby, _run.AccountId, _run);
        }

        if (!ended)
        {
            PlayerState mirrorOppCore = isSymmetricHumanPvp
                ? ((selfIsCanonicalP1 ? reportSimP2 : reportSimP1) ?? p2Core)
                : p2Core;
            BazaarServer.Data.MonsterTemplate? mirrorLootTemplate =
                isPvp && win && _run.CustomRules.MirrorLootEnabled
                    ? BuildMirrorLootTemplate(mirrorOppCore, pvpInfo?.Name)
                    : null;

            if (triggeredFates &&
                (_pool.IsAssetValid(fatesTemplateId) || _repo.GetCard(fatesTemplateId) != null))
            {
                // P1-36：若 PvE 胜利的同时因 OnFightEnded 触发 Fates，先把野怪战利品压入 SuspendedStates，
                // 让玩家先完成 Fates 复活，退出 Fates 后自动弹栈领取野怪战利品（二者皆不丢失）
                if (!isPvp && win)
                {
                    SuspendMonsterVictoryLootForFates(encTpl, p1Core);
                }
                else if (isPvp && win && mirrorLootTemplate != null)
                {
                    SuspendMirrorVictoryLootForFates(mirrorLootTemplate, p1Core);
                }
                else if (!isPvp && !win &&
                         (!string.IsNullOrEmpty(_run.ActiveReplacementSetId) || !string.IsNullOrEmpty(_run.ActiveExpeditionId)))
                {
                    // B36：神庙/探险战败若同时触发 Fates 濒死救援，必须对称清理替换集与棋盘覆盖，
                    // 防止离开 Fates 后仍被锁在探险棋盘或后续探险房间中卡死
                    _run.ClearActiveReplacementSet(clearHandLock: true);
                    ResetBoardOverrideIfNeeded(despawnEvents);
                }
                if (isPvp)
                {
                    ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
                }

                var fatesOutcome = new Outcome();
                TransitionToEncounterById(fatesTemplateId, fatesOutcome);
                despawnEvents.AddRange(fatesOutcome.Events);
            }
            else if (isPvp && win && mirrorLootTemplate != null)
            {
                // 夺舍镜像（MirrorLootEnabled）：击败 PvP 镜像对手后，将对手盘面合法物品与技能送入 Loot 货架（支持与 MonsterLootChooseOne 叠加，强制可离开防卡死）
                ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
                _run.CurrentEncounterId = null;
                _run.ParentEncounterTemplateId = null;
                _run.SelectionsMadeInCurrentContext = 0;
                _run.PendingClearExpeditionAfterLoot = false;

                var mirrorLootEvents = _shop.DealMonsterVictoryLoot(
                    combatEncounterTpl: null,
                    mirrorLootTemplate,
                    p1Core,
                    chooseOne: _run.CustomRules.MonsterLootChooseOne);

                if (_run.State == ERunState.Loot && _run.SelectionSet.Count > 0)
                {
                    if (!_run.SelectionRules.CanExit)
                    {
                        var safeLootRules = RunState.CloneRules(_run.SelectionRules);
                        safeLootRules.CanExit = true;
                        _run.SelectionRules = safeLootRules;
                    }
                    _run.PendingAdvanceDayAfterMirrorLoot = true;
                    despawnEvents.AddRange(mirrorLootEvents);
                }
                else
                {
                    _run.PendingAdvanceDayAfterMirrorLoot = false;
                    AdvanceHourOrDay(despawnEvents, justCompletedPvp: true);
                }
            }
            else if (!isPvp && win)
            {
                _run.SelectionsMadeInCurrentContext = 0;
                _run.PendingClearExpeditionAfterLoot = false;
                // P0-02：PvE 胜利 → 无论 MonsterLootChooseOne 是否开启，RewardVictory.SpawnContext != null 优先执行并尊重其 CanExit；
                // 战利品阶段继续保留击败怪物的激活遭遇卡以展示顶栏头像
                var activeProtected = DetachActiveEncounterCardForShelfOp();
                despawnEvents.AddRange(_shop.DealMonsterVictoryLoot(
                    encTpl,
                    _lastCombatMonster,
                    p1Core,
                    chooseOne: _run.CustomRules.MonsterLootChooseOne));
                RestoreActiveEncounterCardAfterShelfOp(activeProtected);

                if (_run.State == ERunState.Loot && _run.SelectionSet.Count == 0)
                {
                    if (!_run.SelectionRules.CanExit)
                    {
                        var safeLootRules = RunState.CloneRules(_run.SelectionRules);
                        safeLootRules.CanExit = true;
                        _run.SelectionRules = safeLootRules;
                    }
                    // #1 空战利品兜底：绝不停留在空 Loot 货架卡死，立刻销毁怪物头像卡并顺畅进入升级/恢复挂起栈/下一小时
                    ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
                    if (_run.PendingLevelUp && (_run.Hour < (uint)_mode.HoursInADay || _run.SuspendedStates.Count > 0))
                        ConsumeNextPendingLevelUpToEvents(despawnEvents);
                    else if (_run.SuspendedStates.Count > 0)
                        AdvanceAfterSubStateToEvents(despawnEvents);
                    else
                        AdvanceHourOrDay(despawnEvents, justCompletedPvp: isPvp);
                }
                else
                {
                    TriggerOnEncounterCardsDealtOnly(_run.CurrentEncounterId, despawnEvents);
                }
            }
            else
            {
                // P0-02：PvE 战败优先消费官方 RewardDefeat.SpawnContext 与 SelectionContextRules
                // （覆盖 22 战含三大远征 17 战败退场步骤如 You Awaken Later 销毁 Depleted Device、清 Custom_13、TActionExitReplacementSet），
                // 待完成退场步骤后再清远征状态；仅无退场步骤或空货架时立即清远征并推进。
                bool enteredDefeatLoot = false;
                if (!isPvp && !win && encTpl != null)
                {
                    var activeProtected = DetachActiveEncounterCardForShelfOp();
                    enteredDefeatLoot = _shop.TryDealMonsterDefeatLoot(
                        encTpl,
                        _lastCombatMonster,
                        p1Core,
                        out var defeatLootEvents);
                    RestoreActiveEncounterCardAfterShelfOp(activeProtected);

                    if (enteredDefeatLoot && _run.State == ERunState.Loot && _run.SelectionSet.Count > 0)
                    {
                        despawnEvents.AddRange(defeatLootEvents);
                        _run.PendingClearExpeditionAfterLoot =
                            !string.IsNullOrEmpty(_run.ActiveReplacementSetId) ||
                            !string.IsNullOrEmpty(_run.ActiveExpeditionId);
                        TriggerOnEncounterCardsDealtOnly(_run.CurrentEncounterId, despawnEvents);
                    }
                    else
                    {
                        enteredDefeatLoot = false;
                    }
                }

                if (!enteredDefeatLoot)
                {
                    // 无战败退场步骤时按官方规则直接退出探险替换集并复位切板，回归常规事件池
                    if (!isPvp && !win &&
                        (!string.IsNullOrEmpty(_run.ActiveReplacementSetId) || !string.IsNullOrEmpty(_run.ActiveExpeditionId)))
                    {
                        _run.ClearActiveReplacementSet(clearHandLock: true);
                        ResetBoardOverrideIfNeeded(despawnEvents);
                    }

                    // P1-12：若刚结束 Hour == 6 PvP 且战后获得升级经验，严禁在 Hour == 6 当场进入 LevelUp，
                    // 先走 AdvanceHourOrDay 跨天至 Day+1 Hour 1，再由新日首态安全消费 PendingLevelUp
                    if (_run.PendingLevelUp && !(isPvp || (_run.Hour >= (uint)_mode.HoursInADay && _run.SuspendedStates.Count == 0)))
                    {
                        ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
                        ConsumeNextPendingLevelUpToEvents(despawnEvents);
                    }
                    else if (_run.SuspendedStates.Count > 0)
                    {
                        // V13.1 Hour 6 保底（根因 #6）：若由升级奖励或子状态意外触发战斗，战后优先通过 SuspendedStates 恢复挂起现场避免脏栈残留
                        ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
                        AdvanceAfterSubStateToEvents(despawnEvents);
                    }
                    else if (_run.ZeroHourReturnAfterCombat)
                    {
                        // G-02（#5979-#5980）：零耗时遭遇内嵌战斗（如 Mr. Moo 战败或无战利品退出）回到当前小时 Choice，不消耗小时
                        _run.ZeroHourReturnAfterCombat = false;
                        ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
                        _run.SelectionsMadeInCurrentContext = 0;
                        despawnEvents.AddRange(DealHourEncountersAndClearActive());
                    }
                    else
                    {
                        ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
                        AdvanceHourOrDay(despawnEvents, justCompletedPvp: isPvp);
                    }
                }
            }
        }
        else
        {
            ActivateEncounterCard(null, selectedCard: null, despawnEvents, emitPurchaseIfSelected: false);
            _run.CurrentEncounterId = null;
            _run.ParentEncounterTemplateId = null;
            _run.CurrentEncounterCoreCard = null;
        }

        // 在升级/跨天/掉落全部结算完毕后再次补满并同步玩家武器弹药，避免战后推进阶段提升 AmmoMax 后残留旧 Ammo
        RefillPostAdvanceAmmoAndSync(o.DirtyCardIds);
        ReconcileAndVerifyBoardInvariants("PostCombat", o.DirtyCardIds, despawnEvents);
        // D2-P1-04：折叠战斗收尾阶段可能连续产生的双 BoardOverridden 事件，确保客户端单次精确切板
        CoalesceBoardOverriddenEvents(despawnEvents, boardBeforeDespawn);
        o.CombatDespawnSim = _run.BuildFullGameSim(despawnEvents);
    }

    /// <summary>P0-40：规范化账号 ID 键（小写无横杠），确保 RunEngine 与 TournamentPvpCoordinator 排序口径 100% 一致。</summary>
    private static string NormalizeAccountIdKey(string? id)
        => string.IsNullOrWhiteSpace(id) ? "" : id.Trim().Replace("-", "").ToLowerInvariant();

    /// <summary>
    /// P0-40：统一完整锁板反序列化流水线（彻底废除阉割版 BuildOpponentPlayerStateFromRun）：
    /// 完整还原 Gold/Income/HealthMax/Health/Prestige/Level/Day/Hour/Wins/Losses/FatesUsed/ExclusionSet、
    /// 全部 PlayerAttributes 及三层修饰（Hour/Day/Aura），并按确定性序克隆 Hand/Stash（背包协同！）/Skills/SocketEffects 四容器；
    /// 不提前调 PrepareForCombat()，由 CombatSimulator.Simulate 内部 CloneForCombat 对双方一致执行。
    /// </summary>
    private PlayerState BuildSymmetricPlayerStateFromRun(
        RunState srcRun,
        string simPlayerId,
        string displayName,
        string cardIdPrefix,
        out List<RunState.CardEntry> boardEntries,
        out Dictionary<string, CardInstance> coreMap)
    {
        int hpMax = Math.Max(1, srcRun.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth));
        int hp = srcRun.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, hpMax);
        int prestige = Math.Max(0, srcRun.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial));
        int gold = Math.Max(0, srcRun.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, _mode.StartingGold));
        int level = Math.Max(1, srcRun.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1));
        string hero = (srcRun.Hero == EHero.Common ? EHero.Vanessa : srcRun.Hero).ToString();

        // D2-P1-08 & Layer 1 唯一工厂收口：统一灌注 MaxEnchantmentSlots、ExclusionSet 与全分层玩家属性，保留双边 100% 对称同构
        var ps = PlayerStateFactory.CreateFromRun(
            run: srcRun,
            playerId: simPlayerId,
            displayName: displayName,
            heroOverride: hero,
            initialHealthMax: hpMax,
            initialPrestige: prestige,
            initialGold: gold,
            dayOverride: (int)Math.Max(1u, srcRun.Day),
            hourOverride: (int)Math.Max(1u, srcRun.Hour),
            levelOverride: level,
            fatesUsedOverride: srcRun.FatesUsed,
            copyExclusionSet: true,
            applyLayeredPlayerState: true,
            unlockedSlotsMask: (ushort)(srcRun.UnlockedSlots > 0 ? srcRun.UnlockedSlots : GameDefaults.InitialUnlockedSlotsMask),
            stashUnlockedMask: 1023);

        boardEntries = new List<RunState.CardEntry>();
        coreMap = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        ECombatantId sideOwner = string.Equals(simPlayerId, "player", StringComparison.OrdinalIgnoreCase)
            ? ECombatantId.Player
            : ECombatantId.Opponent;

        var orderedCards = srcRun.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                && c.Type is ECardType.Item or ECardType.Skill or ECardType.SocketEffect)
            .OrderBy(c => c.Type == ECardType.Item ? (c.Section == EInventorySection.Stash ? 1 : 0)
                        : c.Type == ECardType.Skill ? 2 : 3)
            .ThenBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
            .ThenBy(c => c.InstanceId, StringComparer.Ordinal);

        foreach (var entry in orderedCards)
        {
            string simCardId = cardIdPrefix + entry.InstanceId;
            var srcCore = entry.CoreCard;
            CardInstance clone;
            if (srcCore != null)
            {
                clone = CloneCardWithUniqueId(srcCore, simCardId);
            }
            else
            {
                var tpl = _repo.GetCard(RunState.ResolveCoreTemplateId(entry));
                if (tpl == null) continue;
                clone = new CardInstance(tpl, ShopEngine.ToCoreTier(entry.Tier), entry.Enchantment?.ToString(), simCardId);
                EnchantmentConvergenceHub.RestoreCoreEnchantmentsFromEntry(clone, entry);
            }

            if (entry.Type == ECardType.Skill)
            {
                ps.Skills.Add(clone);
                coreMap[clone.InstanceId] = clone;
                boardEntries.Add(BuildSymmetricBoardEntry(entry, clone, sideOwner, null, null));
            }
            else if (entry.Type == ECardType.SocketEffect)
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : 0;
                clone.StartSlot = slot;
                ps.SocketEffects.Add(clone);
                coreMap[clone.InstanceId] = clone;
                boardEntries.Add(BuildSymmetricBoardEntry(entry, clone, sideOwner, EInventorySection.Hand, (EContainerSocketId)Math.Clamp(slot, 0, 9)));
            }
            else if (entry.Section == EInventorySection.Stash)
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : 0;
                if (!ps.Stash.TryPlaceOrShift(clone, slot))
                    ps.Stash.TryAddAuto(clone);
                coreMap[clone.InstanceId] = clone;
                boardEntries.Add(BuildSymmetricBoardEntry(entry, clone, sideOwner, EInventorySection.Stash, (EContainerSocketId)Math.Clamp(clone.StartSlot, 0, 9)));
            }
            else
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : 3;
                if (!ps.Hand.TryPlaceOrShift(clone, slot))
                    ps.Hand.TryAddAuto(clone);
                coreMap[clone.InstanceId] = clone;
                boardEntries.Add(BuildSymmetricBoardEntry(entry, clone, sideOwner, EInventorySection.Hand, (EContainerSocketId)Math.Clamp(clone.StartSlot, 0, 9)));
            }
        }

        return ps;
    }

    private static RunState.CardEntry BuildSymmetricBoardEntry(
        RunState.CardEntry src,
        CardInstance clone,
        ECombatantId owner,
        EInventorySection? section,
        EContainerSocketId? socket)
        => new()
        {
            InstanceId = clone.InstanceId,
            TemplateId = src.TemplateId,
            CustomCardId = src.CustomCardId,
            Type = src.Type,
            Owner = owner,
            Section = section,
            Socket = socket,
            Size = src.Size,
            Tier = RunState.MapCoreTier(clone.Tier),
            Enchantment = Enum.TryParse<EEnchantmentType>(clone.Enchantment, true, out var cloneEnch) ? cloneEnch : null,
            State = ECardState.Alive,
            CoreCard = clone,
        };

    private static void EnsureUniquePlayerCardIds(PlayerState ps, string prefixTag)
    {
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        int uniqSeq = 0;
        EnsureUniqueListIds(ps.Hand.Cards, prefixTag, usedIds, ref uniqSeq);
        EnsureUniqueListIds(ps.Stash.Cards, prefixTag + "st", usedIds, ref uniqSeq);
        EnsureUniqueListIds(ps.Skills, prefixTag + "skl", usedIds, ref uniqSeq);
        EnsureUniqueListIds(ps.SocketEffects, prefixTag + "se", usedIds, ref uniqSeq);
    }

    private void RefreshBoardEntriesAndMapFromPlayer(
        PlayerState ps,
        ECombatantId owner,
        List<RunState.CardEntry> entries,
        Dictionary<string, CardInstance> coreMap)
    {
        entries.Clear();
        coreMap.Clear();
        var used = new HashSet<string>(StringComparer.Ordinal);

        void AddCard(CardInstance ci, ECardType cardType, EInventorySection? sec, EContainerSocketId? sock)
        {
            if (IsEncounterTypeName(ci.Template.Type)) return;
            if (!used.Add(ci.InstanceId)) return;
            coreMap[ci.InstanceId] = ci;
            var entry = CreateTransientOpponentEntry(ci, cardType, sec, sock, new HashSet<string>(StringComparer.Ordinal));
            entry.Owner = owner;
            entries.Add(entry);
        }

        foreach (var c in ps.Hand.Cards)
            AddCard(c, ECardType.Item, EInventorySection.Hand, (EContainerSocketId)Math.Clamp(c.StartSlot, 0, 9));
        foreach (var c in ps.Stash.Cards)
            AddCard(c, ECardType.Item, EInventorySection.Stash, (EContainerSocketId)Math.Clamp(c.StartSlot, 0, 9));
        foreach (var s in ps.Skills)
            AddCard(s, ECardType.Skill, null, null);
        foreach (var se in ps.SocketEffects)
            AddCard(se, ECardType.SocketEffect, EInventorySection.Hand, (EContainerSocketId)Math.Clamp(se.StartSlot, 0, 9));
    }

    private static Dictionary<string, string> BuildSymmetricCardIdRemap(PlayerState canonP1, PlayerState canonP2)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in canonP1.EnumerateAllOwnedCards())
        {
            if (!string.IsNullOrEmpty(c.InstanceId))
                map[c.InstanceId] = "opp_" + c.InstanceId;
        }
        foreach (var c in canonP2.EnumerateAllOwnedCards())
        {
            if (string.IsNullOrEmpty(c.InstanceId)) continue;
            string stripped = c.InstanceId.StartsWith("opp_", StringComparison.Ordinal)
                ? c.InstanceId[4..]
                : c.InstanceId;
            map[c.InstanceId] = stripped;
        }
        return map;
    }

    private PlayerState BuildOpponentPlayerStateFromRun(RunState oppRun, string oppDisplayName)
        => BuildSymmetricPlayerStateFromRun(oppRun, "opponent", oppDisplayName, "opp_", out _, out _);

    private (PlayerState Player, Dictionary<string, CardInstance> CardMap) BuildCorePlayerAndMapFromRun()
    {
        int hpMax = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);
        int hp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, hpMax);
        int prestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
        int gold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, _mode.StartingGold);
        int level = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);

        EnsureRunExclusionSetInitialized();
        if (IsTournamentRun())
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Custom_11, 1);
        // D2-P1-08 & Layer 1 唯一工厂收口：完整同步 Hour/Day/Aura 9 层、MetadataOverrides、ExclusionSet 与 MaxEnchantmentSlots
        var ps = PlayerStateFactory.CreateFromRun(
            run: _run,
            playerId: "player",
            displayName: "Player",
            initialHealthMax: hpMax,
            initialPrestige: prestige,
            initialGold: gold,
            levelOverride: level,
            fatesUsedOverride: _run.FatesUsed,
            metadataOverrides: EnsureMetadataOverridesInitialized(),
            explicitSlotFloor: GetMaxEnchantmentSlots(),
            copyExclusionSet: true,
            applyLayeredPlayerState: true,
            unlockedSlotsMask: _run.UnlockedSlots,
            stashUnlockedMask: 1023);

        var map = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        foreach (var entry in _run.Cards.Values
                     .Where(c => c.Owner == ECombatantId.Player)
                     .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99))
        {
            var ci = EnsureCoreCard(entry);
            map[entry.InstanceId] = ci;

            if (entry.Type == ECardType.Skill)
            {
                // P3-08：兜底拦截 Never + 空 ArtKey 调试技能，避免异常存档或外部注入进入玩家技能栏
                if (MonsterPool.IsBlockedDebugOrBlankArtSkill(ci.Template)) continue;
                ps.Skills.Add(ci);
            }
            else if (entry.Type == ECardType.SocketEffect)
            {
                ps.SocketEffects.Add(ci);
            }
            else if (entry.Section == EInventorySection.Stash)
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : 0;
                if (!ps.Stash.TryPlaceOrShift(ci, slot)) ps.Stash.TryAddAuto(ci);
            }
            else
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : 3;
                if (!ps.Hand.TryPlaceOrShift(ci, slot)) ps.Hand.TryAddAuto(ci);
            }
        }

        // 挂载当前对局流派解析器、自定义规则与已访问遭遇集合（D1-P1-06：使 TRunConditionalHasVisitedEncounter 在局外事件/光环中完整生效）
        OutOfCombatController.AttachSpawnPreferences(ps, ResolveOutOfCombatArchetypeResolver(), _run.CustomRules);
        OutOfCombatController.AttachVisitedEncounters(ps, BuildAllVisitedEncounterIds());

        // V4 四维背包支撑：为 PlayerState 注入当前 Stash 全部 Item 的深拷贝只读快照，供 ProjectStashToHand / ProxyFireStashCard 使用
        PlayerStateFactory.AttachCombatStashSnapshot(ps);

        // 不在这里调用 ps.PrepareForCombat()，保留局外真实 CurrentHealth 及已累计的临时/永久层；
        // CombatSimulator.Simulate 内部 CloneForCombat() 会为战斗克隆体独立 PrepareForCombat()。
        return (ps, map);
    }

    private HashSet<string> BuildAllVisitedEncounterIds()
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in _run.VisitedSingleSpawnEncounterIds)
            if (!string.IsNullOrEmpty(id)) visited.Add(id);
        foreach (var id in _run.VisitedDayEncounterIds)
            if (!string.IsNullOrEmpty(id)) visited.Add(id);
        foreach (var id in _run.ExpeditionVisitedRoomIds)
            if (!string.IsNullOrEmpty(id)) visited.Add(id);
        return visited;
    }

    private Func<string, ulong>? ResolveOutOfCombatArchetypeResolver()
    {
        var rules = _run.CustomRules;
        if (rules == null || rules.SelectedArchetypeMask == 0UL)
            return null;
        var index = _archetypeIndex ?? _shop.ArchetypeIndex ?? (_shop.ArchetypeIndex = CardArchetypeIndex.Build(_pool, _repo));
        return index.GetArchetypeMask;
    }

    public int GetMaxEnchantmentSlots()
        => _run.GetMaxEnchantmentSlots();

    public RunMetadataOverrides? EnsureMetadataOverridesInitialized()
    {
        if (_run.MetadataOverrides != null)
            return _run.MetadataOverrides;
        int seed = _run.MasterSeed != 0 ? _run.MasterSeed : _run.RngSeed;
        _run.MetadataOverrides = RunMetadataOverrides.CreateIfApplicable(
            _run.CustomRules,
            seed,
            _repo.CardsById.Values,
            _run.Hero.ToString());
        return _run.MetadataOverrides;
    }

    /// <summary>
    /// Phase 1B 全员迷你（AllMini）PvE 野怪同步迷你化 + 随机不同物品填满全部空槽（使用独立 allmini_reinf_ 前缀，零重复克隆、零空槽、不污染野怪战利品池）。
    /// </summary>
    public void ApplyAllMiniPveMonsterReinforcements(PlayerState monsterPlayer, int day, int seed, EAllMiniSizePolicy policy)
    {
        var existing = monsterPlayer.Hand.Cards.ToList();
        if (existing.Count == 0) return;

        var usedTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in existing)
        {
            monsterPlayer.Hand.Remove(c);
            if (!string.IsNullOrWhiteSpace(c.Template.Id))
                usedTemplateIds.Add(c.Template.Id);
        }
        for (int i = 0; i < existing.Count; i++)
        {
            RunMetadataOverrides.ApplyAllMiniToCard(existing[i], policy);
            monsterPlayer.Hand.TryAddAuto(existing[i]);
        }

        int remainingSlots = monsterPlayer.Hand.CountFreeUnlockedSlots();
        if (remainingSlots <= 0)
        {
            monsterPlayer.PrepareForCombat();
            return;
        }

        int ResolveShrunkWidth(CardTemplate tpl)
            => policy == EAllMiniSizePolicy.ForceSmall ? 1 : (tpl.CardSize == CardSize.Large ? 2 : 1);

        CardTier maxDayTier = day <= 2
            ? CardTier.Bronze
            : (day <= 5 ? CardTier.Silver : (day <= 8 ? CardTier.Gold : CardTier.Diamond));

        // 预先过滤本局合法可收集普通物品池（非隐藏/非纯令牌/非不可用/非调试）
        var legalItems = new List<(CardTemplate CoreTpl, int ShrunkWidth, CardTier StartingTier)>();
        foreach (var poolTpl in _pool.OfType("Item"))
        {
            if (!_pool.IsPlayerSpawnable(poolTpl, allowGuidOnly: false))
                continue;
            var coreTpl = _repo.GetCard(poolTpl.Id);
            if (coreTpl == null || !string.Equals(coreTpl.Type, "Item", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.Equals(coreTpl.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase))
                continue;
            if (MonsterPool.IsExcludedDevOrTestMonsterName(coreTpl.InternalName))
                continue;
            legalItems.Add((coreTpl, ResolveShrunkWidth(coreTpl), TierHelper.ParseTier(coreTpl.StartingTier)));
        }

        if (legalItems.Count == 0)
        {
            monsterPlayer.PrepareForCombat();
            return;
        }

        var rng = new Random(HashCode.Combine(seed, day, "allmini_pve_reinf"));
        int added = 0;
        int maxAllowedWidth = remainingSlots;
        const int maxSafetyIterations = 20;

        for (int iter = 0; iter < maxSafetyIterations && remainingSlots > 0 && maxAllowedWidth > 0; iter++)
        {
            int widthLimit = Math.Min(remainingSlots, maxAllowedWidth);

            // 1. 优先筛选：未出现过 + 缩格尺寸 <= widthLimit + 初始品阶不高于当前天合理上限
            var candidates = legalItems
                .Where(x => x.ShrunkWidth <= widthLimit
                    && x.StartingTier <= maxDayTier
                    && !usedTemplateIds.Contains(x.CoreTpl.Id))
                .ToList();

            // 2. 若宽卡已无可选，自动降级为 1 格小卡；仍无则放宽品阶限制以保证零空槽
            if (candidates.Count == 0 && widthLimit > 1)
            {
                candidates = legalItems
                    .Where(x => x.ShrunkWidth == 1
                        && x.StartingTier <= maxDayTier
                        && !usedTemplateIds.Contains(x.CoreTpl.Id))
                    .ToList();
            }
            if (candidates.Count == 0)
            {
                candidates = legalItems
                    .Where(x => x.ShrunkWidth <= widthLimit
                        && !usedTemplateIds.Contains(x.CoreTpl.Id))
                    .ToList();
            }
            if (candidates.Count == 0)
                break;

            var pick = candidates[rng.Next(candidates.Count)];
            CardTier targetTier = pick.StartingTier >= maxDayTier ? pick.StartingTier : maxDayTier;
            if (pick.CoreTpl.Tiers != null && pick.CoreTpl.Tiers.Count > 0 && !pick.CoreTpl.Tiers.ContainsKey(targetTier.ToString()))
            {
                targetTier = pick.StartingTier;
            }

            var extra = new CardInstance(pick.CoreTpl, targetTier, null, $"allmini_reinf_{day}_{added}_{rng.Next(10000)}");
            RunMetadataOverrides.ApplyAllMiniToCard(extra, policy);
            if (monsterPlayer.Hand.TryAddAuto(extra))
            {
                usedTemplateIds.Add(pick.CoreTpl.Id);
                added++;
                remainingSlots = monsterPlayer.Hand.CountFreeUnlockedSlots();
            }
            else
            {
                // 若剩余空槽不连续导致 2 格卡放不进，自然降级缩窄尺寸继续填满 1 格空位
                maxAllowedWidth = Math.Min(maxAllowedWidth, pick.ShrunkWidth - 1);
            }
        }

        monsterPlayer.PrepareForCombat();
    }

    /// <summary>
    /// Phase 1B 全员迷你（AllMini）冷启动 PvP 对手实时迷你化改造 + 空位扩编 + 血量补偿（仅对非 all_mini 分区回退镜像生效）。
    /// </summary>
    private void ApplyAllMiniPvpColdStartReinforcements(PlayerState ghostPlayer, int day, int seed, EAllMiniSizePolicy policy)
    {
        var existing = ghostPlayer.Hand.Cards.ToList();
        if (existing.Count == 0) return;

        int originalWidth = existing.Sum(c => c.BaseSlotWidth);
        foreach (var c in existing) ghostPlayer.Hand.Remove(c);
        for (int i = 0; i < existing.Count; i++)
        {
            RunMetadataOverrides.ApplyAllMiniToCard(existing[i], policy);
            ghostPlayer.Hand.TryAddAuto(existing[i]);
        }

        int newWidth = ghostPlayer.Hand.Cards.Sum(c => c.BaseSlotWidth);
        int freedSlots = Math.Max(0, Math.Min(10 - newWidth, originalWidth - newWidth));
        var rng = new Random(HashCode.Combine(seed, day, "allmini_pvp_coldstart"));

        if (freedSlots > 0)
        {
            int maxAdd = day <= 2 ? 1 : (day <= 5 ? 2 : 3);
            int toAdd = Math.Min(freedSlots, maxAdd);
            var heroItems = _repo.AlwaysSpawnableItems
                .Where(t => t.Heroes == null || t.Heroes.Count == 0
                    || t.Heroes.Contains(ghostPlayer.Hero, StringComparer.OrdinalIgnoreCase)
                    || t.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase))
                .ToList();
            CardTier targetTier = day <= 2 ? CardTier.Bronze : (day <= 5 ? CardTier.Silver : (day <= 8 ? CardTier.Gold : CardTier.Diamond));
            for (int i = 0; i < toAdd && heroItems.Count > 0; i++)
            {
                var tpl = heroItems[rng.Next(heroItems.Count)];
                var extra = new CardInstance(tpl, targetTier, null, $"allmini_pvp_cs_{day}_{i}_{rng.Next(10000)}");
                RunMetadataOverrides.ApplyAllMiniToCard(extra, policy);
                if (!ghostPlayer.Hand.TryAddAuto(extra))
                    break;
            }
        }

        // 冷启动标准盘血量补偿（1.35x ~ 1.85x，ForceSmall 略高）
        double dNorm = Math.Clamp((day - 1) / 9.0, 0.0, 1.0);
        double hpMult = policy == EAllMiniSizePolicy.ForceSmall
            ? (1.45 + dNorm * 0.40)
            : (1.35 + dNorm * 0.35);
        int scaledHp = Math.Max(ghostPlayer.HealthMax, (int)Math.Round(ghostPlayer.HealthMax * hpMult, MidpointRounding.AwayFromZero));
        ghostPlayer.Attributes["HealthMax"] = scaledHp;
        ghostPlayer.CurrentHealth = ghostPlayer.HealthMax;
        ghostPlayer.PrepareForCombat();
    }

    private PlayerState BuildCorePlayerFromRun() => BuildCorePlayerAndMapFromRun().Player;

    private static void EnsureUniqueOpponentCardIds(PlayerState p2Core)
    {
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        int uniqSeq = 0;

        EnsureUniqueListIds(p2Core.Hand.Cards, "opp", usedIds, ref uniqSeq);
        EnsureUniqueListIds(p2Core.Skills, "oppskl", usedIds, ref uniqSeq);
        EnsureUniqueListIds(p2Core.SocketEffects, "oppse", usedIds, ref uniqSeq);
    }

    private static void EnsureUniqueListIds(
        IList<CardInstance> cards,
        string prefixTag,
        HashSet<string> usedIds,
        ref int uniqSeq)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            if (!string.IsNullOrWhiteSpace(card.InstanceId) && usedIds.Add(card.InstanceId))
                continue;

            string tplPrefix = card.Template.Id.Length >= 6 ? card.Template.Id[..6] : card.Template.Id;
            string newId;
            do
            {
                newId = $"{prefixTag}_u{uniqSeq++}_{tplPrefix}";
            }
            while (!usedIds.Add(newId));

            cards[i] = CloneCardWithUniqueId(card, newId);
        }
    }

    private static CardInstance CloneCardWithUniqueId(CardInstance src, string newInstanceId)
    {
        // W1-B P0-04 接缝：统一收口至 CardInstance.CloneNonCombatState，完整保留三层属性/附魔与临时品阶（删除原 ResetForCombat(null) 抹回临时品阶 Bug）
        var copy = src.CloneNonCombatState(newInstanceId);
        copy.IsFlying = src.IsFlying;
        copy.Heated = src.Heated;
        copy.Chilled = src.Chilled;
        copy.IsCombatTemporary = src.IsCombatTemporary;
        if (src.Tier != src.PermanentTier)
            copy.SetTier(src.Tier, isTemporary: true);
        return copy;
    }

    private static Dictionary<string, CardInstance> BuildSafeCoreCardMap(
        IEnumerable<RunState.CardEntry> entries,
        string sidePrefix)
    {
        var map = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        int dupSeq = 0;

        foreach (var entry in entries)
        {
            if (entry.CoreCard == null) continue;

            string key = entry.InstanceId;
            if (string.IsNullOrWhiteSpace(key))
            {
                key = !string.IsNullOrWhiteSpace(entry.CoreCard.InstanceId)
                    ? entry.CoreCard.InstanceId
                    : $"{sidePrefix}_anon_{dupSeq++}";
            }

            if (map.TryGetValue(key, out var existing))
            {
                if (ReferenceEquals(existing, entry.CoreCard))
                    continue;

                string coreId = entry.CoreCard.InstanceId;
                if (!string.IsNullOrWhiteSpace(coreId) && !map.ContainsKey(coreId))
                {
                    key = coreId;
                }
                else
                {
                    string baseKey = !string.IsNullOrWhiteSpace(coreId) ? coreId : key;
                    do
                    {
                        key = $"{baseKey}__dup{dupSeq++}";
                    }
                    while (map.ContainsKey(key));
                }
            }

            map[key] = entry.CoreCard;
        }

        return map;
    }

    private RunState.CardEntry CreateTransientOpponentEntry(
        CardInstance ci,
        ECardType type,
        EInventorySection? section,
        EContainerSocketId? socket,
        HashSet<string>? usedIds = null)
    {
        string instId = ci.InstanceId;
        if (usedIds != null)
        {
            if (string.IsNullOrWhiteSpace(instId) || !usedIds.Add(instId))
            {
                string baseId = string.IsNullOrWhiteSpace(instId) ? "opp_entry" : instId;
                int seq = 0;
                do
                {
                    instId = $"{baseId}_e{seq++}";
                }
                while (!usedIds.Add(instId));
            }
        }

        var tpl = _pool.Get(ci.Template.Id);
        Guid wireGuid = ResolveSafeWireGuid(ci.Template.Id, type);
        string? customCardId = !string.Equals(ci.Template.Id, wireGuid.ToString(), StringComparison.OrdinalIgnoreCase)
            ? ci.Template.Id
            : null;
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = type,
            Size = ci.EffectiveSize switch
            {
                CardSize.Small => ECardSize.Small,
                CardSize.Large => ECardSize.Large,
                _ => ECardSize.Medium,
            },
            Tier = ShopEngine.ParseTier(ci.Tier.ToString()),
            Enchantment = Enum.TryParse<EEnchantmentType>(ci.Enchantment, true, out var ench) ? ench : null,
            Owner = ECombatantId.Opponent,
            Section = section,
            Socket = socket,
            CoreCard = ci,
        };
        RunState.PopulateMetaFromTemplate(entry, tpl, ci.Template);
        _run.SyncEntryFromCoreCardAndDiff(entry, _repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        return entry;
    }

    private Data.MonsterTemplate? ResolveMonster(CardPool.CardTemplate? encTpl)
    {
        if (encTpl?.MonsterTemplateId != null)
        {
            var exact = _monsters.FirstOrDefault(m => m.Id == encTpl.MonsterTemplateId);
            if (exact != null) return exact;
        }
        int targetHp = 80 + (int)_run.Day * 120;
        return _monsters
            .Where(m => m.HealthMax > 0 && m.Items.Count > 0)
            .OrderBy(m => Math.Abs(m.HealthMax - targetHp))
            .FirstOrDefault();
    }

    private PlayerState BuildFallbackMonsterPlayer()
    {
        int hp = 100 + (int)_run.Day * 80;
        var ps = PlayerStateFactory.CreateForMonster(
            playerId: "monster_fb",
            displayName: "野怪",
            hero: "Common",
            initialHealthMax: hp,
            initialPrestige: 20,
            initialGold: 0,
            unlockedHandSlots: 10);
        var item = _repo.AlwaysSpawnableItems.FirstOrDefault();
        if (item != null) ps.Hand.TryAddAuto(new CardInstance(item, CardTier.Bronze, null, "opp_fb_0"));
        ps.PrepareForCombat();
        return ps;
    }

    // ── 经验、升级、推进小时与终局条件 ───────────────────────────────────────

    private void GrantExperience(Outcome o, int xpGain, EExperienceType expType, string? sourceInstanceId = null)
        => GrantExperienceWithSourceToList(o.Events, xpGain, expType, sourceInstanceId);

    private void GrantExperienceToList(List<IGameSimEvent> events, int xpGain, EExperienceType expType)
        => GrantExperienceWithSourceToList(events, xpGain, expType, sourceInstanceId: null);

    private void GrantExperienceWithSourceToList(List<IGameSimEvent> events, int xpGain, EExperienceType expType, string? sourceInstanceId)
    {
        if (xpGain <= 0) return;
        events.Add(new GameSimEventPlayerExperienceGained((uint)xpGain, expType, sourceInstanceId));
        int xp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Experience, 0) + xpGain;
        int lvl = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);

        int req = Math.Max(1, _mode.ExperiencePerLevel);
        var leveledTo = new List<int>();
        int startEventIndex = events.Count;
        bool unlockedAnySocket = false;
        ushort initialBeforeUnlockMask = _run.UnlockedSlots;
        while (xp >= req)
        {
            xp -= req;
            lvl++;
            int hpInc = _levelUps.HealthIncreaseFor(lvl);
            if (hpInc <= 0)
                hpInc = _levelUps.MaxLevel > 0 ? _levelUps.HealthIncreaseFor(_levelUps.MaxLevel) : 150;

            int newMax = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.HealthMax, hpInc, minBase: 1);
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, newMax);
            _run.PendingLevelUps++;

            ushort beforeUnlockMask = _run.UnlockedSlots;
            var unlocked = _run.UnlockCenteredSockets(Math.Max(1, _mode.NumCarpetSocketsUnlockPerLevel));
            _run.HandSocketUnlockMask = _run.UnlockedSlots;
            if (unlocked.Count > 0)
            {
                unlockedAnySocket = true;
                _run.LevelUpEntryUnlockedSlots ??= beforeUnlockMask;
                events.Add(new GameSimEventSocketsUnlocked(unlocked, _run.UnlockedSlots, EInventorySection.Hand));
            }
            Console.WriteLine($"[RunEngine] LEVEL UP -> L{lvl} MaxHP={newMax} PendingLevelUps={_run.PendingLevelUps} UnlockedMask=0x{_run.UnlockedSlots:X}");
            leveledTo.Add(lvl);
        }

        _run.SetBasePlayerAttribute(EPlayerAttributeType.Level, lvl);
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, xp);

        // 先落盘最新 Level / Experience，再按升阶顺序逐级触发局外升级效应与面板同步（避免回调嵌套加经验时被外层覆盖）
        ushort? savedPreUnlockMask = _preLevelUnlockHandMask;
        if (unlockedAnySocket && initialBeforeUnlockMask != 0)
            _preLevelUnlockHandMask = initialBeforeUnlockMask;
        try
        {
            foreach (int reachedLvl in leveledTo)
            {
                var p1Lvl = BuildCorePlayerFromRun();
                p1Lvl.Level = reachedLvl;
                var encCore = GetOrCreateCurrentEncounterCoreCard(_run.CurrentEncounterId);
                var lvlBatch = OutOfCombatController.OnPlayerLeveledUp(
                    p1Lvl,
                    _repo,
                    _rng,
                    newLevel: reachedLvl,
                    currentEncounterId: _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard ?? encCore);
                ApplyOutOfCombatBatch(p1Lvl, lvlBatch, events, syncBoardDiffs: true, xpType: expType);
                RecordChallengeLevelUp(reachedLvl);
            }
        }
        finally
        {
            _preLevelUnlockHandMask = savedPreUnlockMask;
        }

        if (unlockedAnySocket)
        {
            for (int idx = startEventIndex; idx < events.Count; idx++)
            {
                if (events[idx] is GameSimEventCardSpawned sp &&
                    sp.CombatantId == ECombatantId.Player &&
                    (sp.Section is EInventorySection.Hand or EInventorySection.Stash || sp.Socket.HasValue))
                {
                    _needsTailStateSyncThisCommand = true;
                    break;
                }
            }
        }
    }

    private void AdvanceHour(Outcome o) => AdvanceHourOrDayCore(o.Events, justCompletedPvp: false, splitTarget: o);

    private void AdvanceHourToEvents(List<IGameSimEvent> events) => AdvanceHourOrDay(events);

    private bool RequiresPvpOnDay(uint day)
    {
        if (_run.CustomRules.SpecialModeId == ESpecialModeId.BossRush)
        {
            if (!_run.CustomRules.BossRushIncludeMilestonePvp)
                return false;
            return BossRushCatalog.GetWave((int)day).IsMilestonePvpWave;
        }
        return true;
    }

    /// <summary>
    /// P0-16：判定当前天数是否已完成当日 PvP 结算。
    /// - 权威主源为持久化字段 <see cref="RunState.LastCompletedPvpDay"/>（彻底根治 BossRush 里程碑日与同步 PvP 平局跨天死循环）；
    /// - 仅在非 BossRush 模式下保留 <c>Victories + Defeats &gt;= Day</c> 作为历史内存构造/GM 作弊兼容兜底，BossRush 严格仅认 <c>LastCompletedPvpDay</c>。
    /// </summary>
    private bool HasCompletedPvpForCurrentDay()
    {
        if (_run.LastCompletedPvpDay >= _run.Day)
            return true;
        if (_run.CustomRules.SpecialModeId == ESpecialModeId.BossRush)
            return false;
        return _run.Victories + _run.Defeats >= _run.Day;
    }

    private void AdvanceHourOrDay(List<IGameSimEvent> events, bool justCompletedPvp = false)
        => AdvanceHourOrDayCore(events, justCompletedPvp, splitTarget: null);

    private void AdvanceHourOrDayCore(List<IGameSimEvent> events, bool justCompletedPvp, Outcome? splitTarget)
    {
        // 1. 切小时前清理 UntilEndOfHour 临时层并回写同步事件
        ClearHourModifiersOnRun(events);

        uint nextHour = _run.Hour + 1;
        // Boss 车轮战非里程碑波次（非第 5/10/... 波）跳过第 6 小时 PvP，在 Hour 5 结束后直接推进至下一波次
        bool skipHour6PvpForBossRush = nextHour == (uint)_mode.HoursInADay && !RequiresPvpOnDay(_run.Day);
        if (skipHour6PvpForBossRush)
        {
            nextHour = (uint)_mode.HoursInADay + 1;
        }

        bool newDay = nextHour > (uint)_mode.HoursInADay;
        if (newDay && !justCompletedPvp && RequiresPvpOnDay(_run.Day) && !HasCompletedPvpForCurrentDay())
        {
            // P0-16：以持久化 LastCompletedPvpDay 替代脆弱的 Victories + Defeats < Day，根治 BossRush 里程碑日与同步 PvP 平局跨天死循环
            uint pvpHour = (uint)_mode.HoursInADay;
            Console.WriteLine($"[RunEngine][WARN] Prevented skipping Day {_run.Day} Hour {pvpHour} PvP! (LastCompletedPvpDay={_run.LastCompletedPvpDay}, V={_run.Victories}, D={_run.Defeats}, Day={_run.Day})");
            // Wave 4A #1：若此时存在待消费升级，严禁先将 Hour 推进至 HoursInADay 再进 LevelUp（否则客户端 ProcessLevelUpState 提前置死 _waitForNewDayTransition），
            // 保持旧小时 (< HoursInADay) 先进入 LevelUp，待全部连升结束后再正式推进至 Hour 6 PvP。
            if (_run.PendingLevelUp)
            {
                _run.PendingAdvanceHourAfterLevelUp = true;
                SplitPendingSpawnedBeforeDeal(events, splitTarget);
                ConsumeNextPendingLevelUpToEvents(events, splitTarget);
                return;
            }
            _run.Hour = pvpHour;
            _run.FreeFirstShopRerollPending = false;
            _run.RerollCost = 0;
            _run.RerollsRemaining = 0;
            events.Add(new GameSimEventRunHourChanged(_run.Hour));
            _run.SelectionsMadeInCurrentContext = 0;
            events.AddRange(DealHourEncountersAndClearActive());
            return;
        }

        // P0-1 根治：仅当本小时尚未通过遭遇离场/战斗/推进获取过每小时经验时才补发 ExperiencePerHour，彻底消灭每小时双份经验
        bool needAdvanceHourXp = !_run.GainedHourXpThisHour && !_run.GainedAdvanceHourXpThisHour;

        // Wave 4A #1（第二条同源致命链根治）：即将推进至 Hour 6（HoursInADay，PvP 小时）前，
        // 先结算旧小时的推进经验并检测升级：若触发升级（含连升多级），保持旧小时 (< HoursInADay) 不发 RunHourChanged(HoursInADay)，
        // 置持久化标记 PendingAdvanceHourAfterLevelUp=true 直接进入 LevelUp；全部升级完成后再由 AdvanceAfterSubStateToEvents
        // 二次调用 AdvanceHourOrDay 正式切至 Hour 6 Choice，彻底杜绝裸客户端 ProcessLevelUpState 提前设死 _waitForNewDayTransition 导致 Hour 6 空桌软锁。
        if (!newDay && nextHour == (uint)_mode.HoursInADay)
        {
            if (needAdvanceHourXp && _mode.ExperiencePerHour > 0)
            {
                _run.GainedAdvanceHourXpThisHour = true;
                needAdvanceHourXp = false;
                GrantExperienceToList(events, _mode.ExperiencePerHour, EExperienceType.Hour);
            }
            if (_run.PendingLevelUp)
            {
                _run.PendingAdvanceHourAfterLevelUp = true;
                SplitPendingSpawnedBeforeDeal(events, splitTarget);
                ConsumeNextPendingLevelUpToEvents(events, splitTarget);
                return;
            }
        }

        uint prevHourBeforeAdvance = _run.Hour;
        _run.PendingAdvanceHourAfterLevelUp = false;
        _run.Hour = nextHour;
        _run.FreeFirstShopRerollPending = false;
        _run.RerollCost = _run.IsSandboxRun && _run.CustomRules.SandboxFreeInfiniteReroll ? 0u : 2u;
        _run.RerollsRemaining = 3;
        _run.GainedHourXpThisHour = false;
        _run.GainedAdvanceHourXpThisHour = false;
        _run.DailyRerollSequence = 0;

        if (newDay)
        {
            // V7-1.9 严格跨天顺序：
            // 1) 清理 UntilEndOfDay 临时层（并同步回写属性/附魔还原事件）与当日已访问遭遇集合
            ClearDayModifiersOnRun(events);
            _run.ApplyNewDayEncounterBookkeeping();
            ResetBoardOverrideIfNeeded(events);
            _run.PendingPvpGhost = null;
            _run.CurrentPvpOpponent = null;

            // 2) 推进 Day 并重置 Hour = 1
            _run.Hour = 1;
            _run.Day++;
            events.Add(new GameSimEventRunDayChanged(_run.Day));

            // V4「版本乱战（version_chaos）」跨天全库历史版本大洗牌（20% 概率触发黄金怀旧日，严格跳过钉死与最右锚定卡）
            // Bug J：传入跨天事件流 events（CombatDespawnSim.Events），确保品阶被钳制的卡牌同帧发射 GameSimEventCardUpgraded 对齐客户端 CanFuse()
            ApplyDailyVersionChaosOnDayAdvance((int)_run.Day, events);

            // 3) 先发放当日 Income 收入到 Gold（SA-07 + H2 黑市借贷 3 天免收入 + 复利金库每日 10% 利息封顶 15 金 + 大宗批发日计数重置）
            _run.HextechWholesaleDailyProcs = 0;
            var dayHexSummary = HextechAugmentCatalog.ResolveSummary(_run.ActiveHextechIds);
            if (dayHexSummary.Has("hex_p_obsidian_forging"))
            {
                _run.HextechObsidianForgingDayCounter++;
                if (_run.HextechObsidianForgingDayCounter >= 2)
                {
                    _run.HextechObsidianForgingDayCounter = 0;
                    ApplyObsidianForgingMorningEnchant(events);
                }
            }
            if (_run.HextechLoanZeroIncomeDaysRemaining > 0)
            {
                _run.HextechLoanZeroIncomeDaysRemaining--;
            }
            else
            {
                int income = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, 0);
                if (income > 0)
                {
                    events.Add(new GameSimEventPlayerIncomeGained((uint)income));
                    MutatePlayerGold(income, events, trackCustom3OnGain: true);
                }
            }

            // Part A 防逃课：进入镜中世界触发日（Day 12 或无尽每 15 天复刷日）开天瞬间冻结玩家快照，防止进门前卸卡逃课
            if (_shop.ShouldFreezeMirrorSnapshotOnDay((int)_run.Day, _run.CustomRules.IsEndlessEnabled))
            {
                FreezeDayStartMirrorSnapshot((int)_run.Day);
            }

            // 无尽爬塔里程碑日（Day 15/20/25...）：自动回复声望并奖励额外金币与全服播报
            if (_run.CustomRules.IsEndlessEnabled)
            {
                var floorScaling = EndlessTowerScaler.Compute((int)_run.Day, _run.CustomRules.EndlessMaxDay);
                if (floorScaling.IsMilestoneDay)
                {
                    if (floorScaling.MilestonePrestigeRestore > 0)
                    {
                        int curPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
                        int maxPrestige = Math.Max(_mode.PrestigeMax, Math.Max(_run.CustomRules.StartingPrestige, curPrestige));
                        int nextPrestige = Math.Min(maxPrestige, curPrestige + floorScaling.MilestonePrestigeRestore);
                        int restoreDelta = nextPrestige - curPrestige;
                        if (restoreDelta > 0)
                        {
                            // SA-01：走 AdjustBasePlayerAttribute，同步维护 BasePlayerAttributes 且不把修饰层烘烤进基础值
                            int actualNext = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Prestige, restoreDelta, minBase: 0);
                            if (actualNext != curPrestige)
                                events.Add(new GameSimEventPlayerPrestigeChanged(actualNext - curPrestige));
                        }
                    }
                    if (floorScaling.MilestoneBonusGold > 0)
                    {
                        // D6-P1-14：无尽里程碑奖金统一走 MutatePlayerGold 触发 Custom_3 / OnPlayerAttributeChanged 与经济光环重算
                        MutatePlayerGold(floorScaling.MilestoneBonusGold, events, trackCustom3OnGain: true);
                        RecalculateAurasAndSyncBoard(events);
                    }
                    if (!_run.IsSandboxRun && _run.Day is 15 or 20 or 30 or 50 or 75 or 99)
                    {
                        string displayName = string.IsNullOrWhiteSpace(_run.Username) ? _run.AccountId : _run.Username;
                        _socialSink?.PublishSystemBroadcast(
                            lobbyId: null,
                            msgType: "endless_milestone",
                            contentZh: $"【无尽爬塔】玩家 {displayName}（{_run.Hero}）已成功挺进无尽第 {_run.Day} 层！",
                            meta: new { accountId = _run.AccountId, day = _run.Day, victories = _run.Victories });
                    }
                }
            }

            // P0-22（合流胶水 #4）：跨新一天派发 IGameModeHook.OnDayStart（异常隔离）
            var dayHook = ResolveActiveGameModeHook();
            if (dayHook != null)
            {
                var dayAdj = new BazaarCore.Mods.GameModeRunSetupAdjustment();
                try
                {
                    dayHook.OnDayStart((int)_run.Day, dayAdj);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RunEngine] IGameModeHook({dayHook.ModeId}).OnDayStart failed: {ex.Message}");
                }
                if (dayAdj.StartingGoldDelta > 0)
                    MutatePlayerGold(dayAdj.StartingGoldDelta, events, trackCustom3OnGain: true);
                else if (dayAdj.StartingGoldDelta < 0)
                    MutatePlayerGold(dayAdj.StartingGoldDelta, events, trackCustom3OnGain: false);
                if (dayAdj.StartingIncomeDelta != 0)
                {
                    _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Income, dayAdj.StartingIncomeDelta, minBase: 0);
                    if (dayAdj.StartingIncomeDelta > 0)
                        events.Add(new GameSimEventPlayerIncomeGained((uint)dayAdj.StartingIncomeDelta));
                }
                if (dayAdj.StartingHealthDelta != 0)
                {
                    int nextHpMax = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.HealthMax, dayAdj.StartingHealthDelta, minBase: 1);
                    int curHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, nextHpMax);
                    int nextHp = dayAdj.StartingHealthDelta > 0
                        ? Math.Min(nextHpMax, curHp + dayAdj.StartingHealthDelta)
                        : Math.Clamp(curHp, 0, nextHpMax);
                    _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, nextHp);
                }
            }

            // 4) 跨天派发 OnDayStarted（必须 syncBoardDiffs: true，确保奥秘之书 Book of Secrets 等跨天生成的技能与属性变更立即同步客户端）
            var p1Day = BuildCorePlayerFromRun();
            var dayBatch = OutOfCombatController.OnDayStarted(
                p1Day, _repo, _rng, clearEndOfDayModifiers: false,
                currentEncounterId: _run.CurrentEncounterId,
                activeEncounterCard: _run.CurrentEncounterCoreCard);
            ApplyOutOfCombatBatch(p1Day, dayBatch, events, syncBoardDiffs: true, xpType: EExperienceType.Hour);

            // 5) 跨天 0 耗时保底官方奇遇（#31：旅行社 D2 / 盛大开业 D3 / 街头庆典 D5 / 神秘教派·传送门·漫展 D6 / 神秘盲盒 D8）
            EnqueueScheduledOfficialEventsForDay((int)_run.Day);

            // 6) 海克斯强化模式跨天节点（Day 4 / Day 7，以及 Day>=11 每 5 天追加彩阶）：登记待触发阶段，零小时消耗弹出三选一
            if (_run.CustomRules.SpecialModeId == ESpecialModeId.HextechAugments)
            {
                int nextStage = HextechAugmentCatalog.ResolveStageForDay((int)_run.Day, allowEndlessExtraStages: true);
                if (nextStage > _run.HextechStageIndex)
                    _run.PendingHextechStage = nextStage;
            }
        }

        bool isEnteringPvpHour = !newDay && _run.Hour == (uint)_mode.HoursInADay;
        var hourEffects = new List<IGameSimEvent>();

        // 2. B052-2：TTriggerOnHourStarted 已严格对齐官方机制移至三选一 Choice 界面点击选定/进入具体事件时触发（ExecuteEncounterCardSelection），
        //    此处仅结算刚结束的旧小时推进固定经验 ExperiencePerHour（+1 XP），绝不在退回 Choice 时提前触发汽水机/图章戒指等小时初被动。
        if (needAdvanceHourXp && _mode.ExperiencePerHour > 0)
        {
            GrantExperienceToList(hourEffects, _mode.ExperiencePerHour, EExperienceType.Hour);
        }

        // Wave 4A #1 极端边界保护：若进入 Hour 6 时小时推进经验触发了升级，暂不发送 RunHourChanged(6) 且回退旧小时先进入 LevelUp，
        // 避免客户端在非 Choice 态见到 Hour == HoursInADay 提前锁死 _waitForNewDayTransition。
        if (isEnteringPvpHour && _run.PendingLevelUp)
        {
            events.AddRange(hourEffects);
            _run.Hour = prevHourBeforeAdvance;
            _run.GainedAdvanceHourXpThisHour = true;
            _run.PendingAdvanceHourAfterLevelUp = true;
            SplitPendingSpawnedBeforeDeal(events, splitTarget);
            ConsumeNextPendingLevelUpToEvents(events, splitTarget);
            return;
        }

        // 系统性拆包守卫：若 OnDayStarted / OnHourStarted（如 Fishing Rod / Shovel / Port / Book of Secrets）
        // 在本小时切换前已发射 CardSpawned / PlayerSkillEquipped，在下发新小时 CardDealt（或 LevelUp）前先切出独立帧，
        // 彻底杜绝任何 Choice -> Choice / LevelUp 路径同包混发 CardSpawned + CardDealt；
        // 且对于非跨天推进，切出前置衍生卡帧时暂保 prevHourBeforeAdvance、将 RunHourChanged(targetHour) 留在第二包与 CardDealt 同发，
        // 既避免时钟提前跳动空货架，更彻底杜绝非 Choice 态（如 LevelUp/Encounter/Loot/Pedestal）提前出现 Hour == HoursInADay 导致裸端死锁。
        bool hasPendingSpawnBeforeDeal =
            events.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped) ||
            hourEffects.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);
        if (!newDay && hasPendingSpawnBeforeDeal && splitTarget != null)
        {
            uint targetHour = _run.Hour;
            _run.Hour = prevHourBeforeAdvance;
            events.AddRange(hourEffects);
            SplitPendingSpawnedBeforeDeal(events, splitTarget);
            _run.Hour = targetHour;
            events.Add(new GameSimEventRunHourChanged(_run.Hour));
        }
        else
        {
            events.Add(new GameSimEventRunHourChanged(_run.Hour));
            events.AddRange(hourEffects);
            SplitPendingSpawnedBeforeDeal(events, splitTarget);
        }

        // 4. 若小时推进时升级经验足够、有当日 0 耗时保底官方奇遇或到达海克斯阶段节点（Day 4/7），先把新小时的 Choice 现场压入 SuspendedStates 再进入子态，
        //    确保升级、保底奇遇与海克斯全部完成后弹栈恢复至新小时 Choice；Day 6/9/10 Hour 1 持对应探险门票时直接在 Choice 下发第 4 张探险入口卡。
        if (_run.PendingLevelUp || _run.PendingOpeningEventIds.Count > 0 || _run.PendingHextechStage > 0)
        {
            PushHourChoiceSnapshot();
            AdvanceAfterSubStateToEventsCore(events, splitTarget);
            return;
        }

        _run.SelectionsMadeInCurrentContext = 0;
        events.AddRange(DealHourEncountersAndClearActive());
    }

    private bool TryEndRunToEvents(List<IGameSimEvent> events, bool justFinishedPvp = false, bool triggeredFates = false)
        => TryEndRunToEventsCore(events, justFinishedPvp, triggeredFates, lastPvpWon: true);

    private bool TryEndRunToEventsCore(
        List<IGameSimEvent> events,
        bool justFinishedPvp,
        bool triggeredFates,
        bool lastPvpWon)
    {
        if (_runEnded) return true;

        int victories = (int)_run.Victories;
        int prestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
        int day = (int)_run.Day;
        var specialMode = _run.CustomRules.SpecialModeId;

        if (prestige <= 0 && _run.FatesUsed)
        {
            return CrownDefeat(events, prestige, day);
        }

        // Boss 车轮战：完成目标波次（默认 10 波）且（无里程碑 PvP 或已赢得该波次里程碑 PvP）即宣告胜利（D6-P1-14：输第 10 波里程碑 PvP 绝不误判夺冠）
        if (specialMode == ESpecialModeId.BossRush && !_run.CustomRules.IsEndlessEnabled)
        {
            int targetWaves = Math.Clamp(_run.CustomRules.BossRushTotalWaves, 1, BossRushCatalog.MaxTotalWaves);
            bool needFinalPvp = RequiresPvpOnDay((uint)day);
            if (_run.BossRushWavesCleared >= targetWaves && (!needFinalPvp || (justFinishedPvp && lastPvpWon)))
            {
                return CrownVictory(events, Math.Max(victories, _run.BossRushWavesCleared), day);
            }
            if (!triggeredFates && day > targetWaves + 5)
            {
                return CrownDefeat(events, prestige, day);
            }
            return false;
        }

        // 无尽延展模式（第 2 层开关或兼容 EndlessTower）：达到 10 胜/10 波时不强行终局，继续向 EndlessMaxDay（默认 99 层）攀登
        if (_run.CustomRules.IsEndlessEnabled)
        {
            if (victories >= _mode.VictoriesToWin && !_run.EndlessTenWinCelebrated)
            {
                _run.EndlessTenWinCelebrated = true;
                // BUG-N02：无尽模式首次达成 10 胜里程碑时立即按 RunId 幂等结算本地段位星（isConceded: false），
                // 避免后续继续爬塔至 Day 15+ 主动退出时颗粒无收；AccountStore 内置 RunId 去重确保终局绝不重复加星。
                if (_accounts != null && !string.IsNullOrWhiteSpace(_run.AccountId) && IsEligibleForLocalRank(_run, isConceded: false))
                {
                    try
                    {
                        var acc = _accounts.FindByAccountId(_run.AccountId);
                        if (acc != null)
                        {
                            _accounts.ApplyLocalRankForCompletedRun(acc, _run.RunId, victories);
                        }
                    }
                    catch { }
                }
                if (!_run.IsSandboxRun)
                {
                    string displayName = string.IsNullOrWhiteSpace(_run.Username) ? _run.AccountId : _run.Username;
                    _socialSink?.PublishSystemBroadcast(
                        lobbyId: null,
                        msgType: "endless_ten_win",
                        contentZh: $"【无尽爬塔】玩家 {displayName}（{_run.Hero}）已达成 10 胜，正继续挑战无尽高层！",
                        meta: new { accountId = _run.AccountId, day, victories });
                }
            }

            int endlessMaxDay = Math.Clamp(_run.CustomRules.EndlessMaxDay, 11, EndlessTowerScaler.DefaultMaxDay);
            if (!triggeredFates && (day > endlessMaxDay || (justFinishedPvp && day >= endlessMaxDay)))
            {
                return CrownVictory(events, victories, day);
            }
            return false;
        }

        var tourneyLobby = _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId);
        bool suppressTenWinForLastHumanStanding = false;
        bool forceLastHumanStandingWin = false;

        if (tourneyLobby != null && _run.CustomRules.LastHumanStandingMode)
        {
            var (totalHumans, survivingHumans) = _lobbies!.CountHumanStanding(
                tourneyLobby, _run.AccountId, _run, _sessions);
            if (totalHumans >= 2)
            {
                if (survivingHumans >= 2)
                    suppressTenWinForLastHumanStanding = true;
                else if (survivingHumans == 1 && prestige > 0)
                    forceLastHumanStandingWin = true;
            }
        }

        if (forceLastHumanStandingWin || (!suppressTenWinForLastHumanStanding && victories >= _mode.VictoriesToWin))
        {
            return CrownVictory(events, victories, day);
        }

        // 沙盒模式放宽最大天数至 99 天；标准模式打满第 25 天防异常无限挂起；
        // P1-36：triggeredFates=true 时豁免当回合天数上限判负，优先完成 Fates 复活演出
        int maxAllowedDay = _run.IsSandboxRun ? 99 : 25;
        if (!triggeredFates && (day > maxAllowedDay || (justFinishedPvp && day >= maxAllowedDay)))
        {
            return CrownDefeat(events, prestige, day);
        }

        return false;
    }

    /// <summary>
    /// 按官方 RunRewardLevels 口径计算单局结算宝箱数：
    ///   · Ranked：4 胜 = 1，7 胜 = 2，10 胜 = 3；
    ///   · Unranked / 其他模式：4+ 胜 = 1；
    ///   · 未满 4 胜或主动放弃（isConceded）= 0。
    /// </summary>
    public static int ComputeRunChestCount(EPlayMode playMode, int victories, bool isConceded = false)
    {
        if (isConceded || victories < 4) return 0;
        if (playMode == EPlayMode.Ranked)
        {
            if (victories >= 10) return 3;
            if (victories >= 7) return 2;
            return 1;
        }
        return 1;
    }

    private bool CrownVictory(List<IGameSimEvent> events, int victories, int day)
    {
        _run.State = ERunState.EndRunVictory;
        _runEnded = true;
        // G-11b（BUG-QZST）：终局前彻底清空残留遭遇/选区/刷新状态，防止 EndRunVictory 携带脏 PvP EncounterId 卡住结算场景加载；
        // 且先发 RunCompleted 填充 CompleteRunResult，再发 StateTransitioned(EndRunVictory, null) 触发 EndOfRun 场景切换。
        _run.CurrentEncounterId = null;
        _run.ParentEncounterTemplateId = null;
        _run.CurrentEncounterCoreCard = null;
        _run.SelectionSet.Clear();
        _run.ClearActiveReplacementSet(clearHandLock: true);
        _run.BaseRerollCost = null;
        _run.FreeFirstShopRerollPending = false;
        _run.RerollCost = 0;
        _run.RerollsRemaining = 0;
        _run.ZeroHourReturnAfterCombat = false;
        var result = BuildCompleteRunResult(isVictory: true, isConceded: false, victoriesOverride: victories);
        events.Add(new GameSimEventRunCompleted(result));
        events.Add(new GameSimEventStateTransitioned(ERunState.EndRunVictory, null));
        PublishEndRunRecords(isVictory: true, isConceded: false);
        RecordChallengeRunCompleted(isVictory: true, isConceded: false);
        Console.WriteLine($"[RunEngine] RUN END: VICTORY (mode={_run.CustomRules.SpecialModeId} wins={victories}/{_mode.VictoriesToWin} day={day} chests={result.ChestCount} passXp={result.XpEarned})");
        return true;
    }

    private bool CrownDefeat(List<IGameSimEvent> events, int prestige, int day)
    {
        _run.State = ERunState.EndRunDefeat;
        _runEnded = true;
        // G-11b（BUG-QZST）：终局前彻底清空残留遭遇/选区/刷新状态，先发 RunCompleted 再发 StateTransitioned。
        _run.CurrentEncounterId = null;
        _run.ParentEncounterTemplateId = null;
        _run.CurrentEncounterCoreCard = null;
        _run.SelectionSet.Clear();
        _run.ClearActiveReplacementSet(clearHandLock: true);
        _run.BaseRerollCost = null;
        _run.FreeFirstShopRerollPending = false;
        _run.RerollCost = 0;
        _run.RerollsRemaining = 0;
        _run.ZeroHourReturnAfterCombat = false;
        var result = BuildCompleteRunResult(isVictory: false, isConceded: false);
        events.Add(new GameSimEventRunCompleted(result));
        events.Add(new GameSimEventStateTransitioned(ERunState.EndRunDefeat, null));
        PublishEndRunRecords(isVictory: false, isConceded: false);
        RecordChallengeRunCompleted(isVictory: false, isConceded: false);
        Console.WriteLine($"[RunEngine] RUN END: DEFEAT (mode={_run.CustomRules.SpecialModeId} prestige={prestige} fatesUsed={_run.FatesUsed} day={day} wins={_run.Victories} chests={result.ChestCount} passXp={result.XpEarned})");
        return true;
    }

    /// <summary>
    /// 终局排行榜写入与全服荣耀播报（严格遵守沙盒三禁隔离：SandboxLab 绝不上榜、不播报）。
    /// </summary>
    private void PublishEndRunRecords(bool isVictory, bool isConceded)
    {
        if (_socialSink == null || _run.IsSandboxRun || _run.CustomRules.ShouldSkipCareerAndLeaderboard)
            return;
        if (string.IsNullOrWhiteSpace(_run.AccountId))
            return;

        try
        {
            var rules = _run.CustomRules;
            double mult = MutatorCatalog.CalculateTotalScoreMultiplier(rules.PresetId, rules.MutatorIds, extraMutators: GetEffectiveCustomMutators());
            if (_run.ActiveHextechIds.Count > 0)
            {
                mult = Math.Max(0.25, Math.Round(mult + HextechAugmentCatalog.ResolveSummary(_run.ActiveHextechIds).ScoreMultiplierDelta, 2));
            }
            int dayReached = (int)_run.Day;
            int victories = (int)_run.Victories;
            int defeats = (int)_run.Defeats;
            int prestigeRem = Math.Max(0, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 0));

            int rawScore = rules.SpecialModeId switch
            {
                ESpecialModeId.EndlessTower => dayReached * 150 + victories * 100 + prestigeRem * 10,
                ESpecialModeId.BossRush => _run.BossRushWavesCleared * 220 + victories * 100 + prestigeRem * 15 + (isVictory ? 500 : 0),
                ESpecialModeId.DailyChallenge => victories * 200 + prestigeRem * 25 + Math.Max(0, 15 - dayReached) * 20 + (isVictory ? 300 : 0),
                ESpecialModeId.HextechAugments => victories * 190 + dayReached * 35 + prestigeRem * 15 + _run.ActiveHextechIds.Count * 40 + (isVictory ? 280 : 0),
                _ => victories * 180 + dayReached * 30 + prestigeRem * 15 + (isVictory ? 250 : 0),
            };
            int finalScore = Math.Max(0, (int)Math.Round(rawScore * mult));

            // D6-P1-11 / Phase 0：统一由 GameModeCatalog 按 (Mode, IsEndless) 权威解析排行榜键，绝不串榜
            string modeKey = GameModeCatalog.ResolveLeaderboardModeKey(rules, IsTournamentRun());
            string seasonOrDateKey = modeKey switch
            {
                // 特殊模式 #3 修复：每日挑战终局落榜强制按今日 UTC+8 日期键归档，杜绝跨日写回昨日榜单
                "daily" => DailyChallengeSeedGenerator.GetTodayDateKeyUtc8(),
                "tournament" => "s2",
                _ => "2",
            };

            string displayName = string.IsNullOrWhiteSpace(_run.Username) ? _run.AccountId : _run.Username;
            string? mutatorsJson = rules.MutatorIds is { Count: > 0 }
                ? JsonSerializer.Serialize(rules.MutatorIds)
                : null;
            var boardSummary = _run.Cards.Values
                .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.Section != EInventorySection.Stash)
                .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
                .Select(c => new
                {
                    templateId = RunState.ResolveCoreTemplateId(c),
                    tier = c.Tier.ToString(),
                    enchantment = c.Enchantment?.ToString(),
                })
                .ToList();
            string boardJson = JsonSerializer.Serialize(boardSummary);

            // P1-7 / Phase 0 三轨隔离 + 纯视觉 Mod 0 污染旁路 + 历史版本覆写隔离：
            // 仅当挂载玩法 Mod（非 IsVisualOnly）、历史版本覆写或非默认自定义预设时跳过正式公平排行榜；纯视觉 Mod 正常入榜。
            bool hasGameplayMod = !string.IsNullOrEmpty(BazaarServer.Mods.ServerModHost.ComputeEffectiveModSetHashForSelection(BazaarCore.Mods.RunContentSelection.FromRules(rules), _modHost));
            bool skipOfficialLeaderboard = !IsTournamentRun() && (rules.ShouldSkipOfficialLeaderboard || hasGameplayMod);
            if (!skipOfficialLeaderboard && (!isConceded || victories >= 4 || rules.IsEndlessEnabled || modeKey == "tournament"))
            {
                _socialSink.RecordRunLeaderboard(new RunLeaderboardSubmission(
                    ModeKey: modeKey,
                    SeasonOrDateKey: seasonOrDateKey,
                    AccountId: _run.AccountId,
                    Username: displayName,
                    Hero: _run.Hero.ToString(),
                    Score: finalScore,
                    DayReached: dayReached,
                    Victories: victories,
                    Defeats: defeats,
                    ScoreMultiplier: mult,
                    MutatorsJson: mutatorsJson,
                    FinalBoardSummaryJson: boardJson,
                    RunId: _run.RunId,
                    ElapsedSeconds: ComputeRunElapsedSeconds(),
                    Prestige: prestigeRem));
            }

            if (isConceded) return;

            string? lobbyId = _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId)?.LobbyId;
            if (isVictory && IsTournamentRun())
            {
                _socialSink.PublishSystemBroadcast(
                    lobbyId,
                    "tournament_champion",
                    $"【锦标赛夺冠】玩家 {displayName}（{_run.Hero}）以 {victories} 胜夺得本场锦标赛冠军！",
                    new { accountId = _run.AccountId, victories, day = dayReached, score = finalScore });
            }
            else if (isVictory && rules.SpecialModeId == ESpecialModeId.BossRush)
            {
                _socialSink.PublishSystemBroadcast(
                    lobbyId: null,
                    "boss_rush_clear",
                    $"【Boss 车轮战】玩家 {displayName}（{_run.Hero}）连克 {_run.BossRushWavesCleared} 波传奇首领通关，得分 {finalScore}！",
                    new { accountId = _run.AccountId, waves = _run.BossRushWavesCleared, score = finalScore });
            }
            else if (isVictory && rules.SpecialModeId == ESpecialModeId.DailyChallenge)
            {
                _socialSink.PublishSystemBroadcast(
                    lobbyId: null,
                    "daily_victory",
                    $"【每日挑战】玩家 {displayName}（{_run.Hero}）通关 {seasonOrDateKey} 每日挑战，斩获 {finalScore} 分（{mult:0.##}x）！",
                    new { accountId = _run.AccountId, date = seasonOrDateKey, score = finalScore, mult });
            }
            else if (isVictory && victories >= 10)
            {
                _socialSink.PublishSystemBroadcast(
                    lobbyId,
                    "ten_win",
                    $"【荣耀十胜】玩家 {displayName}（{_run.Hero}）在第 {dayReached} 天达成 {victories} 胜完美吃鸡！",
                    new { accountId = _run.AccountId, victories, day = dayReached, mode = modeKey });
            }
            else if (rules.IsEndlessEnabled && dayReached >= 15)
            {
                _socialSink.PublishSystemBroadcast(
                    lobbyId: null,
                    "endless_finish",
                    $"【无尽爬塔】玩家 {displayName}（{_run.Hero}）止步第 {dayReached} 层（{victories} 胜），最终评分 {finalScore}！",
                    new { accountId = _run.AccountId, day = dayReached, victories, score = finalScore });
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RunEngine] 终局榜单/播报上报异常（已忽略）: {ex.Message}");
        }
    }

    // ── 卖 / 基座 / GM / 放弃 ───────────────────────────────────────────────

    private Outcome OnSell(SellCardCommand cmd)
    {
        if (_runEnded || _run.State is ERunState.Combat or ERunState.PVPCombat
            or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
        {
            LogBoardAudit("SellCard", cmd.InstanceId.Value, null, null, null, $"not allowed in state {_run.State}");
            return NotAllowed($"当前状态（{_run.State}）不允许出售卡牌");
        }
        string id = cmd.InstanceId.Value;
        if (!_run.Cards.TryGetValue(id, out var card))
        {
            LogBoardAudit("SellCard", id, null, null, null, "card not found");
            return NotFound("未找到要出售的卡牌：" + id);
        }
        if (card.Owner != ECombatantId.Player)
        {
            LogBoardAudit("SellCard", id, card.TemplateId.ToString(), $"{card.Section}:{card.Socket}", null, "not owned by player");
            return NotAllowed("无法出售非玩家拥有的卡牌：" + id);
        }
        if (_run.IsHandLockedNow && card.Section == EInventorySection.Hand)
        {
            LogBoardAudit("SellCard", id, card.TemplateId.ToString(), $"{card.Section}:{card.Socket}", null, "hand locked until pvp");
            return NotAllowed("手牌已被异界锁链焊死，完成今日对决后才可出售手牌区物品");
        }
        if (IsCardUnsellable(card))
        {
            LogBoardAudit("SellCard", id, card.TemplateId.ToString(), $"{card.Section}:{card.Socket}", null, "unsellable");
            var reject = NotAllowed($"该卡牌不可出售：{id}");
            if (card.Type == ECardType.Item)
                ReconcileAndVerifyBoardInvariants("SellUnsellableReject", reject.DirtyCardIds, reject.Events);
            reject.DirtyCardIds.Add(card.InstanceId);
            if (card.Type == ECardType.Item && card.Section.HasValue && card.Socket.HasValue)
                EmitMoveEventIfNotPresent(reject.Events, card.InstanceId, card.Section.Value, card.Socket.Value);
            return reject;
        }

        var o = new Outcome();
        if (card.Type == ECardType.Item)
        {
            ReconcileAndVerifyBoardInvariants("PreSell", o.DirtyCardIds, o.Events);
        }

        string fromLoc = $"{card.Section}:{card.Socket}";
        var coreCard = EnsureCoreCard(card);
        string? customSellEffect = coreCard.Template.CustomSellEffect;
        RunState.CardEntry? cloneSourceLeftmost = null;
        if (string.Equals(customSellEffect, "ExactCloneLeftmostItem", StringComparison.OrdinalIgnoreCase))
        {
            cloneSourceLeftmost = _run.Cards.Values
                .Where(c => c.Owner == ECombatantId.Player
                            && c.Type == ECardType.Item
                            && c.Section == EInventorySection.Hand
                            && !string.Equals(c.InstanceId, id, StringComparison.Ordinal))
                .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : int.MaxValue)
                .FirstOrDefault();

            if (cloneSourceLeftmost != null)
            {
                var leftCore = EnsureCoreCard(cloneSourceLeftmost);
                int neededWidth = leftCore.SlotWidth;
                _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
                _run.StashGrid.UnlockedMask = 1023;
                int handFreeAfterSell = _run.HandGrid.CountFreeUnlockedSlots()
                    + (card.Section == EInventorySection.Hand ? coreCard.SlotWidth : 0);
                int stashFreeAfterSell = _run.StashGrid.CountFreeUnlockedSlots()
                    + (card.Section == EInventorySection.Stash ? coreCard.SlotWidth : 0);
                if (handFreeAfterSell < neededWidth && stashFreeAfterSell < neededWidth)
                {
                    var reject = NotAllowed("手牌与背包均无足够空位容纳复制体，请先腾出空位后再出售镜影拓印仪。");
                    if (card.Type == ECardType.Item)
                        ReconcileAndVerifyBoardInvariants("SellCloneFullReject", reject.DirtyCardIds, reject.Events);
                    reject.DirtyCardIds.Add(card.InstanceId);
                    if (card.Type == ECardType.Item && card.Section.HasValue && card.Socket.HasValue)
                        EmitMoveEventIfNotPresent(reject.Events, card.InstanceId, card.Section.Value, card.Socket.Value);
                    return reject;
                }
            }
        }
        card.State = ECardState.Alive;
        coreCard.IsDestroyed = false;
        coreCard.IsDisabled = false;
        coreCard.FreezeMs = 0;
        if (card.Socket.HasValue && card.Type == ECardType.Item)
            coreCard.StartSlot = (int)card.Socket.Value;

        // P0-22：统一调用单一权威卖价函数（含 Value 与 DoubleEconomy），并先到账金币与 Custom_3 再触发卖卡钩子
        int goldBeforeSell = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int sell = _run.ResolveAuthoritativeSellPrice(card, _repo.GameMode.StandardPrices);
        if (_run.ActiveHextechIds.Contains("hex_p_obsidian_forging", StringComparer.OrdinalIgnoreCase) &&
            coreCard.NonTinyEnchantmentCount > 0)
        {
            sell += 10;
        }
        if (sell > 0)
        {
            _run.AddPlayerGold(sell);
        }
        int goldAfterSell = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);

        // 关键顺序：必须在把 card 从 HandGrid/StashGrid 摘除前，携带原始 StartSlot、已到账的 Gold 与货架卡调用 OutOfCombatController.OnCardSoldOrConsumed
        var p1Core = BuildCorePlayerFromRun();
        var selCards = CollectSelectionCoreCards();
        var soldBatch = OutOfCombatController.OnCardSoldOrConsumed(
            p1Core, coreCard, _repo, _rng, removeAfterTrigger: true,
            currentEncounterId: _run.CurrentEncounterId,
            activeEncounterCard: _run.CurrentEncounterCoreCard,
            selectionCards: selCards.Count > 0 ? selCards : null);

        // 先从权威网格与牌库摘除被卖卡（释放 Hand/Stash 槽位），再应用触发器产卡/属性变更增量
        RemoveOwnedEntryFromRun(card);
        ApplyOutOfCombatBatch(
            p1Core,
            soldBatch,
            o.Events,
            excludeRemovedInstanceId: id,
            syncBoardDiffs: false,
            xpType: EExperienceType.Item);

        if (sell > 0)
        {
            // P1-16：卖卡金币增长驱动 TTriggerOnPlayerAttributeChanged（仅传本次卖价入账差值，避免与 soldBatch 同帧扣金/加金混算）
            DispatchPlayerAttributeChanged("Gold", goldBeforeSell, goldAfterSell, o.Events);
        }
        RecordChallengeForCard("TTriggerOnCardSold", card);

        o.Events.Add(new GameSimEventCardSold(id, (uint)sell));
        o.Events.Add(new GameSimEventCardDisposed(id, ECardDisposalReason.Sold));

        // Part A 卖出原语 1：镜影拓印仪（ExactCloneLeftmostItem）——卖出后完全深拷贝最左侧物品并安全入格
        if (string.Equals(customSellEffect, "ExactCloneLeftmostItem", StringComparison.OrdinalIgnoreCase) && cloneSourceLeftmost != null)
        {
            var leftCore = EnsureCoreCard(cloneSourceLeftmost);
            string newCloneId = _shop.NewId("itm");
            var clonedCore = leftCore.DeepClonePermanent(newCloneId);
            var spawnedEntry = RegisterSpawnedCoreCard(clonedCore, EInventorySection.Hand, -1, emitSpawnEvent: true, o.Events);
            if (spawnedEntry != null)
            {
                if (!string.IsNullOrWhiteSpace(cloneSourceLeftmost.CustomCardId))
                    spawnedEntry.CustomCardId = cloneSourceLeftmost.CustomCardId;
                o.DirtyCardIds.Add(spawnedEntry.InstanceId);
                _run.VisualBindingsRevision++;
            }
        }
        // Part A 卖出原语 2：镜渊倒转仪（ReverseHandDirections）——仅对当前场上 Hand 中具备左右/最左/最右语义的物品实例永久反转方向，严格排除 Stash 背包
        else if (string.Equals(customSellEffect, "ReverseHandDirections", StringComparison.OrdinalIgnoreCase))
        {
            bool anyReversed = false;
            foreach (var handEntry in _run.Cards.Values)
            {
                if (handEntry.Owner != ECombatantId.Player
                    || handEntry.Type != ECardType.Item
                    || handEntry.Section != EInventorySection.Hand)
                    continue;
                var handCore = EnsureCoreCard(handEntry);
                if (!CardDirectionTextReverser.HasDirectionalSemantics(handCore))
                    continue;
                handCore.IsDirectionReversed = !handCore.IsDirectionReversed;
                o.DirtyCardIds.Add(handEntry.InstanceId);
                anyReversed = true;
            }
            if (anyReversed)
            {
                _run.VisualBindingsRevision++;
            }
        }
        // V4 卖出原语 3：坍缩奇点（ShrinkAllHandItems）——场上全部 2/3 格物品永久缩 1 档，全 1 格则全队核心属性永久 +25%
        else if (string.Equals(customSellEffect, "ShrinkAllHandItems", StringComparison.OrdinalIgnoreCase))
        {
            var handItems = _run.Cards.Values
                .Where(c => c.Owner == ECombatantId.Player
                            && c.Type == ECardType.Item
                            && c.Section == EInventorySection.Hand)
                .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
                .ToList();
            var bigItems = handItems
                .Where(e =>
                {
                    var hc = EnsureCoreCard(e);
                    return hc.EffectiveSize > CardSize.Small;
                })
                .ToList();

            if (bigItems.Count > 0)
            {
                foreach (var big in bigItems)
                {
                    var hc = EnsureCoreCard(big);
                    // B289 根治：单阶缩小优先走官方 21.0 标准 Tiny 属性，与镜子/绿幕 Tiny 分支完全对齐
                    if (!hc.IsTiny && hc.SizeOverride == null)
                    {
                        hc.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
                    }
                    else
                    {
                        hc.SizeOverride = hc.EffectiveSize == CardSize.Large ? CardSize.Medium : CardSize.Small;
                    }
                    hc.MarkAttributeDirty();
                    SyncEntrySizeFromCore(big, hc);
                    o.DirtyCardIds.Add(big.InstanceId);
                }
                _needsTailStateSyncThisCommand = true;
                _run.VisualBindingsRevision++;
            }
            else if (handItems.Count > 0)
            {
                string[] coreAttrs = ["DamageAmount", "ShieldApplyAmount", "BurnApplyAmount", "PoisonApplyAmount", "HealAmount"];
                foreach (var small in handItems)
                {
                    var hc = EnsureCoreCard(small);
                    bool boosted = false;
                    foreach (string attrKey in coreAttrs)
                    {
                        double curVal = hc.GetAttribute(attrKey, _repo.GameMode.StandardPrices);
                        if (curVal > 0)
                        {
                            double addBonus = Math.Max(1.0, Math.Round(curVal * 0.25));
                            hc.PermanentAdd[attrKey] = hc.PermanentAdd.GetValueOrDefault(attrKey, 0.0) + addBonus;
                            boosted = true;
                        }
                    }
                    if (!boosted)
                    {
                        hc.PermanentMult["CooldownMax"] = hc.PermanentMult.GetValueOrDefault("CooldownMax", 1.0) * 0.90;
                    }
                    hc.MarkAttributeDirty();
                    o.DirtyCardIds.Add(small.InstanceId);
                }
                _needsTailStateSyncThisCommand = true;
                _run.VisualBindingsRevision++;
            }
        }

        // 摘除、产卡与 AddPlayerGold(sell) 更新 Custom_3 后，必须基于最新玩家属性重算局外光环（如 Cash Cannon/Oinkment/Calcinator）并全盘同步
        RecalculateAurasAndSyncBoard(o.Events);
        ReconcileAndVerifyBoardInvariants("SellCard", o.DirtyCardIds, o.Events);
        LogBoardAudit("SellCard", id, card.TemplateId.ToString(), fromLoc, $"Sold(+{sell}g)");

        // V7-1.5 & P0-4 & P1-3：
        // 1) 在 Encounter/Pedestal/Loot 中卖卡只累计 PendingLevelUps，不在遭遇内打断；
        // 2) 在 Hour >= HoursInADay（Hour 6 PvP 桌面）卖卡同样延后至 PvP 跨天新日首态消费，防止裸客户端 ProcessLevelUpState 提前置死 _waitForNewDayTransition 导致软锁；
        // 3) 仅在 Hour < HoursInADay 的 Choice 态切入 LevelUp，且经 ExecutePostActionTransitionWithSplit 隔离卖卡衍生产卡与升级发牌。
        if (_run.PendingLevelUp && _run.State == ERunState.Choice && _run.Hour < (uint)_mode.HoursInADay)
        {
            ExecutePostActionTransitionWithSplit(o, next => TryEnterSuspendedLevelUp(next.Events));
        }

        return o;
    }

    private Outcome OnCommitPedestal(CommitToPedestalCommand cmd)
    {
        if (_runEnded || _run.State != ERunState.Pedestal)
            return NotAllowed($"当前状态（{_run.State}）不允许提交祭坛");

        string id = cmd.InstanceId.Value;
        if (string.IsNullOrEmpty(id))
            return NotFound("祭坛目标卡牌实例 ID 不能为空");
        if (!_run.Cards.TryGetValue(id, out var card) || card.Owner != ECombatantId.Player)
            return NotFound("未找到可提交祭坛的玩家卡牌：" + id);
        if (card.Type != ECardType.Item)
            return NotAllowed($"只有物品卡可提交至祭坛，当前类型为 {card.Type}");

        var o = new Outcome();
        var coreCard = EnsureCoreCard(card);
        string encId = _run.CurrentEncounterId ?? "";
        var pedPoolTpl = _pool.Get(encId);
        var pedCoreTpl = _repo.GetCard(encId);
        var criteria = pedCoreTpl?.SelectionCriteria ?? pedPoolTpl?.SelectionCriteria;
        var behavior = pedCoreTpl?.Behavior ?? pedPoolTpl?.Behavior;

        if (criteria != null)
        {
            var p1Check = BuildCorePlayerFromRun();
            var checkCtx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, p1Check, p1Check, _rng)
            {
                CurrentDay = (int)_run.Day,
                CurrentHour = (int)_run.Hour,
                CurrentEncounterId = encId,
            };
            if (!ValueAndConditionEvaluator.EvaluateCardCondition(criteria, coreCard, p1Check, checkCtx))
                return NotAllowed("该卡牌不满足当前祭坛的选择条件");
        }

        string behType = behavior?.Type ?? "";
        string encName = pedPoolTpl?.InternalName ?? pedCoreTpl?.InternalName ?? "";
        bool isTransformBehavior = string.Equals(behType, "TPedestalBehaviorTransform", StringComparison.OrdinalIgnoreCase);
        bool isUpgradeBehavior = string.Equals(behType, "TPedestalBehaviorUpgrade", StringComparison.OrdinalIgnoreCase);
        bool isEnchantBehavior = string.Equals(behType, "TPedestalBehaviorEnchant", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(behType, "TPedestalBehaviorEnchantRandom", StringComparison.OrdinalIgnoreCase);

        if (isTransformBehavior)
        {
            if (card.Tier == ETier.Legendary || coreCard.Template.DefaultTier == CardTier.Legendary)
                return NotAllowed("传奇品阶卡牌无法被变形");
            if (!TryApplyTransformPedestal(card, coreCard, behavior, o))
                return NotAllowed("该卡牌无法在此祭坛进行变形");
        }
        else
        {
            if (!isUpgradeBehavior && !isEnchantBehavior)
            {
                isEnchantBehavior = encName.Contains("Enchant", StringComparison.OrdinalIgnoreCase) || !CanCardUpgrade(card, out _);
            }

            if (!isEnchantBehavior)
            {
                // D2-P1-07：统一走 CanCardUpgrade（底层调用 BazaarCore CardInstance.CanUpgrade），放行 5 阶特例卡（如 Maker's Mark / 5 阶 Mod 卡），准确拦截缺高阶定义卡牌
                if (!CanCardUpgrade(card, out ETier nextTier))
                    return NotAllowed("该卡牌已达最高品阶，无法继续升阶");

                if (!string.IsNullOrEmpty(behavior?.TargetTier) &&
                    Enum.TryParse<ETier>(behavior.TargetTier, true, out var targetTier) &&
                    targetTier > card.Tier)
                {
                    var coreTargetTier = ShopEngine.ToCoreTier(targetTier);
                    if (coreCard.Template.Tiers != null && coreCard.Template.Tiers.ContainsKey(coreTargetTier.ToString()))
                    {
                        nextTier = targetTier;
                    }
                    else
                    {
                        return NotAllowed("该卡牌不支持目标升阶品阶");
                    }
                }

                UpgradeCardEntryToTier(card, nextTier, o.DirtyCardIds, o.Events);
                o.Events.Add(new GameSimEventPedestalActivated());
                o.Events.Add(new GameSimEventCardUpgraded(card.InstanceId, nextTier));

                var p1Core = BuildCorePlayerFromRun();
                var upgBatch = OutOfCombatController.OnCardUpgraded(
                    p1Core, coreCard, _repo, _rng, isFusion: false,
                    currentEncounterId: encId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard);
                ApplyOutOfCombatBatchWithDirty(p1Core, upgBatch, o.Events, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds);
            }
            else
            {
                var coreTpl = _repo.GetCard(RunState.ResolveCoreTemplateId(card));
                int maxEnchSlots = GetMaxEnchantmentSlots();
                var existingEnchs = coreCard.GetAllEnchantments();
                if (!TryPickPedestalEnchantment(behavior, coreTpl, card.Enchantment, out EEnchantmentType chosen, out string? rejectReason, existingEnchs, maxEnchSlots))
                    return NotAllowed(rejectReason ?? "该卡牌不支持当前祭坛附魔或已拥有相同附魔");
                var pedEnchEvents = new List<IGameSimEvent>(1);
                var pedMut = EnchantmentConvergenceHub.ApplyToEntry(
                    _run,
                    card,
                    chosen.ToString(),
                    DurationTarget.Permanent,
                    preventOverride: false,
                    maxSlotsOverride: maxEnchSlots,
                    events: pedEnchEvents,
                    emitCardEnchantedEvent: true);
                if (!pedMut.Applied)
                    return NotAllowed(rejectReason ?? "该卡牌不支持当前祭坛附魔或已拥有相同附魔");

                o.Events.Add(new GameSimEventPedestalActivated());
                if (pedEnchEvents.Count > 0)
                {
                    o.Events.AddRange(pedEnchEvents);
                }
                else
                {
                    o.Events.Add(new GameSimEventCardEnchanted
                    {
                        InstanceId = card.InstanceId,
                        EnchantmentType = card.Enchantment,
                        IsReverted = false,
                    });
                }

                var p1Core = BuildCorePlayerFromRun();
                var enchBatch = OutOfCombatController.OnCardEnchanted(
                    p1Core, coreCard, _repo, _rng,
                    currentEncounterId: encId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard);
                ApplyOutOfCombatBatchWithDirty(p1Core, enchBatch, o.Events, syncBoardDiffs: true, dirtyCardIds: o.DirtyCardIds);
            }
        }

        _run.SelectionsMadeInCurrentContext++;
        string? exitingStepId = _run.CurrentEncounterId;
        string? exitingRootId = _run.ParentEncounterTemplateId ?? exitingStepId;
        TriggerOnEncounterExited(_run.CurrentEncounterId, o.Events);
        FlushPendingEncounterExitXp(o.Events);
        _run.CurrentEncounterCoreCard = null;
        // P2-16：变形祭坛已删除旧卡并标脏新卡，不得再把已删旧 card.InstanceId 残留写入 o.DirtyCardIds
        if (!isTransformBehavior)
            o.DirtyCardIds.Add(card.InstanceId);
        ReconcileAndVerifyBoardInvariants("Pedestal", o.DirtyCardIds, o.Events);
        if (!isTransformBehavior)
            LogBoardAudit("Pedestal", card.InstanceId, card.TemplateId.ToString(), $"{card.Section}:{card.Socket}", $"{card.Tier}/{card.Enchantment}");
        Guid? nextOnExit = _run.SelectionRules.NextEncounterOnExit;
        bool hasNextEnc = nextOnExit is Guid ng && ng != Guid.Empty && (_pool.IsAssetValid(ng.ToString()) || _repo.GetCard(ng.ToString()) != null);
        if (!hasNextEnc)
        {
            _run.ParentEncounterTemplateId = null;
            ActivateEncounterCard(null, selectedCard: null, o.Events, emitPurchaseIfSelected: false);
            ClearInactiveRerollRulesForExit();
        }

        // P2-32：若 Pedestal 存在 NextEncounterOnExit 跳往 EventEncounter / PedestalEncounter，
        // 先定格第一帧祭坛结算 GameSim（PreSplitGameSim），再把下一跳转换事件写入 SecondaryGameSimEvents，
        // 交由 GameServerEndpoints 拆分为两条独立 NetMessageGameSim，彻底规避客户端 PedestalState 吞并跳转并强清 CurrentEncounterId。
        if (hasNextEnc && nextOnExit is Guid chainedNextGuid)
        {
            string chainedNextId = chainedNextGuid.ToString();
            string? nextTypeStr = _pool.Get(chainedNextId)?.Type ?? _repo.GetCard(chainedNextId)?.Type;
            var nextCardType = ShopEngine.ParseCardType(nextTypeStr);
            if (nextCardType is ECardType.EventEncounter or ECardType.PedestalEncounter)
            {
                var preExtraCards = o.ExtraSimCards.Count > 0 ? o.ExtraSimCards : null;
                o.PreSplitGameSim = _run.BuildFullGameSim(o.Events, preExtraCards);
                var chainedOutcome = new Outcome();
                ExitEncounterOrAdvance(chainedOutcome, nextOnExit, exitingRootId, exitingStepId);
                if (chainedOutcome.PreSplitGameSim != null)
                {
                    o.AdditionalPreSplitGameSims ??= new List<GameSim>();
                    o.AdditionalPreSplitGameSims.Add(chainedOutcome.PreSplitGameSim);
                }
                if (chainedOutcome.AdditionalPreSplitGameSims is { Count: > 0 })
                {
                    o.AdditionalPreSplitGameSims ??= new List<GameSim>();
                    o.AdditionalPreSplitGameSims.AddRange(chainedOutcome.AdditionalPreSplitGameSims);
                }
                o.SecondaryGameSimEvents = chainedOutcome.SecondaryGameSimEvents ?? chainedOutcome.Events;
                return o;
            }
        }

        // B012 / B015：若祭坛升阶/附魔/变形触发了 CardSpawned 或 PlayerSkillEquipped 且退场会发新货架 CardDealt，
        // 必须在 StateTransitioned 之后拆出 CardDealt（包 1 保有 CardUpgraded/CardEnchanted + CardSpawned + StateTransitioned 且 SelectionSet=[]，
        // 包 2 纯发 CardDealt），既杜绝 CardSpawned+CardDealt 同包混发，又保证原版 PedestalState.OnGameSimMessage 拿到 stateEvt 正常播放升级动画！
        ExecutePedestalExitWithSplit(o, next => ExitEncounterOrAdvance(next, nextOnExit, exitingRootId, exitingStepId));
        return o;
    }

    private void ExecutePedestalExitWithSplit(Outcome o, Action<Outcome> transitionAction)
    {
        bool hasPreSpawnOrSkill = o.Events.Any(e => e is GameSimEventCardSpawned or GameSimEventPlayerSkillEquipped);
        if (!hasPreSpawnOrSkill || o.PreSplitGameSim != null)
        {
            transitionAction(o);
            return;
        }

        var nextOutcome = new Outcome();
        transitionAction(nextOutcome);

        // 若退场直接进入真实战斗，保持三段式战斗序列完整并将祭坛前置事件并入 CombatSpawnSim
        if (nextOutcome.CombatSpawnSim != null || nextOutcome.Combat != null || nextOutcome.CombatDespawnSim != null)
        {
            if (nextOutcome.CombatSpawnSim != null && o.Events.Count > 0)
            {
                for (int i = 0; i < o.Events.Count; i++)
                    nextOutcome.CombatSpawnSim.Events.Insert(i, o.Events[i]);
            }
            o.Events.AddRange(nextOutcome.Events);
            o.CombatSpawnSim = nextOutcome.CombatSpawnSim;
            o.Combat = nextOutcome.Combat;
            o.CombatDespawnSim = nextOutcome.CombatDespawnSim;
            foreach (string id in nextOutcome.DirtyCardIds) o.DirtyCardIds.Add(id);
            if (nextOutcome.ExtraSimCards.Count > 0) o.ExtraSimCards.AddRange(nextOutcome.ExtraSimCards);
            o.ForceStateSync |= nextOutcome.ForceStateSync;
            o.AppendStateSyncAtTail |= nextOutcome.AppendStateSyncAtTail;
            return;
        }

        // 若内部过渡自身已执行了嵌套拆包（如跨天 StartOfDay 产卡 + 发牌），将祭坛前置事件前置并入其第一包 PreSplitGameSim
        if (nextOutcome.PreSplitGameSim != null)
        {
            var mergedPreEvents = new List<IGameSimEvent>(o.Events.Count + nextOutcome.PreSplitGameSim.Events.Count);
            mergedPreEvents.AddRange(o.Events);
            mergedPreEvents.AddRange(nextOutcome.PreSplitGameSim.Events);
            nextOutcome.PreSplitGameSim.Events = mergedPreEvents;
            o.PreSplitGameSim = nextOutcome.PreSplitGameSim;
            if (nextOutcome.AdditionalPreSplitGameSims is { Count: > 0 })
            {
                o.AdditionalPreSplitGameSims ??= new List<GameSim>();
                o.AdditionalPreSplitGameSims.AddRange(nextOutcome.AdditionalPreSplitGameSims);
            }
            o.SecondaryGameSimEvents = nextOutcome.SecondaryGameSimEvents ?? nextOutcome.Events;
            foreach (string id in nextOutcome.DirtyCardIds) o.DirtyCardIds.Add(id);
            if (nextOutcome.ExtraSimCards.Count > 0) o.ExtraSimCards.AddRange(nextOutcome.ExtraSimCards);
            o.ForceStateSync |= nextOutcome.ForceStateSync;
            o.AppendStateSyncAtTail |= nextOutcome.AppendStateSyncAtTail;
            return;
        }

        int firstDealIdx = nextOutcome.Events.FindIndex(e => e is GameSimEventCardDealt);
        if (firstDealIdx < 0)
        {
            o.Events.AddRange(nextOutcome.Events);
            foreach (string id in nextOutcome.DirtyCardIds) o.DirtyCardIds.Add(id);
            if (nextOutcome.ExtraSimCards.Count > 0) o.ExtraSimCards.AddRange(nextOutcome.ExtraSimCards);
            o.ForceStateSync |= nextOutcome.ForceStateSync;
            o.AppendStateSyncAtTail |= nextOutcome.AppendStateSyncAtTail;
            return;
        }

        var preEvents = new List<IGameSimEvent>(o.Events.Count + nextOutcome.Events.Count);
        preEvents.AddRange(o.Events);
        var dealEvents = new List<IGameSimEvent>(nextOutcome.Events.Count);
        var dealtIds = new HashSet<string>(StringComparer.Ordinal);
        GameSimEventStateTransitioned? encounterTransitionToReplay = null;

        for (int i = 0; i < nextOutcome.Events.Count; i++)
        {
            var ev = nextOutcome.Events[i];
            if (ev is GameSimEventCardDealt dl)
            {
                dealEvents.Add(dl);
                if (!string.IsNullOrEmpty(dl.InstanceId))
                    dealtIds.Add(dl.InstanceId);
                continue;
            }

            bool isPreFrameLifecycle =
                ev is GameSimEventStateTransitioned
                    or GameSimEventRunHourChanged
                    or GameSimEventRunDayChanged
                    or GameSimEventSocketsUnlocked
                    or GameSimEventInterruptStateEntered
                    or GameSimEventInterruptStateExited
                    or GameSimEventBoardOverridden
                    or GameSimEventCardDisposed
                    or GameSimEventPlayerExperienceGained
                    or GameSimEventPlayerIncomeGained
                    or GameSimEventPlayerPrestigeChanged
                    or GameSimEventCardSpawned
                    or GameSimEventPlayerSkillEquipped;

            if (i < firstDealIdx || isPreFrameLifecycle)
            {
                preEvents.Add(ev);
                if (ev is GameSimEventStateTransitioned st &&
                    st.ToState == ERunState.Encounter &&
                    !string.IsNullOrEmpty(st.CurrentEncounterId))
                {
                    encounterTransitionToReplay = st;
                }
            }
            else
            {
                dealEvents.Add(ev);
            }
        }

        // 原版 PedestalState.cs:66 在包 1 末尾会先清空 Data.CurrentEncounterId = null 再切状态；
        // 若退场目标是有 CurrentEncounterId 的父遭遇（ERunState.Encounter），在包 2 头部补发一次 StateTransitioned 以恢复 CurrentEncounterId
        if (encounterTransitionToReplay != null)
        {
            dealEvents.Insert(0, new GameSimEventStateTransitioned(
                encounterTransitionToReplay.ToState,
                encounterTransitionToReplay.CurrentEncounterId));
        }

        var savedSelectionSet = new List<string>(_run.SelectionSet);
        var detachedDealtEntries = new List<(string Id, RunState.CardEntry Entry)>(dealtIds.Count);
        try
        {
            _run.SelectionSet.RemoveAll(id => dealtIds.Contains(id));
            foreach (string dId in dealtIds)
            {
                if (_run.Cards.Remove(dId, out var entry))
                    detachedDealtEntries.Add((dId, entry));
            }

            var preExtraCards = o.ExtraSimCards.Count > 0 ? o.ExtraSimCards : null;
            o.PreSplitGameSim = _run.BuildFullGameSim(preEvents, preExtraCards);
            o.ExtraSimCards.Clear();
        }
        finally
        {
            foreach (var (dId, entry) in detachedDealtEntries)
                _run.Cards[dId] = entry;
            _run.SelectionSet.Clear();
            _run.SelectionSet.AddRange(savedSelectionSet);
        }

        o.Events.Clear();
        o.SecondaryGameSimEvents = new List<IGameSimEvent>(dealEvents);
        foreach (string id in nextOutcome.DirtyCardIds) o.DirtyCardIds.Add(id);
        if (nextOutcome.ExtraSimCards.Count > 0) o.ExtraSimCards.AddRange(nextOutcome.ExtraSimCards);
        o.ForceStateSync |= nextOutcome.ForceStateSync;
        o.AppendStateSyncAtTail |= nextOutcome.AppendStateSyncAtTail;
    }

    private bool TryApplyTransformPedestal(
        RunState.CardEntry oldEntry,
        CardInstance coreCard,
        RuleNode? behavior,
        Outcome o)
    {
        if (oldEntry.Tier == ETier.Legendary || coreCard.Template.DefaultTier == CardTier.Legendary)
            return false;

        var p1Core = BuildCorePlayerFromRun();
        var liveCard = p1Core.Hand.Cards.FirstOrDefault(c => c.InstanceId == oldEntry.InstanceId)
                    ?? p1Core.Stash.Cards.FirstOrDefault(c => c.InstanceId == oldEntry.InstanceId);
        if (liveCard == null) return false;

        RuleNode spawnCtx = behavior?.SpawnContext ?? new RuleNode
        {
            Type = "TSpawnContextQuery",
            SelectionMethod = "Random",
            Limit = new RuleNode { Type = "TFixedValue", RawValueNode = System.Text.Json.JsonSerializer.SerializeToElement(1.0) },
            Behaviors =
            [
                new RuleNode { Type = "TSpawnBehaviorInheritSize", Inherits = true },
                new RuleNode { Type = "TSpawnBehaviorInheritTier", Inherits = true },
            ],
        };

        var pedestalArchetypeResolver = ResolveOutOfCombatArchetypeResolver();
        // D1-P1-12：祭坛变形处于局外非战斗场景，opponentPlayer 必须传 null（严禁传 p1Core 污染对手语义），并透传 VisitedEncounterIds
        var txCtx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, p1Core, null, _rng)
        {
            LocalPlayerId = p1Core.PlayerId,
            CurrentDay = (int)_run.Day,
            CurrentHour = (int)_run.Hour,
            CurrentEncounterId = _run.CurrentEncounterId,
            VisitedEncounterIds = BuildAllVisitedEncounterIds(),
            PlayMode = _run.PlayMode.ToString(),
            SelfCard = liveCard,
            TriggerSourceCard = liveCard,
            TriggerTargetCard = liveCard,
            ArchetypeResolver = pedestalArchetypeResolver,
            CustomRules = _run.CustomRules,
        };

        var spawned = SpawnQueryEngine.SpawnCards(
            spawnCtx,
            txCtx,
            defaultCountOverride: 1,
            ownedMaxTiers: null,
            validAssetIds: _pool.WhitelistEnabled ? _pool.GetEffectiveValidAssetIds() : null,
            archetypeResolver: pedestalArchetypeResolver,
            rules: _run.CustomRules);
        var replacement = spawned.FirstOrDefault(c =>
            c.Template.DefaultTier != CardTier.Legendary &&
            !string.Equals(c.Template.Id, liveCard.Template.Id, StringComparison.OrdinalIgnoreCase))
            ?? spawned.FirstOrDefault(c => c.Template.DefaultTier != CardTier.Legendary);
        if (replacement == null)
            return false;

        // D1-P1-12 + Layer 1A：与 TActionCardTransform 统一调用 CopyTransformRetentionFrom + RefillAmmoToMax()，
        // 传入当前对局 MaxEnchantmentSlots 融合保留原卡合法主/副附魔与 AllEnchanted 新生附魔
        bool disableEnchInherit = spawnCtx.Behaviors != null && spawnCtx.Behaviors.Any(b =>
            b.Type == "TSpawnBehaviorInheritEnchantment" && b.Inherits == false);
        replacement.CopyTransformRetentionFrom(
            liveCard,
            DurationTarget.Permanent,
            inheritEnchantment: !disableEnchInherit,
            maxEnchantmentSlots: GetMaxEnchantmentSlots());
        replacement.RefillAmmoToMax();

        var oldSec = oldEntry.Section;
        int oldSlot = oldEntry.Socket.HasValue ? (int)oldEntry.Socket.Value : liveCard.StartSlot;
        bool wasInHand = oldSec != EInventorySection.Stash;
        var prevPlayerAttrSnap = new Dictionary<string, double>(p1Core.Attributes, StringComparer.OrdinalIgnoreCase);

        // P2-16：先在 p1Core 中将 liveCard 替换为 replacement，并复用 AbilityExecutor 执行旧卡 Template.Transform.Abilities 与 behavior.Abilities
        p1Core.Hand.Remove(liveCard);
        p1Core.Stash.Remove(liveCard);
        replacement.IsCombatTemporary = false;
        replacement.TransformedFromInstanceId = null;
        if (wasInHand)
        {
            if (!p1Core.Hand.TryPlaceOrShift(replacement, oldSlot))
                p1Core.Hand.TryAddAuto(replacement);
        }
        else
        {
            if (!p1Core.Stash.TryPlaceOrShift(replacement, oldSlot))
                p1Core.Stash.TryAddAuto(replacement);
        }

        var postTransformCtx = txCtx.WithCards(replacement, liveCard, replacement);
        if (liveCard.Template.Transform?.Abilities is { Count: > 0 } transformAbilities)
        {
            foreach (var tAb in transformAbilities.Values)
            {
                if (tAb.Action == null) continue;
                if (!ValueAndConditionEvaluator.EvaluatePrerequisites(tAb.Prerequisites, postTransformCtx))
                    continue;
                AbilityExecutor.ExecuteAction(tAb.Action, replacement, postTransformCtx);
            }
        }

        if (behavior?.Abilities is { Count: > 0 } behaviorAbilities)
        {
            var pedSource = _run.CurrentEncounterCoreCard ?? replacement;
            var behCtx = txCtx.WithCards(pedSource, pedSource, replacement);
            foreach (var bAb in behaviorAbilities.Values)
            {
                if (bAb.Action == null) continue;
                if (!ValueAndConditionEvaluator.EvaluatePrerequisites(bAb.Prerequisites, behCtx))
                    continue;
                AbilityExecutor.ExecuteAction(bAb.Action, pedSource, behCtx);
            }
        }

        // 将 Transform.Abilities / behavior.Abilities 对玩家属性（如 Chunk of Lead 生金、加血/声望/经验等）的增量同步回 RunState
        foreach (var (attrKey, newVal) in p1Core.Attributes)
        {
            double oldVal = prevPlayerAttrSnap.GetValueOrDefault(attrKey, 0.0);
            int delta = (int)Math.Round(newVal - oldVal);
            if (delta == 0) continue;
            if (attrKey.Equals("Experience", StringComparison.OrdinalIgnoreCase) && delta > 0)
            {
                GrantExperienceWithSourceToList(o.Events, delta, EExperienceType.Hour, replacement.InstanceId);
                continue;
            }
            if (attrKey.Equals("Gold", StringComparison.OrdinalIgnoreCase))
            {
                MutatePlayerGold(delta, o.Events, trackCustom3OnGain: true);
                continue;
            }
            if (attrKey.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
            {
                MutatePlayerHealthMax(delta, o.Events);
                continue;
            }
            if (!Enum.TryParse<EPlayerAttributeType>(attrKey, true, out var pa)) continue;
            int cur = _run.PlayerAttributes.GetValueOrDefault(pa, 0);
            int? minBase = pa switch
            {
                EPlayerAttributeType.Gold or EPlayerAttributeType.Prestige or EPlayerAttributeType.Experience => 0,
                EPlayerAttributeType.HealthMax => 1,
                _ => null,
            };
            // SA-01：收敛至 AdjustBasePlayerAttribute，避免存在光环/限时层时变形祭坛属性增量绕过基础层
            int next = _run.AdjustBasePlayerAttribute(pa, delta, minBase);
            if (next == cur) continue;
            if (pa == EPlayerAttributeType.Income && delta > 0)
                o.Events.Add(new GameSimEventPlayerIncomeGained((uint)delta));
            else if (pa == EPlayerAttributeType.Prestige)
                o.Events.Add(new GameSimEventPlayerPrestigeChanged(next - cur));
        }

        _run.TrackReagentTransformIfApplicable(coreCard, oldEntry);
        RemoveOwnedEntryFromRun(oldEntry);
        _run.HandGrid.Remove(liveCard);
        _run.StashGrid.Remove(liveCard);

        var newEntry = RegisterSpawnedCoreCard(replacement, oldSec, oldSlot, emitSpawnEvent: false, o.Events);
        o.Events.Add(new GameSimEventPedestalActivated());
        if (newEntry != null)
        {
            o.DirtyCardIds.Add(newEntry.InstanceId);
            o.Events.Add(new GameSimEventCardTransformed(
                "ped_" + oldEntry.InstanceId,
                oldEntry.InstanceId,
                [
                    new SimEventCardTransformation(
                        newEntry.InstanceId,
                        newEntry.TemplateId.ToString(),
                        newEntry.Type,
                        ECombatantId.Player,
                        newEntry.Section,
                        newEntry.Socket)
                ]));
        }
        else
        {
            o.Events.Add(new GameSimEventCardDisposed(oldEntry.InstanceId, ECardDisposalReason.Cleared));
        }

        // P2-16：派发 OutOfCombatController.OnCardTransformed 并重算全局局外光环与盘面同步
        var p1After = BuildCorePlayerFromRun();
        var trBatch = OutOfCombatController.OnCardTransformed(
            p1After,
            liveCard,
            replacement,
            _repo,
            _rng,
            currentEncounterId: _run.CurrentEncounterId,
            activeEncounterCard: _run.CurrentEncounterCoreCard);
        ApplyOutOfCombatBatchWithDirty(p1After, trBatch, o.Events, syncBoardDiffs: false, dirtyCardIds: o.DirtyCardIds);
        RecalculateAurasAndSyncBoard(o.Events, o.DirtyCardIds);
        if (newEntry != null)
            LogBoardAudit("PedestalTransform", newEntry.InstanceId, newEntry.TemplateId.ToString(), $"{oldSec}:{oldSlot}", $"{newEntry.Section}:{newEntry.Socket}");
        else
            LogBoardAudit("PedestalTransformDroppedFullBoard", oldEntry.InstanceId, replacement.Template.Id, $"{oldSec}:{oldSlot}", $"DroppedFull(w={replacement.SlotWidth})");
        return true;
    }

    /// <summary>
    /// P0-17：校验祭坛附魔合法性（模板 Enchantments 白名单 + 禁止重复应用同附魔），
    /// 合法时选出最终附魔并返回 true，否则返回 false 与明确拒单原因，杜绝非法附魔与静默脱节。
    /// </summary>
    private bool TryPickPedestalEnchantment(
        RuleNode? behavior,
        BazaarCore.Models.CardTemplate? cardTpl,
        EEnchantmentType? currentEnchantment,
        out EEnchantmentType chosen,
        out string? rejectReason,
        IReadOnlyCollection<string>? existingEnchantments = null,
        int? maxEnchantmentSlots = null)
    {
        chosen = default;
        rejectReason = null;

        HashSet<string>? eligibleKeys = null;
        if (cardTpl != null)
        {
            eligibleKeys = cardTpl.Enchantments?.Keys
                .Where(k => Enum.TryParse<EEnchantmentType>(k, true, out _))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (eligibleKeys.Count == 0)
            {
                rejectReason = "该卡牌不支持任何附魔";
                return false;
            }
        }

        if (behavior != null &&
            string.Equals(behavior.Type, "TPedestalBehaviorEnchant", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(behavior.Enchantment) ||
                !Enum.TryParse<EEnchantmentType>(behavior.Enchantment, true, out var fixedEnch))
            {
                rejectReason = "祭坛未配置有效的定向附魔类型";
                return false;
            }
            if (eligibleKeys != null && !eligibleKeys.Contains(fixedEnch.ToString()))
            {
                rejectReason = $"该卡牌不支持 {fixedEnch} 附魔";
                return false;
            }
            bool alreadyHasFixed = (currentEnchantment.HasValue && currentEnchantment.Value == fixedEnch)
                || (existingEnchantments != null && existingEnchantments.Any(e => string.Equals(e, fixedEnch.ToString(), StringComparison.OrdinalIgnoreCase)));
            if (alreadyHasFixed)
            {
                rejectReason = $"该卡牌已拥有 {fixedEnch} 附魔，无法重复附魔";
                return false;
            }
            chosen = fixedEnch;
            return true;
        }

        if (behavior != null &&
            string.Equals(behavior.Type, "TPedestalBehaviorEnchantRandom", StringComparison.OrdinalIgnoreCase))
        {
            var rawWeighted = behavior.GetWeightedEnchantments();
            if (rawWeighted.Count > 0)
            {
                var pool = rawWeighted
                    .Where(w => Enum.TryParse<EEnchantmentType>(w.Enchantment, true, out _))
                    .Where(w => eligibleKeys == null || eligibleKeys.Contains(w.Enchantment))
                    .Where(w => (!currentEnchantment.HasValue || !w.Enchantment.Equals(currentEnchantment.Value.ToString(), StringComparison.OrdinalIgnoreCase))
                                && (existingEnchantments == null || !existingEnchantments.Any(e => string.Equals(e, w.Enchantment, StringComparison.OrdinalIgnoreCase))))
                    .ToList();

                if (pool.Count == 0)
                {
                    // BUG-2VQG：多附魔模式（MaxEnchantmentSlots > 1，如无限/多附魔词条或海克斯）下，
                    // 当艺术家（The Artist）等 12 项随机加权附魔池全部已被物品持有时，不再直接返回 NotAllowed 导致软锁，
                    // 而是平滑落入下方模板全量 eligibleKeys 池（含第 13 项 Golden）完成附魔；
                    // 若全部 13 项均已持有则由下方 eligibleKeys 明确拒单，单附魔模式（<= 1）维持严格随机池语义不变。
                    int effectiveMaxSlots = maxEnchantmentSlots ?? GetMaxEnchantmentSlots();
                    if (effectiveMaxSlots <= 1)
                    {
                        rejectReason = "该卡牌没有可应用的新随机附魔";
                        return false;
                    }
                }
                else
                {
                    double sum = pool.Sum(p => Math.Max(0.0, p.Weight));
                    var pedRng = _rr.Stream(DailyChallengeSeedGenerator.StreamPedestalEnchant) ?? _rng;
                    if (sum > 0)
                    {
                        double roll = pedRng.NextDouble() * sum;
                        double acc = 0;
                        foreach (var p in pool)
                        {
                            acc += Math.Max(0.0, p.Weight);
                            if (roll <= acc && Enum.TryParse<EEnchantmentType>(p.Enchantment, true, out var picked))
                            {
                                chosen = picked;
                                return true;
                            }
                        }
                    }
                    if (Enum.TryParse<EEnchantmentType>(pool[pedRng.Next(pool.Count)].Enchantment, true, out var fb))
                    {
                        chosen = fb;
                        return true;
                    }
                    rejectReason = "随机附魔解析失败";
                    return false;
                }
            }
        }

        if (eligibleKeys is { Count: > 0 })
        {
            var list = eligibleKeys
                .Where(k => !string.Equals(k, "Tiny", StringComparison.OrdinalIgnoreCase))
                .Where(k => (!currentEnchantment.HasValue || !k.Equals(currentEnchantment.Value.ToString(), StringComparison.OrdinalIgnoreCase))
                            && (existingEnchantments == null || !existingEnchantments.Any(e => string.Equals(e, k, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            if (list.Count == 0)
            {
                rejectReason = "该卡牌已拥有全部可用附魔，无法重复附魔";
                return false;
            }
            var pedRng = _rr.Stream(DailyChallengeSeedGenerator.StreamPedestalEnchant) ?? _rng;
            string picked = list[pedRng.Next(list.Count)];
            if (Enum.TryParse<EEnchantmentType>(picked, true, out var res))
            {
                chosen = res;
                return true;
            }
        }

        rejectReason = "该卡牌没有可用的附魔选项";
        return false;
    }

    private Outcome OnCheat(CheatCommand cmd)
    {
        var o = new Outcome();
        var a = cmd.Args ?? new List<string>();
        if (a.Count == 0 || string.IsNullOrWhiteSpace(a[0]))
            return NotAllowed("调试指令不能为空");

        string sub = a[0].ToLowerInvariant();
        if (sub != "restart" && (_runEnded || _run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown))
            return NotAllowed($"对局已结束（{_run.State}），无法执行调试指令 '{sub}'");

        switch (sub)
        {
            case "gold":
                if (a.Count <= 1 || !int.TryParse(a[1], out int g) || g < 0)
                    return NotAllowed("gold 参数无效，请输入非负整数");
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, g);
                break;
            case "day":
                if (a.Count <= 1 || !uint.TryParse(a[1], out uint d) || d < 1 || d > 99)
                    return NotAllowed("day 参数无效，范围应为 1~99");
                _run.Day = d;
                _run.VisitedDayEncounterIds.Clear();
                _run.ClearOfferedDayEncounters();
                _run.PendingPvpGhost = null;
                _run.CurrentPvpOpponent = null;
                o.Events.Add(new GameSimEventRunDayChanged(d));
                break;
            case "hour":
                if (a.Count <= 1 || !uint.TryParse(a[1], out uint h) || h < 1 || h > (uint)Math.Max(1, _mode.HoursInADay))
                    return NotAllowed($"hour 参数无效，范围应为 1~{Math.Max(1, _mode.HoursInADay)}");
                _run.Hour = h;
                _run.GainedHourXpThisHour = false;
                _run.GainedAdvanceHourXpThisHour = false;
                if (h != (uint)_mode.HoursInADay)
                {
                    _run.PendingPvpGhost = null;
                    _run.CurrentPvpOpponent = null;
                }
                o.Events.Add(new GameSimEventRunHourChanged(h));
                break;
            case "prestige":
            {
                if (a.Count <= 1 || !int.TryParse(a[1], out int p) || p < 0 || p > 999)
                    return NotAllowed("prestige 参数无效，范围应为 0~999");
                int oldPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, p);
                int newPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, p);
                o.Events.Add(new GameSimEventPlayerPrestigeChanged(newPrestige - oldPrestige));
                break;
            }
            case "win":
            {
                int addWins = 1;
                if (a.Count > 1 && (!int.TryParse(a[1], out addWins) || addWins < 1 || addWins > 20))
                    return NotAllowed("win 参数无效，范围应为 1~20");
                _run.Victories += (uint)addWins;
                if (TryEndRunToEvents(o.Events))
                {
                    var tLobby = _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId);
                    if (tLobby != null && !string.IsNullOrWhiteSpace(_run.AccountId))
                        _lobbies!.RecordRunProgress(tLobby, _run.AccountId, _run);
                }
                break;
            }
            case "exp":
                if (a.Count <= 1 || !uint.TryParse(a[1], out uint x) || x > 10000)
                    return NotAllowed("exp 参数无效，范围应为 0~10000");
                GrantExperience(o, (int)x, EExperienceType.Cheat);
                break;
            case "deal":
                _run.SelectionsMadeInCurrentContext = 0;
                o.Events.AddRange(DealHourEncountersAndClearActive());
                break;
            case "slots":
                _run.HandSocketUnlockMask = 0x3FF;
                o.Events.Add(new GameSimEventSocketsUnlocked(
                    new HashSet<EContainerSocketId>(Enum.GetValues<EContainerSocketId>()),
                    0x3FF, EInventorySection.Hand));
                ReconcileAndVerifyBoardInvariants("CheatSlots", o.DirtyCardIds, o.Events);
                break;
            case "pvp":
                o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
                RunRealCombatSequence(o, _pool.Get(ShopEngine.Hour6PvpCardId), isPvp: true);
                break;
            case "skipstart":
                if (!StartSelectionDone)
                {
                    StartSelectionDone = true;
                    _run.SelectionsMadeInCurrentContext = 0;
                    o.Events.AddRange(DealHourEncountersAndClearActive());
                }
                break;
            case "restart":
            {
                // P1-26：复用 StartRun() 完整清理与开局流程（覆盖 BossRush/Endless/Expedition/BoardOverride/PlayerEffects/OnRunStarted 等全部状态），
                // 并设置 ForceStateSync=true 由 BuildCommandReply 产出 [GameSim, GameStateSync]
                if (_runEnded || _run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
                    return NotAllowed($"对局已结束（{_run.State}），不允许原地重启");

                // SA-01：重置为完整 15 项默认战斗/展示属性键，避免 Clear() 后丢失 Shield/Joy/Burn/Poison/RageMax 等客户端强依赖键
                _run.PlayerAttributes.Clear();
                foreach (var kv in RunState.CreateDefaultCombatantAttributes(
                             hp: _mode.StartingHealth,
                             hpMax: _mode.StartingHealth,
                             prestige: _mode.PrestigeInitial,
                             level: 1,
                             gold: _mode.StartingGold,
                             income: _mode.StartingIncome))
                {
                    _run.PlayerAttributes[kv.Key] = kv.Value;
                }
                var restarted = StartRun();
                o.Events.AddRange(restarted.Events);
                foreach (string dirtyId in restarted.DirtyCardIds)
                    o.DirtyCardIds.Add(dirtyId);
                o.ForceStateSync = true;
                break;
            }
            case "sandbox_sync":
            {
                // 仅限沙盒模式执行：零副作用消费沙盒外部修改挂起的事件与全量同步标记，把新卡/数值即时刷给 Unity 客户端
                if (!_run.IsSandboxRun)
                    return NotAllowed("仅沙盒实验室模式允许执行 sandbox_sync 同步指令");

                bool extForce = false;
                _run.ConsumePendingExternalSync(o.Events, ref extForce);
                if (extForce)
                    o.ForceStateSync = true;
                break;
            }
            default:
                return NotAllowed($"未知的调试指令：{sub}");
        }
        return o;
    }

    private Outcome OnAbandon()
    {
        if (_runEnded || _run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
        {
            return NotAllowed($"对局已处于终局状态（{_run.State}），无法重复放弃");
        }

        var o = new Outcome();
        _run.State = ERunState.EndRunDefeat;
        _runEnded = true;
        _run.ClearActiveReplacementSet(clearHandLock: true);
        var abandonResult = BuildCompleteRunResult(isVictory: false, isConceded: true);
        o.Events.Add(new GameSimEventStateTransitioned(ERunState.EndRunDefeat, null));
        o.Events.Add(new GameSimEventRunCompleted(abandonResult));
        PublishEndRunRecords(isVictory: false, isConceded: true);
        RecordChallengeRunCompleted(isVictory: false, isConceded: true);
        var tLobby = _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId);
        if (tLobby != null && !string.IsNullOrWhiteSpace(_run.AccountId))
        {
            _lobbies!.RecordRunProgress(tLobby, _run.AccountId, _run);
        }
        return o;
    }

    // ── 局外触发批量回写与状态压栈辅助 ─────────────────────────────────────

    /// <summary>供沙盒实验室等外部合法入口变更盘面后，统一重算局外光环并校准单真值。</summary>
    public void SyncAfterExternalMutation(List<IGameSimEvent>? events = null)
    {
        var ev = events ?? new List<IGameSimEvent>();
        RecalculateAurasAndSyncBoard(ev);
        ReconcileAndVerifyBoardInvariants("ExternalMutation", null, ev);
    }

    /// <summary>收集当前货架 SelectionSet 中全部非激活遭遇卡的核心实例，用于 P0-3 商店折扣/门票光环实时生效。</summary>
    private List<CardInstance> CollectSelectionCoreCards()
    {
        var list = new List<CardInstance>(_run.SelectionSet.Count);
        foreach (string selId in _run.SelectionSet)
        {
            if (string.Equals(selId, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
                continue;
            if (!_run.Cards.TryGetValue(selId, out var entry)) continue;
            if (entry.Owner != null) continue;
            if (entry.Type is not (ECardType.Item or ECardType.Skill)) continue;
            list.Add(EnsureCoreCard(entry));
        }
        return list;
    }

    /// <summary>零借壳协议模板 GUID 解析：原版卡原样返回，系统海克斯与全部 Mod 自定义卡确定性映射为各自独立 RFC 4122 UUIDv5。</summary>
    private Guid ResolveSafeWireGuid(string? templateId, ECardType fallbackType)
    {
        string safe = _pool.ResolveSafeWireTemplateId(templateId);
        if (Guid.TryParse(safe, out var g) && g != Guid.Empty)
            return g;
        return StandaloneCardIdentity.ResolveWireGuid(templateId);
    }

    private void RecalculateAurasAndSyncBoard(List<IGameSimEvent> events, HashSet<string>? dirtyCardIds = null)
        => RecalculateAurasAndSyncBoardCore(events, dirtyCardIds, treatEnchantmentChangeAsRevert: false);

    /// <summary>
    /// W7 协议出口货架光环幂等同步屏障（B030）：
    /// 仅当当前 SelectionSet 真实存在未拥有的 Item/Skill 候选卡时，计算局外光环并将差分仅同步至货架条目（SyncShelfEntriesDiff），
    /// 绝不在协议出口重复覆写 PlayerAttributes 或触发已拥有棋盘飞行/变形副作用。
    /// </summary>
    private void ReconcileShelfEntriesAuraDiffs(List<IGameSimEvent> events, HashSet<string>? dirtyCardIds = null)
    {
        var selectionCards = CollectSelectionCoreCards();
        if (selectionCards.Count == 0) return;

        var p1Core = BuildCorePlayerFromRun();
        OutOfCombatController.RecalculateOutOfCombatAuras(
            p1Core,
            _repo,
            activeEncounterCard: _run.CurrentEncounterCoreCard,
            selectionCards: selectionCards,
            captureAuraSnapshots: false);
        SyncShelfEntriesDiff(events, dirtyCardIds);
    }

    private void RecalculateAurasAndSyncBoardCore(
        List<IGameSimEvent> events,
        HashSet<string>? dirtyCardIds = null,
        bool treatEnchantmentChangeAsRevert = false)
    {
        var p1Core = BuildCorePlayerFromRun();
        var selectionCards = CollectSelectionCoreCards();
        var batch = OutOfCombatController.RecalculateOutOfCombatAuras(
            p1Core,
            _repo,
            activeEncounterCard: _run.CurrentEncounterCoreCard,
            selectionCards: selectionCards.Count > 0 ? selectionCards : null,
            captureAuraSnapshots: true);
        ApplyOutOfCombatBatchCore(
            p1Core,
            batch,
            events,
            syncBoardDiffs: true,
            dirtyCardIds: dirtyCardIds,
            treatEnchantmentChangeAsRevert: treatEnchantmentChangeAsRevert);
        if (selectionCards.Count > 0)
            SyncShelfEntriesDiff(events, dirtyCardIds);
    }

    private void SyncShelfEntriesDiff(List<IGameSimEvent> events, HashSet<string>? dirtyCardIds = null)
    {
        bool allowZeroShopPrice = _run.SelectionRules.SelectionIsFree
            || (_run.IsSandboxRun && _run.CustomRules.SandboxZeroShopPrice);
        var shelfEntries = new List<RunState.CardEntry>(_run.SelectionSet.Count);
        foreach (string id in _run.SelectionSet)
        {
            if (string.Equals(id, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
                continue;
            if (!_run.Cards.TryGetValue(id, out var entry) || entry.CoreCard == null)
                continue;
            shelfEntries.Add(entry);
        }
        if (shelfEntries.Count == 0) return;

        var diffs = _run.SyncAllEntriesFromCoreCardsAndDiff(
            _repo.GameMode.StandardPrices,
            shelfEntries,
            dirtyCardIds: dirtyCardIds,
            emitSyntheticRefreshEvent: false);
        // 守住非免费商人货架底价：除非本上下文免费、沙盒 0 元商店或明确免单光环把值归零，否则保持非负合法售价
        if (!allowZeroShopPrice)
        {
            foreach (var entry in shelfEntries)
            {
                if (entry.Type is not (ECardType.Item or ECardType.Skill)) continue;
                if (entry.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int bp) && bp < 0)
                {
                    entry.Attributes[ECardAttributeType.BuyPrice] = 0;
                }
            }
        }
        events.AddRange(diffs);
    }

    private static bool TriggerContainsType(RuleNode? trigger, string expectedType)
    {
        if (trigger == null) return false;
        if (string.Equals(trigger.Type, expectedType, StringComparison.OrdinalIgnoreCase))
            return true;
        if (trigger.Triggers != null)
        {
            foreach (var child in trigger.Triggers)
            {
                if (TriggerContainsType(child, expectedType))
                    return true;
            }
        }
        return false;
    }

    private CardInstance? CreateEncounterCoreCard(string? encounterId, string? instanceId = null)
    {
        if (string.IsNullOrEmpty(encounterId)) return null;
        var tpl = _repo.GetCard(encounterId);
        if (tpl == null) return null;
        return new CardInstance(tpl, instanceId: instanceId ?? encounterId);
    }

    private void FlushPendingEncounterExitXp(List<IGameSimEvent> events)
    {
        int xp = _run.PendingEncounterExitXp;
        _run.PendingEncounterExitXp = 0;
        if (xp <= 0) return;
        if (_run.GainedHourXpThisHour && xp <= _mode.ExperiencePerHour) return;
        _run.GainedHourXpThisHour = true;
        // P0-1 根治：遭遇离场已发放本小时经验后，同步关闭推进小时重复发经验门控，彻底终结每小时双份经验
        _run.GainedAdvanceHourXpThisHour = true;
        GrantExperienceToList(events, xp, EExperienceType.Hour);
    }

    private CardInstance? GetOrCreateCurrentEncounterCoreCard(string? encounterId)
    {
        if (string.IsNullOrEmpty(encounterId)) return null;
        if (_run.CurrentEncounterCoreCard != null &&
            string.Equals(_run.CurrentEncounterCoreCard.Template.Id, encounterId, StringComparison.OrdinalIgnoreCase))
        {
            return _run.CurrentEncounterCoreCard;
        }
        return CreateEncounterCoreCard(encounterId);
    }

    private void TriggerOnEncounterEnteredAndDealt(string? encounterId, List<IGameSimEvent> events)
    {
        var encCore = GetOrCreateCurrentEncounterCoreCard(encounterId);
        if (encCore != null)
        {
            var p1Enter = BuildCorePlayerFromRun();
            var enterBatch = OutOfCombatController.OnEncounterEntered(
                p1Enter, encCore, _repo, _rng, encounterId,
                activeEncounterCard: _run.CurrentEncounterCoreCard ?? encCore);
            ApplyOutOfCombatBatch(p1Enter, enterBatch, events, syncBoardDiffs: true);
        }

        TriggerOnEncounterCardsDealtOnly(encounterId, events);
    }

    private static bool ActionModifiesBuyPrice(RuleNode? node)
    {
        if (node == null) return false;
        if (string.Equals(node.Type, "TActionCardModifyAttribute", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(node.AttributeType, "BuyPrice", StringComparison.OrdinalIgnoreCase))
            return true;
        return node.Actions?.Any(ActionModifiesBuyPrice) ?? false;
    }

    private bool HasOfficialDealBuyPriceAbility(string? encounterId)
    {
        if (string.IsNullOrEmpty(encounterId)) return false;
        var coreTpl = _repo.GetCard(encounterId);
        if (coreTpl?.Abilities == null) return false;
        return coreTpl.Abilities.Values.Any(ab =>
            string.Equals(ab.Trigger?.Type, "TTriggerOnEncounterCardsDealt", StringComparison.OrdinalIgnoreCase) &&
            ActionModifiesBuyPrice(ab.Action));
    }

    private void TriggerOnEncounterCardsDealtOnly(string? encounterId, List<IGameSimEvent> events)
    {
        bool officialDealDiscount = HasOfficialDealBuyPriceAbility(encounterId);
        var dealtEntries = new List<RunState.CardEntry>();
        var dealtCoreCards = new List<CardInstance>();
        Dictionary<string, int>? preBuyPrices = officialDealDiscount ? new Dictionary<string, int>(StringComparer.Ordinal) : null;

        foreach (string selId in _run.SelectionSet)
        {
            if (!_run.Cards.TryGetValue(selId, out var ce)) continue;
            var core = EnsureCoreCard(ce);
            if (officialDealDiscount && ce.Type == ECardType.Item)
            {
                // Q33：若遭遇模板自身声明了 DB TTriggerOnEncounterCardsDealt BuyPrice 折扣（如 Curio 等官方商人 20% 概率 0.75x），
                // 剥离任何兜底合成 HourMult["BuyPrice"]，彻底避免 0.75 * 0.75 = 0.5625 双折叠加。
                if (core.HourMult.Remove("BuyPrice") || _shop.TryGetShelfDiscount(ce.InstanceId, out _))
                {
                    _shop.ClearShelfDiscount(ce.InstanceId);
                    ce.Attributes[ECardAttributeType.BuyPrice] = RunState.ComputeCardBuyPrice(ce, core, _repo.GameMode.StandardPrices);
                }
                preBuyPrices![ce.InstanceId] = ce.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
            }
            dealtEntries.Add(ce);
            dealtCoreCards.Add(core);
        }
        if (dealtCoreCards.Count == 0) return;

        var encCore = GetOrCreateCurrentEncounterCoreCard(encounterId);
        var p1Dealt = BuildCorePlayerFromRun();
        var dealtBatch = OutOfCombatController.OnEncounterCardsDealt(
            p1Dealt, encCore, dealtCoreCards, _repo, _rng, encounterId,
            activeEncounterCard: _run.CurrentEncounterCoreCard ?? encCore);
        ApplyOutOfCombatBatch(p1Dealt, dealtBatch, events, syncBoardDiffs: true);
        SyncShelfEntriesDiff(events);

        if (officialDealDiscount && preBuyPrices != null)
        {
            foreach (var ce in dealtEntries)
            {
                if (!preBuyPrices.TryGetValue(ce.InstanceId, out int origBuy) || origBuy <= 0) continue;
                int newBuy = ce.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, origBuy);
                if (newBuy > 0 && newBuy < origBuy)
                    _shop.RegisterExternalShelfDiscount(ce, origBuy, newBuy);
            }
        }
    }

    private void TriggerOnEncounterExited(string? encounterId, List<IGameSimEvent> events)
    {
        var encCore = GetOrCreateCurrentEncounterCoreCard(encounterId);
        if (encCore == null) return;

        var p1Exit = BuildCorePlayerFromRun();
        var exitBatch = OutOfCombatController.OnEncounterExited(
            p1Exit, encCore, _repo, _rng, encounterId,
            activeEncounterCard: _run.CurrentEncounterCoreCard ?? encCore);
        ApplyOutOfCombatBatch(p1Exit, exitBatch, events, syncBoardDiffs: true);
    }

    private int ResolveNextPendingLevelUpLevel()
    {
        int currentLvl = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);
        int remainingAfterThis = Math.Max(0, _run.PendingLevelUps - 1);
        return Math.Max(1, currentLvl - remainingAfterThis);
    }

    private void ConsumeNextPendingLevelUpToEvents(List<IGameSimEvent> events, Outcome? splitTarget = null)
    {
        // P1-12（RC-HOUR6-FATES-LEVELUP-CLOCK-LOCK）& P1-3：
        // 若当前已处于 Hour >= HoursInADay（Hour == 6）且非 Hour 6 Choice 桌面卖卡压栈场景（SuspendedStates 为空）
        // 且当日 PvP 已结算（含 Fates 结算与战后升级）或当日无需 PvP，严禁在 Hour == 6 当场消费 PendingLevelUp；
        // 先推进跨天至 Day+1 Hour 1（透传 splitTarget 确保跨天产卡与新日发牌安全拆包），再由 AdvanceHourOrDayCore 末尾在新日首态安全进入 LevelUp。
        if (_run.Hour >= (uint)_mode.HoursInADay
            && _run.SuspendedStates.Count == 0
            && (HasCompletedPvpForCurrentDay() || !RequiresPvpOnDay(_run.Day) || IsFatesEncounter(_run.CurrentEncounterId)))
        {
            AdvanceHourOrDayCore(events, justCompletedPvp: true, splitTarget: splitTarget);
            return;
        }

        // P2-34：统一在所有进入 LevelUp 入口（含非栈式、战后与连升多级）成对发射 InterruptStateEntered；
        // 连升多级（当前已在 LevelUp 态）先发上一级 Exited 再发下一级 Entered，确保中断事件流严格对称。
        if (_run.State == ERunState.LevelUp)
            events.Add(new GameSimEventInterruptStateExited(ERunState.LevelUp, true));
        events.Add(new GameSimEventInterruptStateEntered(ERunState.LevelUp, true));
        _run.CurrentEncounterId = null;
        _run.ParentEncounterTemplateId = null;
        _run.ActiveEncounterCardInstanceId = null;
        _run.CurrentEncounterCoreCard = null;
        int lvl = ResolveNextPendingLevelUpLevel();
        _run.PendingLevelUps = Math.Max(0, _run.PendingLevelUps - 1);
        _run.SelectionsMadeInCurrentContext = 0;
        events.AddRange(_shop.DealLevelUpChoices(lvl, _levelUps, BuildCorePlayerFromRun()));
    }

    private void SettleInterruptedCombatOnResume()
    {
        var originalState = _run.State;
        // P1-35：仅 PvE（Combat）关闭本小时 XP 双门控；PVPCombat 保留未置位，确保战后跨日推进正常获得 +1 小时 XP
        if (originalState == ERunState.Combat)
        {
            _run.GainedHourXpThisHour = true;
            _run.GainedAdvanceHourXpThisHour = true;
        }
        // P1-09（RC-PVP-DESPAWN-OPP-HP-RESET）：
        // 战后清场同步清空 OpponentHero、CurrentPvpOpponent、PendingPvpGhost 与非战斗态对手实体属性，
        // 严禁再将 OpponentAttributes 重置为 100/100 下发至客户端引爆全英雄「最大生命值 -300~-4600」虚假飘字。
        _run.ClearNonCombatOpponentState();

        // V4 中断战斗恢复后的奇境瞬态收口
        bool wasPvpInterrupt = originalState == ERunState.PVPCombat;
        bool stagePostCombatChanged = false;
        if (!wasPvpInterrupt && !string.IsNullOrWhiteSpace(_run.TrialFaultModuleId))
        {
            _run.TrialFaultModuleId = null;
            stagePostCombatChanged = true;
        }
        bool removedLagOverlay = _run.RemoveStageEffect("OpeningLagOverlay");
        if (_run.OpeningLagBurstMs > 0 || removedLagOverlay)
        {
            _run.OpeningLagBurstMs = 0;
            stagePostCombatChanged = true;
        }
        if (wasPvpInterrupt && (_run.IsHandLockedNow || _run.HandLockedUntilPvpDay.HasValue))
        {
            _run.ClearRealmStageState(clearHandLock: true);
            stagePostCombatChanged = false;
        }
        if (stagePostCombatChanged)
        {
            _run.VisualBindingsRevision++;
        }

        var oppIds = _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Opponent)
            .Select(c => c.InstanceId)
            .ToList();
        foreach (string oid in oppIds)
        {
            _run.Cards.Remove(oid);
            _run.SelectionSet.Remove(oid);
        }

        var dummy = new List<IGameSimEvent>();
        ClearPostCombatTransientStatusAndSync(dummy);

        // 若 SelectionSet 里已有战利品（或未领奖的待选卡），直接结算为 Loot
        bool hasLootSelection = _run.SelectionSet.Any(id =>
            _run.Cards.TryGetValue(id, out var ce) && ce.Owner == null);
        if (originalState == ERunState.Combat && hasLootSelection)
        {
            _run.State = ERunState.Loot;
            if (!string.IsNullOrEmpty(_run.CurrentEncounterId) && string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId))
                ActivateEncounterCard(_run.CurrentEncounterId, selectedCard: null, dummy, emitPurchaseIfSelected: false);
            return;
        }

        _shop.ClearShelf();
        _run.ActiveEncounterCardInstanceId = null;

        // 若断线前 Prestige 已跌至 <= 0 且尚未使用 Fates，优先进入 Fates 而非误判负
        string fatesTemplateId = !string.IsNullOrWhiteSpace(_mode.FatesTemplateId)
            ? _mode.FatesTemplateId
            : "aef5e7d8-ea0b-4e7e-8f3d-6e7ba492fa10";
        int curPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, _mode.PrestigeInitial);
        if (!_run.FatesUsed && curPrestige <= _mode.FatesSpawnAtOrBelowPrestige &&
            (_pool.IsAssetValid(fatesTemplateId) || _repo.GetCard(fatesTemplateId) != null))
        {
            _run.FatesUsed = true;
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, Math.Max(1, _mode.FatesAfterPrestige));
            TransitionToEncounterById(fatesTemplateId, new Outcome());
            _rr.Checkpoint();
            return;
        }

        if (TryEndRunToEvents(dummy, justFinishedPvp: originalState == ERunState.PVPCombat))
        {
            // P1-35：若断线恢复结算直接进入终局，保存 GameSimEventRunCompleted 供 BuildResumeEvents 下发，并立即标记数据库终局
            _run.PendingResumeRunCompletedEvent = dummy.OfType<GameSimEventRunCompleted>().LastOrDefault();
            try
            {
                string reason = _run.State == ERunState.EndRunVictory ? "victory" : "defeat";
                _db?.MarkRunEnded(_run.RunId, _run.State, reason);
                // D2-P1-07：中断战斗重连直接终局时补记生涯（AccountStore.RecordRunCompleted 内部自带 TryMarkCareerRecorded + RecordedRunIds 双重幂等防重）
                if (!_run.IsSandboxRun &&
                    !_run.CustomRules.ShouldSkipCareerAndLeaderboard &&
                    _accounts != null &&
                    !string.IsNullOrWhiteSpace(_run.AccountId))
                {
                    var acc = _accounts.FindByAccountId(_run.AccountId);
                    if (acc != null)
                    {
                        _accounts.RecordRunCompleted(acc, _run, isConceded: false, elapsedSeconds: ComputeRunElapsedSeconds());
                    }
                }
            }
            catch { }
        }
        else
        {
            if (_run.PendingLevelUp)
            {
                ConsumeNextPendingLevelUpToEvents(dummy);
            }
            else if (_run.SuspendedStates.Count > 0)
            {
                // D2-P1-07：非终局中断战斗恢复优先弹出既有挂起栈现场，避免丢失压栈中的商店/战利品上下文
                AdvanceAfterSubStateToEvents(dummy);
            }
            else if (originalState == ERunState.Combat || !RequiresPvpOnDay(_run.Day) || HasCompletedPvpForCurrentDay())
            {
                AdvanceHourOrDay(dummy);
            }
            else
            {
                _run.SelectionsMadeInCurrentContext = 0;
                DealHourEncountersAndClearActive();
            }
        }
        _rr.Checkpoint();
        _run.PublishPublicSummary();
    }

    private int ComputeRunElapsedSeconds()
    {
        int sec = (int)Math.Round((DateTimeOffset.UtcNow - _engineAttachedAtUtc).TotalSeconds);
        return Math.Max(1, sec);
    }

    private void PushHourChoiceSnapshot()
    {
        _run.SuspendedStates.Push(new SuspendedStateSnapshot
        {
            State = ERunState.Choice,
            CurrentEncounterId = null,
            CurrentBoardId = _run.CurrentBoardId,
            SelectionSet = new List<string>(),
            SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = false,
            },
            RerollCost = 0,
            BaseRerollCost = null,
            RerollsRemaining = 0,
            SelectionsMadeInCurrentContext = 0,
        });
    }

    private bool TryEnterSuspendedLevelUp(List<IGameSimEvent> events)
    {
        if (!_run.PendingLevelUp || _runEnded || _run.State == ERunState.LevelUp)
            return false;

        var snapshot = new SuspendedStateSnapshot
        {
            State = _run.State,
            CurrentEncounterId = _run.CurrentEncounterId,
            ParentEncounterTemplateId = _run.ParentEncounterTemplateId,
            ActiveEncounterCardInstanceId = _run.ActiveEncounterCardInstanceId,
            ActiveEncounterCard = !string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId)
                ? _run.Cards.GetValueOrDefault(_run.ActiveEncounterCardInstanceId)
                : null,
            CurrentBoardId = _run.CurrentBoardId,
            SelectionSet = new List<string>(_run.SelectionSet),
            SelectionRules = RunState.CloneRules(_run.SelectionRules),
            RerollCost = _run.RerollCost,
            BaseRerollCost = _run.BaseRerollCost,
            RerollsRemaining = _run.RerollsRemaining,
            SelectionsMadeInCurrentContext = _run.SelectionsMadeInCurrentContext,
            CurrentMaxSelections = _run.CurrentMaxSelections,
            PendingEncounterExitXp = _run.PendingEncounterExitXp,
            MonsterLootPageIndex = _run.MonsterLootPageIndex,
        };
        foreach (var kv in _run.ActiveShelfDiscounts)
            snapshot.ActiveShelfDiscounts[kv.Key] = kv.Value;
        foreach (var kv in _run.ActiveShelfOriginalPrices)
            snapshot.ActiveShelfOriginalPrices[kv.Key] = kv.Value;
        if (_run.CurrentEncounterSeenTemplateIds.Count > 0)
            snapshot.CurrentEncounterSeenTemplateIds.AddRange(_run.CurrentEncounterSeenTemplateIds);
        foreach (var page in _run.MonsterLootPages)
            snapshot.MonsterLootPages.Add(new List<RunState.MonsterLootPageItemState>(page));

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string selId in _run.SelectionSet)
        {
            if (string.Equals(selId, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal)) continue;
            if (seenIds.Add(selId) && _run.Cards.TryGetValue(selId, out var cand) && cand.Owner == null)
                snapshot.SuspendedCards.Add(cand);
        }
        foreach (var cand in _run.Cards.Values.Where(c => c.Owner == null))
        {
            if (string.Equals(cand.InstanceId, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal)) continue;
            if (seenIds.Add(cand.InstanceId))
                snapshot.SuspendedCards.Add(cand);
        }

        _run.SuspendedStates.Push(snapshot);
        _run.ActiveEncounterCardInstanceId = null;
        _run.ParentEncounterTemplateId = null;
        _run.PendingEncounterExitXp = 0;

        // P2-34：InterruptStateEntered 统一在 ConsumeNextPendingLevelUpToEvents 内发射，避免重复
        ConsumeNextPendingLevelUpToEvents(events);
        return true;
    }

    private void PushChoiceAndEnterLevelUp(List<IGameSimEvent> events)
    {
        PushHourChoiceSnapshot();
        ConsumeNextPendingLevelUpToEvents(events);
    }

    private void ApplyOutOfCombatBatch(
        PlayerState ps,
        OutOfCombatBatchResult batch,
        List<IGameSimEvent> events,
        string? excludeRemovedInstanceId = null,
        bool syncBoardDiffs = true,
        EExperienceType xpType = EExperienceType.Item)
        => ApplyOutOfCombatBatchWithDirty(ps, batch, events, excludeRemovedInstanceId, syncBoardDiffs, xpType, dirtyCardIds: null);

    private void ApplyOutOfCombatBatchWithDirty(
        PlayerState ps,
        OutOfCombatBatchResult batch,
        List<IGameSimEvent> events,
        string? excludeRemovedInstanceId = null,
        bool syncBoardDiffs = true,
        EExperienceType xpType = EExperienceType.Item,
        HashSet<string>? dirtyCardIds = null)
        => ApplyOutOfCombatBatchCore(ps, batch, events, excludeRemovedInstanceId, syncBoardDiffs, xpType, dirtyCardIds, treatEnchantmentChangeAsRevert: false);

    private void ApplyOutOfCombatBatchCore(
        PlayerState ps,
        OutOfCombatBatchResult batch,
        List<IGameSimEvent> events,
        string? excludeRemovedInstanceId = null,
        bool syncBoardDiffs = true,
        EExperienceType xpType = EExperienceType.Item,
        HashSet<string>? dirtyCardIds = null,
        bool treatEnchantmentChangeAsRevert = false)
    {
        var prevLayeredKeys = CollectCurrentRunLayeredAttributeKeys();
        SyncTrackedPlayerTempModifiersFromCore(ps);

        int goldBeforeBatch = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int hpMaxBeforeBatch = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);

        // 1. 同步玩家属性变动（含 Experience 折算升级与 Level 联动血量/解锁）
        // D2-P1-07：移除错误阻断升级加血的 healthMaxHandled 标志，允许同批 HealthMax 与 +Level 独立叠加
        bool needsPostTrackerAuraRecalc = false;
        int xpDeltaToGrant = 0;
        int levelsGainedDirectly = 0;

        bool hasInitBaseSnap = RunState.TryGetCoreBuildBaseSnapshot(ps, out var initBaseSnap) && initBaseSnap != null;
        foreach (var ch in batch.PlayerAttributeChanges)
        {
            if (ch.Attribute.Equals("Experience", StringComparison.OrdinalIgnoreCase))
            {
                int d = (int)Math.Round(ch.Delta);
                if (d > 0) xpDeltaToGrant += d;
                continue;
            }
            if (ch.Attribute.Equals("Level", StringComparison.OrdinalIgnoreCase))
            {
                int d = (int)Math.Round(ch.Delta);
                if (d > 0) levelsGainedDirectly += d;
                continue;
            }

            if (!Enum.TryParse<EPlayerAttributeType>(ch.Attribute, true, out var pa)) continue;
            int oldInt = _run.PlayerAttributes.GetValueOrDefault(pa, 0);
            int deltaInt = (int)Math.Round(ch.Delta);
            if (deltaInt == 0) continue;

            // D2-P1-08：优先按构建时基础快照精确分离永久基础增量与 Hour/Day/Aura 修饰层变化，
            // 绝不把光环开关或限时修饰层的增减误扣/双算到 BasePlayerAttributes 上，同时保留外部叠加（如 OnSell 售价）
            int? minBase = pa switch
            {
                EPlayerAttributeType.Gold or EPlayerAttributeType.Prestige or EPlayerAttributeType.Experience => 0,
                EPlayerAttributeType.HealthMax => 1,
                _ => null,
            };
            int newInt;
            if (hasInitBaseSnap)
            {
                string attrKey = pa.ToString();
                double effBefore = initBaseSnap!.EffectiveAttributes.GetValueOrDefault(attrKey, 0.0);
                double effAfter = ps.GetAttribute(attrKey);
                if (Math.Abs(effAfter - effBefore) > 1e-6)
                {
                    double baseBefore = initBaseSnap.BaseAttributes.GetValueOrDefault(attrKey, 0.0);
                    double baseAfter = ps.Attributes.GetValueOrDefault(attrKey, baseBefore);
                    double exactBaseDelta = baseAfter - baseBefore;
                    newInt = Math.Abs(exactBaseDelta) > 1e-6
                        ? _run.AdjustBasePlayerAttributeDouble(pa, exactBaseDelta, minBase)
                        : _run.RecomputeDerivedPlayerAttribute(pa);
                }
                else
                {
                    // 调用方手工合成 OutOfCombatBatchResult（未改动 ps 本身）时保持 deltaInt 语义兼容
                    newInt = _run.AdjustBasePlayerAttribute(pa, deltaInt, minBase);
                }
            }
            else
            {
                newInt = _run.AdjustBasePlayerAttribute(pa, deltaInt, minBase);
            }
            if (newInt == oldInt) continue;

            int delta = newInt - oldInt;

            if (pa == EPlayerAttributeType.HealthMax && delta > 0)
            {
                // P2-03：通过 SetBasePlayerAttribute 同步更新 BasePlayerAttributes["Health"]，
                // 避免后续 SyncPlayerAttributesFromCore / ApplyLayeredPlayerStateTo 用旧基底覆盖致商店残血（如 Knee Brace 550/650）
                int curHpBefore = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, oldInt);
                _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, Math.Min(newInt, curHpBefore + delta));
            }

            if (pa == EPlayerAttributeType.Gold && delta > 0 &&
                !batch.TriggeredAbilityLogs.Any(l => l.Contains("Gold Gained", StringComparison.OrdinalIgnoreCase)))
            {
                _run.IncrementPlayerAttribute(EPlayerAttributeType.Custom_3, delta);
                needsPostTrackerAuraRecalc = true;
            }
            if (pa == EPlayerAttributeType.Income && delta > 0)
                events.Add(new GameSimEventPlayerIncomeGained((uint)delta));
            else if (pa == EPlayerAttributeType.Prestige)
                events.Add(new GameSimEventPlayerPrestigeChanged(delta));
        }

        // 确保 Health 不越界超出最新 HealthMax（同步收敛至 SetBasePlayerAttribute 保持基底一致）
        int curMaxHp = Math.Max(1, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, ps.HealthMax));
        int curHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, ps.CurrentHealth);
        int clampedHp = Math.Clamp(curHp, 0, curMaxHp);
        if (_run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, clampedHp) != clampedHp ||
            !_run.BasePlayerAttributes.TryGetValue("Health", out double baseHpNow) ||
            Math.Abs(baseHpNow - clampedHp) > 1e-6)
        {
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, clampedHp);
        }

        int goldAfterStep1 = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int hpMaxAfterStep1 = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);

        if (levelsGainedDirectly > 0)
        {
            ApplyDirectLevelUps(levelsGainedDirectly, events, dirtyCardIds, xpType);
        }

        if (xpDeltaToGrant > 0)
        {
            GrantExperienceToList(events, xpDeltaToGrant, xpType);
        }
        int goldDeltaFromLevelUps = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0) - goldAfterStep1;

        // 2. 同步局外卡牌变形（Transform）：严格先摘除旧卡，再放置新卡并全量校准邻卡坐标
        var handledOldCards = new HashSet<CardInstance>();
        bool boardMutated = false;
        foreach (var tr in batch.TransformedCards)
        {
            handledOldCards.Add(tr.OldCard);
            var oldEntry = FindEntryByCoreCard(tr.OldCard);
            string oldId = oldEntry?.InstanceId ?? tr.OldCard.InstanceId;
            string oldLoc = oldEntry != null ? $"{oldEntry.Section}:{oldEntry.Socket}" : $"Core:{tr.StartSlot}";
            int prevCustom9 = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0);
            _run.TrackReagentTransformIfApplicable(tr.OldCard, oldEntry);
            if (_run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0) != prevCustom9)
                needsPostTrackerAuraRecalc = true;
            if (oldEntry != null)
            {
                RemoveOwnedEntryFromRun(oldEntry);
            }
            else
            {
                _run.HandGrid.Remove(tr.OldCard);
                _run.StashGrid.Remove(tr.OldCard);
            }

            tr.NewCard.IsCombatTemporary = false;
            tr.NewCard.TransformedFromInstanceId = null;
            EInventorySection? sec = ParseSection(tr.Section);
            var newEntry = RegisterSpawnedCoreCard(tr.NewCard, sec, tr.StartSlot, emitSpawnEvent: false, events);
            if (newEntry != null)
            {
                events.Add(new GameSimEventCardTransformed(
                    "ooc_" + oldId,
                    oldId,
                    new List<SimEventCardTransformation>
                    {
                        new(
                            newEntry.InstanceId,
                            newEntry.TemplateId.ToString(),
                            newEntry.Type,
                            ECombatantId.Player,
                            newEntry.Section,
                            newEntry.Socket)
                    }));
                LogBoardAudit("Transform", newEntry.InstanceId, newEntry.TemplateId.ToString(), oldLoc, $"{newEntry.Section}:{newEntry.Socket}");
            }
            else
            {
                ps.Hand.Remove(tr.NewCard);
                ps.Stash.Remove(tr.NewCard);
                events.Add(new GameSimEventCardDisposed(oldId, ECardDisposalReason.Cleared));
                LogBoardAudit("TransformDroppedFullBoard", oldId, tr.NewCard.Template.Id, oldLoc, $"DroppedFull(w={tr.NewCard.SlotWidth})");
            }
            boardMutated = true;
        }

        // 2b. P0-23：识别同槽位覆盖旧 SocketEffect（如音符覆盖灶台/冰格）：
        //     客户端 GameSimHandler 固定先执行 CardSpawned 后执行 CardDisposed，同包发 Disposed+Spawned 会导致占位拒放；
        //     改发 GameSimEventCardTransformed（先 TryRemoveFromContainer 摘除旧卡再 TryAddToContainer 放新卡）彻底消除冲突。
        var removedSet = new HashSet<CardInstance>(batch.RemovedCards);
        var registeredInBatch = new HashSet<CardInstance>();
        var spawnedSocketEffectPool = new List<(CardInstance Card, int Slot)>();
        foreach (var sp in batch.SpawnedCards)
        {
            if (sp.Card != null &&
                ShopEngine.ParseCardType(sp.Card.Template.Type) == ECardType.SocketEffect &&
                (string.IsNullOrEmpty(excludeRemovedInstanceId) || !string.Equals(sp.Card.InstanceId, excludeRemovedInstanceId, StringComparison.Ordinal)) &&
                FindEntryByCoreCard(sp.Card) == null)
            {
                int slot = sp.StartSlot is >= 0 and < BoardGrid.Capacity ? sp.StartSlot : sp.Card.StartSlot;
                if (slot is >= 0 and < BoardGrid.Capacity)
                    spawnedSocketEffectPool.Add((sp.Card, slot));
            }
        }
        foreach (var se in ps.SocketEffects)
        {
            if (se != null &&
                !handledOldCards.Contains(se) &&
                !removedSet.Contains(se) &&
                FindEntryByCoreCard(se) == null &&
                se.StartSlot is >= 0 and < BoardGrid.Capacity &&
                !spawnedSocketEffectPool.Any(x => ReferenceEquals(x.Card, se)))
            {
                spawnedSocketEffectPool.Add((se, se.StartSlot));
            }
        }

        // 3. 同步其他被规则销毁的卡牌（跳过卖卡自身与已变形卡；同槽位覆盖的 SocketEffect 合并为 CardTransformed）
        foreach (var rem in batch.RemovedCards)
        {
            if (handledOldCards.Contains(rem)) continue;
            var remEntry = FindEntryByCoreCard(rem);
            if (remEntry == null)
            {
                _run.HandGrid.Remove(rem);
                _run.StashGrid.Remove(rem);
                continue;
            }
            if (!string.IsNullOrEmpty(excludeRemovedInstanceId) && remEntry.InstanceId == excludeRemovedInstanceId)
                continue;

            if (remEntry.Type == ECardType.SocketEffect && remEntry.Socket.HasValue)
            {
                int remSlot = (int)remEntry.Socket.Value;
                int matchIdx = spawnedSocketEffectPool.FindIndex(x => x.Slot == remSlot && !registeredInBatch.Contains(x.Card));
                if (matchIdx >= 0)
                {
                    var (newSeCore, targetSlot) = spawnedSocketEffectPool[matchIdx];
                    spawnedSocketEffectPool.RemoveAt(matchIdx);
                    handledOldCards.Add(rem);
                    registeredInBatch.Add(newSeCore);

                    string oldSeId = remEntry.InstanceId;
                    RemoveOwnedEntryFromRun(remEntry);
                    var newSeEntry = RegisterSpawnedCoreCard(newSeCore, EInventorySection.Hand, targetSlot, emitSpawnEvent: false, events);
                    if (newSeEntry != null)
                    {
                        events.Add(new GameSimEventCardTransformed(
                            "skt_ovr_" + oldSeId,
                            oldSeId,
                            new List<SimEventCardTransformation>
                            {
                                new(
                                    newSeEntry.InstanceId,
                                    newSeEntry.TemplateId.ToString(),
                                    newSeEntry.Type,
                                    ECombatantId.Player,
                                    newSeEntry.Section,
                                    newSeEntry.Socket)
                            }));
                    }
                    else
                    {
                        events.Add(new GameSimEventCardDisposed(oldSeId, ECardDisposalReason.Cleared));
                    }
                    boardMutated = true;
                    continue;
                }
            }

            RemoveOwnedEntryFromRun(remEntry);
            events.Add(new GameSimEventCardDisposed(remEntry.InstanceId, ECardDisposalReason.Cleared));
            boardMutated = true;
        }

        // 4. 同步衍生生成的新卡牌（GameSimEventCardSpawned + 技能装备事件），并完整比对 ps.Skills / Hand / Stash / SocketEffects 防止遗漏
        foreach (var sp in batch.SpawnedCards)
        {
            if (registeredInBatch.Contains(sp.Card)) continue;
            registeredInBatch.Add(sp.Card);
            if (!string.IsNullOrEmpty(excludeRemovedInstanceId) &&
                string.Equals(sp.Card.InstanceId, excludeRemovedInstanceId, StringComparison.Ordinal))
            {
                continue;
            }
            if (FindEntryByCoreCard(sp.Card) != null) continue;
            EInventorySection? sec = ParseSection(sp.Section);
            var spawnedEntry = RegisterSpawnedCoreCard(sp.Card, sec, sp.StartSlot, emitSpawnEvent: true, events);
            if (spawnedEntry == null)
            {
                ps.Hand.Remove(sp.Card);
                ps.Stash.Remove(sp.Card);
                ps.Skills.Remove(sp.Card);
            }
            boardMutated = true;
        }

        void SyncMissingOwnedFromCoreList(IEnumerable<CardInstance> coreList, EInventorySection? defaultSection)
        {
            var snapshotList = coreList as IReadOnlyList<CardInstance> ?? coreList.ToList();
            for (int i = 0; i < snapshotList.Count; i++)
            {
                var c = snapshotList[i];
                if (c == null) continue;
                if (!string.IsNullOrEmpty(excludeRemovedInstanceId) &&
                    string.Equals(c.InstanceId, excludeRemovedInstanceId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (handledOldCards.Contains(c) || removedSet.Contains(c) || registeredInBatch.Contains(c))
                    continue;
                if (FindEntryByCoreCard(c) != null)
                    continue;

                EInventorySection? targetSec = string.Equals(c.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : defaultSection;
                int slot = targetSec == null ? -1 : c.StartSlot;
                var spawnedEntry = RegisterSpawnedCoreCard(c, targetSec, slot, emitSpawnEvent: true, events);
                if (spawnedEntry == null)
                {
                    ps.Hand.Remove(c);
                    ps.Stash.Remove(c);
                    ps.Skills.Remove(c);
                }
                registeredInBatch.Add(c);
                boardMutated = true;
            }
        }

        SyncMissingOwnedFromCoreList(ps.Skills, null);
        SyncMissingOwnedFromCoreList(ps.Hand.Cards, EInventorySection.Hand);
        SyncMissingOwnedFromCoreList(ps.Stash.Cards, EInventorySection.Stash);
        SyncMissingOwnedFromCoreList(ps.SocketEffects, EInventorySection.Hand);

        if (boardMutated)
        {
            ReconcileAndVerifyBoardInvariants("OocBatch", null, events);
            ReconcileTransformedEventPlacements(events);
        }

        // 5. P1-09 & P1-18 & P1-39 & D2-P1-07：捕获精准光环目标快照并比对发射 GameSimEventEffectAuraExecuted；
        //    当 syncBoardDiffs 或 needsPostTrackerAuraRecalc（Custom_3/Custom_9 追踪增量）任一为 true 时，强制执行光环重算与全盘同步！
        if (syncBoardDiffs || needsPostTrackerAuraRecalc)
        {
            IReadOnlyList<AuraEngine.AuraEffectTargetsSnapshot>? auraSnapshots = null;
            bool canReuseBatchAuraSnapshots =
                syncBoardDiffs &&
                !needsPostTrackerAuraRecalc &&
                !boardMutated &&
                levelsGainedDirectly == 0 &&
                xpDeltaToGrant == 0 &&
                batch.PlayerAttributeChanges.Count == 0 &&
                string.IsNullOrEmpty(excludeRemovedInstanceId) &&
                batch.FinalAuraSnapshots != null &&
                (_run.CurrentEncounterCoreCard == null || _run.CurrentEncounterCoreCard.ActiveAuras.Count == 0);

            if (canReuseBatchAuraSnapshots)
            {
                // 零副作用直通复用 OutOfCombatController 尾趟已收敛的 FinalAuraSnapshots，消除热路径第 3 趟冗余光环收敛
                auraSnapshots = batch.FinalAuraSnapshots;
            }
            else
            {
                // P1-2：若本批次发生过产卡、落 Stash、邻卡位移、变形或 SocketEffect 覆盖，
                // 必须先基于已校验的 _run 权威盘面重建 PlayerState（此时 L6701 已同步全部限时层），防止旧 ps 槽位与真实盘面脱节导致光环误算
                if (boardMutated)
                {
                    ps = BuildCorePlayerFromRun();
                }

                // 先将批次中经增量写入的最新基础属性同步至 ps，确保 Cash Cannon / Oinkment / Calcinator 等光环读取权威值
                SyncRunBasePlayerAttributesToCore(ps);

                var selCoreCards = CollectSelectionCoreCards();
                IReadOnlyList<CardInstance>? externalAuras = _run.CurrentEncounterCoreCard != null
                    ? new[] { _run.CurrentEncounterCoreCard }
                    : null;
                AuraEngine.RecalculateAuras(
                    ps,
                    p2: null,
                    scope: RuleScope.OutOfCombat,
                    day: (int)_run.Day,
                    hour: (int)_run.Hour,
                    repo: _repo,
                    selectionCards: selCoreCards.Count > 0 ? selCoreCards : null,
                    onAuraSnapshot: snaps => auraSnapshots = snaps,
                    externalAuraCards: externalAuras,
                    currentEncounterId: _run.CurrentEncounterId);
            }

            prevLayeredKeys.UnionWith(CollectCurrentRunLayeredAttributeKeys());
            SyncTrackedPlayerTempModifiersFromCore(ps);
            SyncLayeredPlayerAttributesFromCore(ps, prevLayeredKeys);
            // P2-14：统一走 RefreshEffectiveRerollCost(events) 自动发射 RerollCostChanged
            _shop.RefreshEffectiveRerollCost(_run.State == ERunState.Encounter ? events : null);

            HashSet<string>? realAuraCoveredIds = null;
            if (auraSnapshots != null)
            {
                realAuraCoveredIds = _run.EmitOutOfCombatAuraDiffs(auraSnapshots, events, dirtyCardIds: dirtyCardIds);
            }
            // #2689 折叠空间（hex_p_pocket_fold）：局外光环 ClearAuras 重算后同步维持最右侧中型/大型手牌的 Tiny 缩格，避免闪回原尺寸
            SyncHextechPocketFoldOutOfCombat(dirtyCardIds, flagTailSyncOnTargetSwitch: false);
            events.AddRange(_run.SyncAllEntriesFromCoreCardsAndDiff(
                _repo.GameMode.StandardPrices,
                dirtyCardIds: dirtyCardIds,
                emitSyntheticRefreshEvent: true,
                alreadyCoveredByRealAuraIds: realAuraCoveredIds,
                treatEnchantmentChangeAsRevert: treatEnchantmentChangeAsRevert));
        }
        else
        {
            // SA-03：syncBoardDiffs == false 分支同样必须先将本批次写入 _run.BasePlayerAttributes 的最新基值
            // （如 GrantExperienceToList / ApplyDirectLevelUps / TrackReagentTransformIfApplicable）同步回 ps.Attributes，
            // 否则 SyncLayeredPlayerAttributesFromCore 会用旧 ps 把带光环的 Income/HealthMax 等回刷为旧展示值并下钳 Health。
            SyncRunBasePlayerAttributesToCore(ps);
            SyncLayeredPlayerAttributesFromCore(ps, prevLayeredKeys);
            _shop.RefreshEffectiveRerollCost(_run.State == ERunState.Encounter ? events : null);
        }

        // P2-07：局外技能/物品直接修改单卡或玩家非 PvP 声望且未附带其他光环刷新/PlayerPrestigeChanged 时，按需补发 GameSimEventEffectExecuted（不填客户端 0 消费的 GameSim.VfxKeys）
        EmitOutOfCombatEffectExecutedIfNeeded(batch, events);

        // 6. P1-16 & Bug 1：若批次本身产生了尚未由 OutOfCombatController.OnDetailedTriggeredEvent 就地派发过的
        //    Gold / HealthMax 改动（如手动构造批次、光环/升级血量变动等），在重入守卫保护下补发 TTriggerOnPlayerAttributeChanged；
        //    已被本批次内 OnDetailedTriggeredEvent 或嵌套升级批次派发过的改动绝不二次重放，杜绝额外扣金双算。
        int goldAfterBatch = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int goldDispatchBase = batch.DispatchedPlayerAttributeChangeEvents.Contains("Gold")
            ? goldAfterStep1 + goldDeltaFromLevelUps
            : goldBeforeBatch + goldDeltaFromLevelUps;
        if (goldAfterBatch != goldDispatchBase)
            DispatchPlayerAttributeChanged("Gold", goldDispatchBase, goldAfterBatch, events);
        int hpMaxAfterBatch = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);
        int hpMaxDispatchBase = batch.DispatchedPlayerAttributeChangeEvents.Contains("HealthMax")
            ? hpMaxAfterStep1
            : hpMaxBeforeBatch;
        if (hpMaxAfterBatch != hpMaxDispatchBase)
            DispatchPlayerAttributeChanged("HealthMax", hpMaxDispatchBase, hpMaxAfterBatch, events);

        // 7. P1-17：消费 OutOfCombatBatchResult 中的 RerollRequests / DealtSelectionRequests / ExitSelectionRequested
        ConsumeOutOfCombatBatchRequests(batch, events);

        // 8. Bug D：排空本批次内经 RegisterSpawnedCoreCard 重复技能升阶产生的非融合升阶触发器
        if (_pendingSpawnedUpgradeCardIds.Count > 0 && _nonFusionUpgradeDispatchDepth == 0)
        {
            var queuedUpgrades = new List<string>(_pendingSpawnedUpgradeCardIds);
            _pendingSpawnedUpgradeCardIds.Clear();
            DispatchNonFusionCardUpgrades(queuedUpgrades, events, dirtyCardIds);
        }
    }

    /// <summary>
    /// Bug D 唯一非融合升阶触发器派发入口（覆盖绝境守赢 Fate's Legacy、B1&amp;B2、奇境批量升阶、重复技能升阶等全部非商店二合一升阶路径）：
    /// 统一调用 <see cref="OutOfCombatController.OnCardUpgraded"/>（isFusion: false）并记账挑战进度，带最大重入深度保护杜绝循环升阶死循环。
    /// </summary>
    private void DispatchNonFusionCardUpgrades(
        IEnumerable<string> upgradedCardIds,
        List<IGameSimEvent> events,
        HashSet<string>? dirtyCardIds = null)
    {
        if (_nonFusionUpgradeDispatchDepth >= 4)
            return;

        var uniqueIds = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in upgradedCardIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                uniqueIds.Add(id);
        }
        if (uniqueIds.Count == 0)
            return;

        _nonFusionUpgradeDispatchDepth++;
        try
        {
            foreach (string id in uniqueIds)
            {
                if (!_run.Cards.TryGetValue(id, out var entry) ||
                    entry.Owner != ECombatantId.Player ||
                    entry.CoreCard == null)
                {
                    continue;
                }

                var selCards = CollectSelectionCoreCards();
                var p1Upg = BuildCorePlayerFromRun();
                var upgBatch = OutOfCombatController.OnCardUpgraded(
                    p1Upg,
                    entry.CoreCard,
                    _repo,
                    _rng,
                    isFusion: false,
                    currentEncounterId: _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard,
                    selectionCards: selCards);
                ApplyOutOfCombatBatchWithDirty(p1Upg, upgBatch, events, syncBoardDiffs: true, dirtyCardIds: dirtyCardIds);
                RecordChallengeForCard("TTriggerOnCardUpgraded", entry, isFusion: false);
            }
        }
        finally
        {
            _nonFusionUpgradeDispatchDepth--;
        }
    }

    /// <summary>
    /// D2-P1-07 & D2-P1-09：统一直接 +Level 升级入口（供 ApplyOutOfCombatBatchWithDirty 与 ExecuteEncounterStepSelection 共用），
    /// 逐级无条件累加升级血量、解锁地毯格、递增 PendingLevelUps 并派发 OnPlayerLeveledUp。
    /// </summary>
    private void ApplyDirectLevelUps(
        int levelsGainedDirectly,
        List<IGameSimEvent> events,
        HashSet<string>? dirtyCardIds = null,
        EExperienceType xpType = EExperienceType.Item)
    {
        if (levelsGainedDirectly <= 0) return;
        int startEventIndex = events.Count;
        bool unlockedAnySocket = false;
        ushort initialBeforeUnlockMask = _run.UnlockedSlots;
        var directLeveledTo = new List<int>(levelsGainedDirectly);
        int curLvl = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);
        for (int i = 0; i < levelsGainedDirectly; i++)
        {
            curLvl++;
            int hpInc = _levelUps.HealthIncreaseFor(curLvl);
            if (hpInc <= 0)
                hpInc = _levelUps.MaxLevel > 0 ? _levelUps.HealthIncreaseFor(_levelUps.MaxLevel) : 150;
            int nextMaxHp = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.HealthMax, hpInc, minBase: 1);
            int curHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, nextMaxHp);
            // P2-03：直接升级加血同步收敛至 SetBasePlayerAttribute，保持 BasePlayerAttributes["Health"] 一致
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, Math.Min(nextMaxHp, curHp + hpInc));

            _run.PendingLevelUps++;
            ushort beforeDirectUnlock = _run.UnlockedSlots;
            var unlocked = _run.UnlockCenteredSockets(Math.Max(1, _mode.NumCarpetSocketsUnlockPerLevel));
            _run.HandSocketUnlockMask = _run.UnlockedSlots;
            if (unlocked.Count > 0)
            {
                unlockedAnySocket = true;
                _run.LevelUpEntryUnlockedSlots ??= beforeDirectUnlock;
                events.Add(new GameSimEventSocketsUnlocked(unlocked, _run.UnlockedSlots, EInventorySection.Hand));
            }
            directLeveledTo.Add(curLvl);
        }
        _run.SetBasePlayerAttribute(EPlayerAttributeType.Level, curLvl);

        ushort? savedPreUnlockMask = _preLevelUnlockHandMask;
        if (unlockedAnySocket && initialBeforeUnlockMask != 0)
            _preLevelUnlockHandMask = initialBeforeUnlockMask;
        try
        {
            foreach (int reachedLvl in directLeveledTo)
            {
                var p1Lvl = BuildCorePlayerFromRun();
                p1Lvl.Level = reachedLvl;
                var encCore = GetOrCreateCurrentEncounterCoreCard(_run.CurrentEncounterId);
                var lvlBatch = OutOfCombatController.OnPlayerLeveledUp(
                    p1Lvl,
                    _repo,
                    _rng,
                    newLevel: reachedLvl,
                    currentEncounterId: _run.CurrentEncounterId,
                    activeEncounterCard: _run.CurrentEncounterCoreCard ?? encCore);
                ApplyOutOfCombatBatchWithDirty(p1Lvl, lvlBatch, events, syncBoardDiffs: true, xpType: xpType, dirtyCardIds: dirtyCardIds);
                RecordChallengeLevelUp(reachedLvl);
            }
        }
        finally
        {
            _preLevelUnlockHandMask = savedPreUnlockMask;
        }

        // S-P1-1：若直接升级同批次既解锁新手牌槽（SocketsUnlocked）又发射落入玩家区的新卡（CardSpawned），
        // 因客户端先处理 CardSpawned 后处理 SocketsUnlocked 会被旧掩码拒放，自动标记追加尾部 GameStateSync
        if (unlockedAnySocket)
        {
            for (int idx = startEventIndex; idx < events.Count; idx++)
            {
                if (events[idx] is GameSimEventCardSpawned sp &&
                    sp.CombatantId == ECombatantId.Player &&
                    (sp.Section is EInventorySection.Hand or EInventorySection.Stash || sp.Socket.HasValue))
                {
                    _needsTailStateSyncThisCommand = true;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// D2-P1-09：奇遇步骤扣除声望跌至 <= 0 时的统一濒死救援（Fates）或判负终局闭环。
    /// </summary>
    private bool TryTriggerFatesOrEndDefeatFromStep(Outcome o)
    {
        if (_runEnded) return true;
        int curPrestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 0);
        if (curPrestige > _mode.FatesSpawnAtOrBelowPrestige)
            return false;

        string fatesTemplateId = !string.IsNullOrWhiteSpace(_mode.FatesTemplateId)
            ? _mode.FatesTemplateId
            : "aef5e7d8-ea0b-4e7e-8f3d-6e7ba492fa10";

        if (!_run.FatesUsed && (_pool.IsAssetValid(fatesTemplateId) || _repo.GetCard(fatesTemplateId) != null))
        {
            _run.FatesUsed = true;
            int rescued = Math.Max(1, _mode.FatesAfterPrestige);
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, rescued);
            o.Events.Add(new GameSimEventPlayerPrestigeChanged(rescued - curPrestige));
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            TransitionToEncounterById(fatesTemplateId, o);
            return true;
        }

        if (curPrestige <= 0)
        {
            _run.FatesUsed = true;
            FlushPendingEncounterExitXp(o.Events);
            _run.CurrentEncounterCoreCard = null;
            o.Events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            return TryEndRunToEvents(o.Events, justFinishedPvp: false, triggeredFates: false);
        }

        return false;
    }

    private void ApplyPostCombatMechanicOps(
        PlayerState p1Core,
        IReadOnlyList<BazaarCore.Mods.PostCombatMutationOp>? ops,
        List<IGameSimEvent> events,
        string? stripSimIdPrefix = null)
    {
        if (ops == null || ops.Count == 0) return;

        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            if (op == null || string.IsNullOrWhiteSpace(op.CardInstanceId)) continue;
            string rawCardId = op.CardInstanceId;
            string localCardId;
            if (!string.IsNullOrEmpty(stripSimIdPrefix))
            {
                if (!rawCardId.StartsWith(stripSimIdPrefix, StringComparison.Ordinal))
                    continue;
                localCardId = rawCardId[stripSimIdPrefix.Length..];
            }
            else
            {
                if (rawCardId.StartsWith("opp_", StringComparison.Ordinal))
                    continue;
                localCardId = rawCardId;
            }
            if (!_run.Cards.TryGetValue(localCardId, out var entry) || entry.Owner != ECombatantId.Player)
                continue;

            var coreCard = p1Core.Hand.Cards.FirstOrDefault(c => c.InstanceId == entry.InstanceId)
                ?? p1Core.Stash.Cards.FirstOrDefault(c => c.InstanceId == entry.InstanceId)
                ?? p1Core.Skills.FirstOrDefault(c => c.InstanceId == entry.InstanceId);

            if (string.Equals(op.OpKind, "RemoveCard", StringComparison.OrdinalIgnoreCase))
            {
                RemoveOwnedEntryFromRun(entry);
                if (coreCard != null)
                {
                    p1Core.Hand.Remove(coreCard);
                    p1Core.Stash.Remove(coreCard);
                    p1Core.Skills.Remove(coreCard);
                    _run.HandGrid.Remove(coreCard);
                    _run.StashGrid.Remove(coreCard);
                }
                events.Add(new GameSimEventCardDisposed(entry.InstanceId, ECardDisposalReason.Destroyed));
                LogBoardAudit("MechanicPostCombatRemove", entry.InstanceId, entry.TemplateId.ToString(), $"{entry.Section}:{entry.Socket}", op.Reason ?? op.SourceMechanicId ?? "mechanic");
            }
            else if (string.Equals(op.OpKind, "ModifyCardPermanentAttribute", StringComparison.OrdinalIgnoreCase)
                     && !string.IsNullOrWhiteSpace(op.Attribute)
                     && coreCard != null)
            {
                // P0-32（合流胶水 #3）：战中沙盒与战后持久化统一委托单一权威写入器 MechanicSafeAttributeWriter，
                // 自动执行输出属性固有守卫、0 CD 被动保护、Multiply/CooldownMax/PercentCooldownReduction/Multicast 钳制与四层清洗
                var mechanicsLookup = _modRuntimeContext?.MechanicsById;
                var writeResult = BazaarCore.Mods.MechanicSafeAttributeWriter.ApplyCardAttribute(
                    coreCard,
                    op.Attribute,
                    op.Operation ?? "Add",
                    op.Value,
                    DurationTarget.Permanent,
                    grantIfMissing: op.GrantIfMissing,
                    mechanicsLookup: mechanicsLookup);
                if (!writeResult.Applied)
                    continue;
                if (Enum.TryParse<ECardAttributeType>(op.Attribute, true, out var attrEnum))
                {
                    int attrCap = (int)coreCard.GetCardAttributeCap(op.Attribute);
                    entry.Attributes[attrEnum] = SafeMath.ToSafeInt(coreCard.GetAttribute(op.Attribute), -attrCap, attrCap);
                }
            }
        }
        BazaarCore.Mods.MechanicSafeAttributeWriter.ClampPlayerInvariants(p1Core);
    }

    /// <summary>
    /// P0-03（服务端收口）：允许跨战持久化回写到 RunState.PlayerAttributes 的属性白名单。
    /// 仅放行 Gold / Income / HealthMax / Experience / Prestige / Custom_* 以及由 Core 层明确输出的永久 HealthRegen，
    /// 严禁瞬态战斗属性（Enraged / EnragedDuration / Shield / Burn / Poison / Rage / Tempo / Health 等）跨战泄漏。
    /// </summary>
    public static bool IsPersistentPostCombatPlayerAttribute(EPlayerAttributeType pa, string attrName)
    {
        if (pa is EPlayerAttributeType.Gold
            or EPlayerAttributeType.Income
            or EPlayerAttributeType.HealthMax
            or EPlayerAttributeType.Experience
            or EPlayerAttributeType.Prestige
            or EPlayerAttributeType.HealthRegen)
        {
            return true;
        }
        return !string.IsNullOrEmpty(attrName)
            && attrName.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase);
    }

    public void ApplyPostCombatPermanentSync(
        PlayerState p1Core,
        PostCombatPermanentSyncResult permSync,
        List<IGameSimEvent> events)
    {
        // 1. 永久变形（W1-B P0-06 接缝：落盘全部 1:N 产物并打包进单条 GameSimEventCardTransformed）与非变形更新卡三层同步（P0-04）
        foreach (var delta in permSync.UpdatedCards)
        {
            if (delta.TransformedReplacementCard == null)
            {
                var updatedEntry = _run.Cards.GetValueOrDefault(delta.InstanceId) ?? FindEntryByCoreCard(delta.SourceCard);
                if (updatedEntry?.CoreCard != null)
                {
                    // #92：严禁提前原地覆写 updatedEntry.Tier / updatedEntry.Enchantment，
                    // 统一交由 SyncEntryFromCoreCardAndDiff 原子比对并发射 GameSimEventCardUpgraded / GameSimEventCardEnchanted
                    events.AddRange(_run.SyncEntryFromCoreCardAndDiff(updatedEntry, _repo.GameMode.StandardPrices));
                }
                continue;
            }

            var oldEntry = _run.Cards.GetValueOrDefault(delta.InstanceId) ?? FindEntryByCoreCard(delta.SourceCard);
            if (oldEntry == null) continue;

            // 防双计：若战中官方系统卡 [PlayerAttributes] Reagents Transformed 已通过 permSync.PlayerAttributeDeltas["Custom_9"]
            // 统一上报永久增量，则不再在永久变形分支重复累加 Custom_9。
            if (permSync.PlayerReagentsTransformedDelta <= 0 && !permSync.PlayerAttributeDeltas.ContainsKey("Custom_9"))
                _run.TrackReagentTransformIfApplicable(delta.SourceCard, oldEntry);
            var oldSec = oldEntry.Section;
            int oldSlot = oldEntry.Socket.HasValue ? (int)oldEntry.Socket.Value : delta.TransformedReplacementCard.StartSlot;
            string oldLoc = $"{oldSec}:{oldEntry.Socket}";
            RemoveOwnedEntryFromRun(oldEntry);
            if (delta.SourceCard != null)
            {
                _run.HandGrid.Remove(delta.SourceCard);
                _run.StashGrid.Remove(delta.SourceCard);
            }

            // 聚合全部 1..N 替换产物（优先 delta.TransformedReplacementCard + AdditionalTransformedReplacements，兼容 PermanentReplacements）
            var allReps = new List<CardInstance>(1 + delta.AdditionalTransformedReplacements.Count)
            {
                delta.TransformedReplacementCard
            };
            var seenRepRefs = new HashSet<CardInstance>(ReferenceEqualityComparer.Instance) { delta.TransformedReplacementCard };
            foreach (var extra in delta.AdditionalTransformedReplacements)
            {
                if (extra != null && seenRepRefs.Add(extra))
                    allReps.Add(extra);
            }
            if (allReps.Count == 1 &&
                permSync.PermanentReplacements.TryGetValue(delta.InstanceId, out var fullList) &&
                fullList != null && fullList.Count > 1)
            {
                for (int r = 1; r < fullList.Count; r++)
                {
                    if (fullList[r] != null && seenRepRefs.Add(fullList[r]))
                        allReps.Add(fullList[r]);
                }
            }

            var simTransformations = new List<SimEventCardTransformation>(allReps.Count);
            int slotCursor = Math.Max(0, oldSlot);
            for (int r = 0; r < allReps.Count; r++)
            {
                var repCore = allReps[r];
                repCore.IsCombatTemporary = false;
                repCore.TransformedFromInstanceId = null;

                int preferredSlot = r == 0 ? oldSlot : Math.Clamp(slotCursor, 0, 9);
                var newEntry = RegisterSpawnedCoreCard(
                    repCore,
                    oldSec,
                    preferredSlot,
                    emitSpawnEvent: false,
                    events);

                slotCursor += Math.Max(1, repCore.SlotWidth);
                if (newEntry != null)
                {
                    simTransformations.Add(new SimEventCardTransformation(
                        newEntry.InstanceId,
                        newEntry.TemplateId.ToString(),
                        newEntry.Type,
                        ECombatantId.Player,
                        newEntry.Section,
                        newEntry.Socket));
                    LogBoardAudit("CombatTransform", newEntry.InstanceId, newEntry.TemplateId.ToString(), oldLoc, $"{newEntry.Section}:{newEntry.Socket}");
                }
                else
                {
                    LogBoardAudit("CombatTransformDroppedFullBoard", oldEntry.InstanceId, repCore.Template.Id, oldLoc, $"DroppedFull(w={repCore.SlotWidth})");
                }
            }

            if (simTransformations.Count > 0)
            {
                events.Add(new GameSimEventCardTransformed(
                    "cmb_" + oldEntry.InstanceId,
                    oldEntry.InstanceId,
                    simTransformations));
            }
            else
            {
                events.Add(new GameSimEventCardDisposed(oldEntry.InstanceId, ECardDisposalReason.Cleared));
            }
        }

        // 2. 战斗中为 P1 永久生成的非临时道具/技能（Bug-03 双保险：严禁战时临时幻影 hex_phantom_* 回写进局外盘面）
        foreach (var spawnedCore in permSync.SpawnedCards)
        {
            if (IsCombatTemporaryPhantomCard(spawnedCore)) continue;
            if (FindEntryByCoreCard(spawnedCore) != null) continue;
            EInventorySection? sec = p1Core.Stash.Cards.Contains(spawnedCore)
                ? EInventorySection.Stash
                : (spawnedCore.Template.Type == "Skill"
                    ? null
                    : EInventorySection.Hand);
            RegisterSpawnedCoreCard(spawnedCore, sec, spawnedCore.StartSlot, emitSpawnEvent: true, events);
        }

        // 3. 战斗内永久获得的玩家属性增量 + P0-03/P0-04 玩家 Day/Hour 限时层无损同步（严防 TitanVitality 跨战膨胀与 Relax 当日血量烘进永久层）
        int prevEffectiveHealthMax = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);
        int xpToGrant = 0;
        foreach (var (attrName, diff) in permSync.PlayerAttributeDeltas)
        {
            int intDiff = (int)Math.Round(diff);
            if (intDiff == 0) continue;

            if (attrName.Equals("Experience", StringComparison.OrdinalIgnoreCase))
            {
                if (intDiff > 0) xpToGrant += intDiff;
                continue;
            }
            if (!Enum.TryParse<EPlayerAttributeType>(attrName, true, out var pa)) continue;
            if (!IsPersistentPostCombatPlayerAttribute(pa, attrName)) continue;

            int? minBase = pa switch
            {
                EPlayerAttributeType.Gold or EPlayerAttributeType.Prestige or EPlayerAttributeType.Experience or EPlayerAttributeType.HealthRegen or EPlayerAttributeType.Custom_3 or EPlayerAttributeType.Custom_9 => 0,
                EPlayerAttributeType.HealthMax => 1,
                _ => null,
            };
            int oldVal = _run.PlayerAttributes.GetValueOrDefault(pa, 0);
            int nextVal = _run.AdjustBasePlayerAttribute(pa, intDiff, minBase);
            // 保持 p1Core 基础值与 _run.BasePlayerAttributes 一致，避免同场存在限时层时 L6695 丢失战中永久增量
            string paKey = pa.ToString();
            if (_run.BasePlayerAttributes.TryGetValue(paKey, out double syncedBaseVal))
                p1Core.Attributes[paKey] = syncedBaseVal;

            if (pa == EPlayerAttributeType.Gold && nextVal > oldVal && !permSync.PlayerAttributeDeltas.ContainsKey("Custom_3"))
                _run.IncrementPlayerAttribute(EPlayerAttributeType.Custom_3, nextVal - oldVal);
            else if (pa == EPlayerAttributeType.Income && intDiff > 0)
                events.Add(new GameSimEventPlayerIncomeGained((uint)intDiff));
            else if (pa == EPlayerAttributeType.Prestige)
                events.Add(new GameSimEventPlayerPrestigeChanged(intDiff));
        }

        bool hasTimedPlayerLayerDeltas =
            permSync.PlayerDayAddDeltas.Count > 0 ||
            permSync.PlayerDayAdditiveMultDeltas.Count > 0 ||
            permSync.PlayerDayPureMultChanges.Count > 0 ||
            permSync.PlayerHourAddDeltas.Count > 0 ||
            permSync.PlayerHourAdditiveMultDeltas.Count > 0 ||
            permSync.PlayerHourPureMultChanges.Count > 0;

        if (hasTimedPlayerLayerDeltas)
        {
            var prevLayeredKeys = CollectCurrentRunLayeredAttributeKeys();
            SyncTrackedPlayerTempModifiersFromCore(p1Core);
            SyncLayeredPlayerAttributesFromCore(p1Core, prevLayeredKeys);
        }

        // 统一按有效 HealthMax 净增量校准当前血量（覆盖永久与 Day/Hour 层血上限增量，并同步收敛至 SetBasePlayerAttribute）
        int nextEffectiveHealthMax = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, prevEffectiveHealthMax);
        int effectiveMaxHpDiff = nextEffectiveHealthMax - prevEffectiveHealthMax;
        if (effectiveMaxHpDiff != 0)
        {
            int curHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, prevEffectiveHealthMax);
            int targetHp = effectiveMaxHpDiff > 0
                ? Math.Min(nextEffectiveHealthMax, curHp + effectiveMaxHpDiff)
                : Math.Min(curHp, nextEffectiveHealthMax);
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, targetHp);
        }

        if (xpToGrant > 0)
        {
            GrantExperienceToList(events, xpToGrant, EExperienceType.Combat);
        }
    }

    private RunState.CardEntry? RegisterSpawnedCoreCard(
        CardInstance core,
        EInventorySection? preferredSection,
        int preferredSlot,
        bool emitSpawnEvent,
        List<IGameSimEvent> events)
        => RegisterSpawnedCoreCardCore(core, preferredSection, preferredSlot, emitSpawnEvent, events, allowSectionFallback: true);

    private RunState.CardEntry? RegisterSpawnedCoreCardCore(
        CardInstance core,
        EInventorySection? preferredSection,
        int preferredSlot,
        bool emitSpawnEvent,
        List<IGameSimEvent> events,
        bool allowSectionFallback)
    {
        ECardType cardType = ShopEngine.ParseCardType(core.Template.Type);
        if (cardType == ECardType.Item)
        {
            EnsureMetadataOverridesInitialized();
            _run.MetadataOverrides?.ApplyToCard(core);
        }

        // BUG-Y45B：全路径统一强制玩家技能模板唯一性（覆写局外/战后/预设/奇遇所有衍生赐技），
        // 已持有同模板技能时按 Q38/Q39 规则原地升阶或满阶静默跳过，绝不向 _run.Cards 写入重复技能副本。
        if (cardType == ECardType.Skill)
        {
            Guid skillWireGuid = ResolveSafeWireGuid(core.Template.Id, cardType);
            var existingSkill = _run.FindOwnedPlayerSkillByTemplate(core.Template.Id, skillWireGuid);
            if (existingSkill != null)
            {
                existingSkill.Section = null;
                existingSkill.Socket = null;
                ETier incomingTier = ShopEngine.ParseTier(core.Tier.ToString());
                var upgradedTier = RunState.ComputeSkillDuplicateUpgradeTier(existingSkill.Tier, incomingTier);
                if (upgradedTier is ETier nextTier)
                {
                    UpgradeCardEntryToTier(existingSkill, nextTier, dirtyCardIds: null, uiRefreshEvents: events);
                    events.Add(new GameSimEventCardUpgraded(existingSkill.InstanceId, nextTier));
                    if (emitSpawnEvent)
                        _pendingSpawnedUpgradeCardIds.Add(existingSkill.InstanceId);
                }
                return null;
            }
        }
        string prefix = cardType switch
        {
            ECardType.Skill => "skl",
            ECardType.SocketEffect => "skt",
            _ => "itm",
        };
        string instId = !string.IsNullOrEmpty(core.InstanceId) && !_run.Cards.ContainsKey(core.InstanceId)
            ? core.InstanceId
            : _shop.NewId(prefix);

        // W1-B P0-04 接缝：统一收口至 CardInstance.CloneNonCombatState，完整保留三层属性、Day/Hour/Permanent 附魔与临时品阶
        if (!string.Equals(core.InstanceId, instId, StringComparison.Ordinal))
        {
            var aligned = core.CloneNonCombatState(instId);
            aligned.IsFlying = core.IsFlying;
            aligned.Heated = core.Heated;
            aligned.Chilled = core.Chilled;
            if (core.Tier != core.PermanentTier)
                aligned.SetTier(core.Tier, isTemporary: true);
            core = aligned;
        }

        EInventorySection? actualSection = preferredSection;
        EContainerSocketId? actualSocket = null;

        var displacedNeighbors = new List<(RunState.CardEntry Entry, EContainerSocketId NewSocket, EInventorySection Section)>();
        RunState.CardEntry? overwrittenSocketEffectEntry = null;
        if (cardType == ECardType.Item)
        {
            _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
            _run.StashGrid.UnlockedMask = 1023;
            actualSection ??= EInventorySection.Hand;
            BoardGrid primary = actualSection == EInventorySection.Stash ? _run.StashGrid : _run.HandGrid;
            BoardGrid fallback = actualSection == EInventorySection.Stash ? _run.HandGrid : _run.StashGrid;

            bool placed = false;
            if (_preLevelUnlockHandMask is ushort preMask && preMask != 0 &&
                actualSection == EInventorySection.Hand &&
                (preferredSlot < 0 || preferredSlot >= BoardGrid.Capacity || (preMask & (1 << preferredSlot)) == 0))
            {
                _run.HandGrid.UnlockedMask = preMask;
                if (primary.CountFreeUnlockedSlots() >= core.SlotWidth)
                    placed = primary.TryAddAuto(core);
                _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
            }
            if (!placed && primary.CountFreeUnlockedSlots() >= core.SlotWidth)
            {
                placed = preferredSlot >= 0 && primary.TryPlaceWithDisplaceOrSwap(core, preferredSlot);
                if (!placed)
                    placed = primary.TryAddAuto(core);
            }

            BoardGrid placedGrid = primary;
            if (!placed && allowSectionFallback && fallback.CountFreeUnlockedSlots() >= core.SlotWidth)
            {
                placed = fallback.TryAddAuto(core);
                if (placed)
                {
                    actualSection = actualSection == EInventorySection.Stash ? EInventorySection.Hand : EInventorySection.Stash;
                    placedGrid = fallback;
                }
            }

            if (placed && core.StartSlot >= 0)
            {
                actualSocket = (EContainerSocketId)Math.Clamp(core.StartSlot, 0, 9);
                SyncGridNeighborSockets(placedGrid, core, actualSection.Value, displacedNeighbors);
            }
            else
            {
                // P1-1：手牌与背包均满时严禁插入 Socket == null 的幽灵物品到 _run.Cards 或发射 CardSpawned(Socket=null) 导致客户端容器脱节/崩溃
                core.StartSlot = -1;
                LogBoardAudit("SpawnDroppedFullBoard", instId, core.Template.Id, actualSection?.ToString() ?? "Hand", $"Full(w={core.SlotWidth})");
                return null;
            }
        }
        else if (cardType == ECardType.SocketEffect)
        {
            // P0-7 & P0-23：SocketEffect 挂在 Owner=Player, Section=Hand 下，严格分配已解锁槽位 (0..9)，不写入 HandGrid/StashGrid；
            // 若目标槽位已存在旧 SocketEffect，稍后以 GameSimEventCardTransformed 替代 CardSpawned 避免客户端占位拒放。
            _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
            actualSection = EInventorySection.Hand;
            int slot = (preferredSlot is >= 0 and < BoardGrid.Capacity && _run.HandGrid.IsSlotUnlocked(preferredSlot))
                ? preferredSlot
                : (core.StartSlot is >= 0 and < BoardGrid.Capacity && _run.HandGrid.IsSlotUnlocked(core.StartSlot)
                    ? core.StartSlot
                    : FindFreeSocketEffectSlot());
            if (slot >= 0)
            {
                core.StartSlot = slot;
                actualSocket = (EContainerSocketId)slot;
                overwrittenSocketEffectEntry = _run.Cards.Values.FirstOrDefault(c =>
                    c.Owner == ECombatantId.Player &&
                    c.Type == ECardType.SocketEffect &&
                    c.Socket == actualSocket &&
                    !string.Equals(c.InstanceId, instId, StringComparison.Ordinal));
                if (overwrittenSocketEffectEntry != null)
                {
                    RemoveOwnedEntryFromRun(overwrittenSocketEffectEntry);
                }
            }
            else
            {
                core.StartSlot = -1;
                actualSocket = null;
            }
        }
        else
        {
            actualSection = null;
        }

        EEnchantmentType? ench = null;
        if (!string.IsNullOrEmpty(core.Enchantment) &&
            Enum.TryParse<EEnchantmentType>(core.Enchantment, true, out var parsedEnch))
        {
            ench = parsedEnch;
        }

        Guid wireGuid = ResolveSafeWireGuid(core.Template.Id, cardType);
        string? customCardId = !string.Equals(core.Template.Id, wireGuid.ToString(), StringComparison.OrdinalIgnoreCase)
            ? core.Template.Id
            : null;
        if (customCardId != null)
            _run.VisualBindingsRevision++;

        ECardSize effectiveWireSize = cardType == ECardType.Item
            ? core.EffectiveSize switch
            {
                CardSize.Large => ECardSize.Large,
                CardSize.Medium => ECardSize.Medium,
                _ => ECardSize.Small,
            }
            : ShopEngine.ParseSize(core.Template.Size);

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = cardType,
            Size = effectiveWireSize,
            Tier = ShopEngine.ParseTier(core.Tier.ToString()),
            Enchantment = ench,
            Owner = ECombatantId.Player,
            Section = actualSection,
            Socket = actualSocket,
        };
        entry.BindAlignedCoreCard(core);
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(_run, entry);
        RunState.PopulateMetaFromTemplate(entry, _pool.Get(core.Template.Id), core.Template);
        _run.SyncEntryFromCoreCardAndDiff(entry, _repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);

        if (cardType == ECardType.Item)
        {
            var baseSize = ShopEngine.ParseSize(core.Template.Size);
            var (buy, _) = ShopEngine.PriceFor(baseSize, entry.Tier, _repo.GameMode.StandardPrices);
            if (!entry.Attributes.ContainsKey(ECardAttributeType.BuyPrice))
                entry.Attributes[ECardAttributeType.BuyPrice] = buy;
            entry.Attributes[ECardAttributeType.SellPrice] = _run.ResolveAuthoritativeSellPrice(entry, _repo.GameMode.StandardPrices);
        }

        _run.Cards[instId] = entry;
        if (displacedNeighbors.Count > 0)
        {
            // S-P1-2：衍生/变形发卡触发邻卡挤位时，客户端先执行 CardSpawned 会触发 TryAddToContainer(force:true) 误删旧邻卡，
            // 自动标记追加尾部 GameStateSync 强对齐玩家容器
            _needsTailStateSyncThisCommand = true;
        }
        foreach (var mv in displacedNeighbors)
        {
            events.Add(new GameSimEventCardMoved(mv.Entry.InstanceId, ECombatantId.Player, mv.Section, mv.NewSocket));
        }
        if (emitSpawnEvent)
        {
            if (cardType == ECardType.SocketEffect && overwrittenSocketEffectEntry != null)
            {
                events.Add(new GameSimEventCardTransformed(
                    "skt_ovr_" + overwrittenSocketEffectEntry.InstanceId,
                    overwrittenSocketEffectEntry.InstanceId,
                    new List<SimEventCardTransformation>
                    {
                        new(
                            entry.InstanceId,
                            entry.TemplateId.ToString(),
                            entry.Type,
                            ECombatantId.Player,
                            entry.Section,
                            entry.Socket)
                    }));
            }
            else if (cardType != ECardType.SocketEffect || entry.Socket.HasValue)
            {
                events.Add(new GameSimEventCardSpawned(
                    instId,
                    entry.TemplateId.ToString(),
                    entry.Type,
                    ECombatantId.Player,
                    entry.Section,
                    entry.Socket));
                if (cardType == ECardType.Skill)
                    events.Add(new GameSimEventPlayerSkillEquipped(instId, ECombatantId.Player));
            }
        }

        return entry;
    }

    private RunState.CardEntry? FindEntryByCoreCard(CardInstance core)
        => _run.Cards.Values.FirstOrDefault(e => ReferenceEquals(e.CoreCard, core) || e.InstanceId == core.InstanceId);

    /// <summary>
    /// P0-23：在玩家已解锁的手牌槽位中查找首个空闲 SocketEffect 槽位，严格过滤 <c>_run.HandGrid.IsSlotUnlocked(i)</c>，
    /// 彻底避免 Day 1-2 落入锁定槽 Socket_0 遭客户端静默拒放。
    /// </summary>
    public int FindFreeSocketEffectSlot()
    {
        _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
        var used = new HashSet<int>();
        foreach (var c in _run.Cards.Values)
        {
            if (c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect && c.Socket.HasValue)
                used.Add((int)c.Socket.Value);
        }
        for (int i = 0; i < BoardGrid.Capacity; i++)
        {
            if (_run.HandGrid.IsSlotUnlocked(i) && !used.Contains(i))
                return i;
        }
        // 全部已解锁槽均已被占用时，退回首个已解锁槽位（调用方将按同槽覆盖转为 CardTransformed），绝不落入锁定槽
        for (int i = 0; i < BoardGrid.Capacity; i++)
        {
            if (_run.HandGrid.IsSlotUnlocked(i))
                return i;
        }
        return -1;
    }

    private void RemoveOwnedEntryFromRun(RunState.CardEntry entry)
    {
        EnchantmentConvergenceHub.NotifyOwnedEnchantmentOwnershipChanged(_run, entry);
        if (entry.CoreCard != null)
        {
            _run.HandGrid.Remove(entry.CoreCard);
            _run.StashGrid.Remove(entry.CoreCard);
        }
        _run.Cards.Remove(entry.InstanceId);
        _run.SelectionSet.Remove(entry.InstanceId);
    }

    private static EInventorySection? ParseSection(string? sec) => sec switch
    {
        "Stash" => EInventorySection.Stash,
        "Hand" => EInventorySection.Hand,
        _ => null,
    };

    private void ClearHourModifiersOnRun(List<IGameSimEvent>? events = null)
    {
        // D2-P1-08：基于独立基础值正向还原玩家 Hour 临时层（含 AdditiveMult 与 PureMult==0 场景零损恢复）
        if (_playerHourAdd.Count > 0 || _playerHourMult.Count > 0 || _run.PlayerHourAdditiveMult.Count > 0)
        {
            var p1 = BuildCorePlayerFromRun();
            p1.ClearEndOfHourModifiers();
            _playerHourAdd.Clear();
            _playerHourMult.Clear();
            _run.PlayerHourAdditiveMult.Clear();
            SyncEffectivePlayerAttributesFromCore(p1);
        }
        bool anyCardCleared = false;
        foreach (var entry in _run.Cards.Values)
        {
            if (entry.CoreCard == null) continue;
            var cc = entry.CoreCard;
            if (cc.HourAdd.Count > 0 || cc.HourMult.Count > 0 || cc.HourAdditiveMult.Count > 0
                || cc.HourTags.Count > 0 || cc.HourRemovedTags.Count > 0
                || !string.IsNullOrEmpty(cc.HourEnchantment)
                || cc.HourExtraEnchantments.Count > 0)
            {
                anyCardCleared = true;
            }
            cc.ClearEndOfHourModifiers();
        }
        if (anyCardCleared)
        {
            // #92：清理 Hour 临时层后必须重算局外光环再差分（如附魔自带光环或按附魔计数的关联光环），
            // 且到期附魔回退（含 B -> 原永久 A）一律置 IsReverted=true 避免客户端重播 3 秒附魔动画
            RecalculateAurasAndSyncBoardCore(events ?? new List<IGameSimEvent>(), treatEnchantmentChangeAsRevert: true);
        }
    }

    private void ClearDayModifiersOnRun(List<IGameSimEvent>? events = null)
    {
        if (_playerDayAdd.Count > 0 || _playerDayMult.Count > 0 || _run.PlayerDayAdditiveMult.Count > 0)
        {
            var p1 = BuildCorePlayerFromRun();
            p1.ClearEndOfDayModifiers();
            _playerDayAdd.Clear();
            _playerDayMult.Clear();
            _run.PlayerDayAdditiveMult.Clear();
            SyncEffectivePlayerAttributesFromCore(p1);
        }
        bool anyCardCleared = false;
        foreach (var entry in _run.Cards.Values)
        {
            if (entry.CoreCard == null) continue;
            var cc = entry.CoreCard;
            if (cc.DayAdd.Count > 0 || cc.DayMult.Count > 0 || cc.DayAdditiveMult.Count > 0
                || cc.DayTags.Count > 0 || cc.DayRemovedTags.Count > 0
                || !string.IsNullOrEmpty(cc.DayEnchantment)
                || cc.DayExtraEnchantments.Count > 0
                || cc.HourAdd.Count > 0 || cc.HourMult.Count > 0 || cc.HourAdditiveMult.Count > 0
                || cc.HourTags.Count > 0 || cc.HourRemovedTags.Count > 0
                || !string.IsNullOrEmpty(cc.HourEnchantment)
                || cc.HourExtraEnchantments.Count > 0)
            {
                anyCardCleared = true;
            }
            cc.ClearEndOfDayModifiers();
        }
        if (anyCardCleared)
        {
            // #92：清理 Day/Hour 临时层后重算局外光环再差分（覆盖神秘口味 Mystery Flavor 等 UntilEndOfDay 附魔），
            // 到期回退（含 B -> 原永久 A）显式置 IsReverted=true
            RecalculateAurasAndSyncBoardCore(events ?? new List<IGameSimEvent>(), treatEnchantmentChangeAsRevert: true);
        }
    }

    private void SyncTrackedPlayerTempModifiersFromCore(PlayerState ps)
    {
        // D2-P1-08：严格通过 PlayerLayerModifierBridge 提取纯净 PureMult 与独立 AdditiveMult，彻底杜绝 (1+add)^2 双重乘算
        _playerHourAdd.Clear();
        foreach (var (k, v) in ps.HourAdd)
            if (Math.Abs(v) > 1e-9) _playerHourAdd[k] = v;
        PlayerLayerModifierBridge.CopyHourPureMults(ps, _playerHourMult);
        _run.PlayerHourAdditiveMult.Clear();
        foreach (var (k, v) in ps.HourAdditiveMult)
            if (Math.Abs(v) > 1e-9) _run.PlayerHourAdditiveMult[k] = v;

        _playerDayAdd.Clear();
        foreach (var (k, v) in ps.DayAdd)
            if (Math.Abs(v) > 1e-9) _playerDayAdd[k] = v;
        PlayerLayerModifierBridge.CopyDayPureMults(ps, _playerDayMult);
        _run.PlayerDayAdditiveMult.Clear();
        foreach (var (k, v) in ps.DayAdditiveMult)
            if (Math.Abs(v) > 1e-9) _run.PlayerDayAdditiveMult[k] = v;

        _run.PlayerAuraAdd.Clear();
        foreach (var (k, v) in ps.AuraAdd)
            if (Math.Abs(v) > 1e-9) _run.PlayerAuraAdd[k] = v;
        PlayerLayerModifierBridge.CopyAuraPureMults(ps, _run.PlayerAuraMult);
        _run.PlayerAuraAdditiveMult.Clear();
        foreach (var (k, v) in ps.AuraAdditiveMult)
            if (Math.Abs(v) > 1e-9) _run.PlayerAuraAdditiveMult[k] = v;

        if (ps.ExclusionSetInitialized || ps.ExclusionSet.Count > 0)
        {
            _run.ExclusionSet.Clear();
            foreach (string exId in ps.ExclusionSet)
                _run.ExclusionSet.Add(exId);
            if (_run.CustomRules?.AllowMultiplePartnerPortals == true)
                _run.ExclusionSet.Remove(OfficialStartingEventCatalog.PartnerPortalCardId);
            _run.ExclusionSetInitialized = true;
        }
    }

    /// <summary>
    /// SA-03：将本批次经增量/升级/变形追踪写入 _run.BasePlayerAttributes 的最新永久基础值回填至 ps.Attributes，
    /// 供重算光环或 syncBoardDiffs == false 收尾时 SyncLayeredPlayerAttributesFromCore 读取权威基线。
    /// </summary>
    private void SyncRunBasePlayerAttributesToCore(PlayerState ps)
    {
        foreach (var (baseKey, baseVal) in _run.BasePlayerAttributes)
        {
            if (string.IsNullOrWhiteSpace(baseKey) || !double.IsFinite(baseVal)) continue;
            if (baseKey.Equals("Health", StringComparison.OrdinalIgnoreCase) ||
                baseKey.Equals("Level", StringComparison.OrdinalIgnoreCase) ||
                baseKey.Equals("Experience", StringComparison.OrdinalIgnoreCase))
                continue;
            ps.Attributes[baseKey] = baseVal;
        }
        ps.Attributes["Gold"] = _run.BasePlayerAttributes.TryGetValue("Gold", out double baseGold)
            ? baseGold
            : _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        ps.Attributes["Custom_3"] = _run.BasePlayerAttributes.TryGetValue("Custom_3", out double baseC3)
            ? baseC3
            : _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_3, 0);
        ps.Attributes["Custom_9"] = _run.BasePlayerAttributes.TryGetValue("Custom_9", out double baseC9)
            ? baseC9
            : _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Custom_9, 0);
    }

    private HashSet<string> CollectCurrentRunLayeredAttributeKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in _run.PlayerAuraAdd.Keys) keys.Add(k);
        foreach (var k in _run.PlayerAuraMult.Keys) keys.Add(k);
        foreach (var k in _run.PlayerAuraAdditiveMult.Keys) keys.Add(k);
        foreach (var k in _run.PlayerHourAdd.Keys) keys.Add(k);
        foreach (var k in _run.PlayerHourMult.Keys) keys.Add(k);
        foreach (var k in _run.PlayerHourAdditiveMult.Keys) keys.Add(k);
        foreach (var k in _run.PlayerDayAdd.Keys) keys.Add(k);
        foreach (var k in _run.PlayerDayMult.Keys) keys.Add(k);
        foreach (var k in _run.PlayerDayAdditiveMult.Keys) keys.Add(k);
        return keys;
    }

    private static int ClampEffectivePlayerAttributeDisplay(EPlayerAttributeType pa, int rawEff) => pa switch
    {
        EPlayerAttributeType.HealthMax => Math.Max(1, rawEff),
        EPlayerAttributeType.Gold or EPlayerAttributeType.Prestige or EPlayerAttributeType.Experience => Math.Max(0, rawEff),
        _ => rawEff,
    };

    private void SyncEffectivePlayerAttributesFromCore(PlayerState ps)
    {
        foreach (EPlayerAttributeType pa in Enum.GetValues<EPlayerAttributeType>())
        {
            if (pa is EPlayerAttributeType.Experience or EPlayerAttributeType.Level or EPlayerAttributeType.Health) continue;
            string key = pa.ToString();
            // P1-18 & P0-03 & D2-P1-08：同步 _run.PlayerAttributes 已有键、携带 Aura/Hour/Day 修饰层（含 AdditiveMult）的键，
            // 以及跨战/局外持久化白名单键；严禁把 PlayerState 构造自带的战斗瞬态默认属性反向泄漏回 _run.PlayerAttributes。
            bool hasModifierLayer = ps.AuraAdd.ContainsKey(key)
                || ps.AuraMult.ContainsKey(key)
                || ps.AuraAdditiveMult.ContainsKey(key)
                || ps.HourAdd.ContainsKey(key)
                || ps.HourMult.ContainsKey(key)
                || ps.HourAdditiveMult.ContainsKey(key)
                || ps.DayAdd.ContainsKey(key)
                || ps.DayMult.ContainsKey(key)
                || ps.DayAdditiveMult.ContainsKey(key);
            bool isPersistentWhitelistWithValue = IsPersistentSyncPlayerAttribute(pa, key)
                && ps.Attributes.TryGetValue(key, out double rawVal)
                && Math.Abs(rawVal) > 1e-6;
            if (!_run.PlayerAttributes.ContainsKey(pa) && !hasModifierLayer && !isPersistentWhitelistWithValue) continue;
            if (ps.Attributes.TryGetValue(key, out double baseVal) && double.IsFinite(baseVal))
                _run.BasePlayerAttributes[key] = baseVal;
            int eff = ClampEffectivePlayerAttributeDisplay(pa, (int)Math.Round(ps.GetAttribute(key)));
            if (_run.PlayerAttributes.GetValueOrDefault(pa, 0) != eff)
                _run.PlayerAttributes[pa] = eff;
            _run.LastDerivedPlayerAttributes[pa] = eff;
        }

        // 确保 Health 不越界超出最新有效 HealthMax，并保持 BasePlayerAttributes["Health"] 同步
        int syncedMaxHp = Math.Max(1, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth));
        int syncedHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, syncedMaxHp);
        int clampedHp = Math.Clamp(syncedHp, 0, syncedMaxHp);
        if (clampedHp != syncedHp ||
            !_run.BasePlayerAttributes.TryGetValue("Health", out double syncedBaseHp) ||
            Math.Abs(syncedBaseHp - clampedHp) > 1e-6)
        {
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, clampedHp);
        }
        else
        {
            _run.LastDerivedPlayerAttributes[EPlayerAttributeType.Health] = clampedHp;
        }
    }

    private static bool IsPersistentSyncPlayerAttribute(EPlayerAttributeType pa, string key)
        => pa is EPlayerAttributeType.Gold
            or EPlayerAttributeType.Income
            or EPlayerAttributeType.HealthMax
            or EPlayerAttributeType.Prestige
            or EPlayerAttributeType.HealthRegen
            or EPlayerAttributeType.RerollCostModifier
        || key.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 回写当前带有 Aura/Hour/Day 修饰层、或先前曾带修饰层现已移除需要回落的玩家属性及 RerollCostModifier（用于 ApplyOutOfCombatBatch / 战后同步收尾），
    /// 绝不用旧 ps.Attributes 覆盖批次中由外部/TrackReagentTransformIfApplicable 增量写入的 Custom_9/Custom_3/Gold 等基础值，
    /// 并确保光环或限时层移除后展示值即时回落且 Health 同步下钳至 <= HealthMax。
    /// </summary>
    private void SyncLayeredPlayerAttributesFromCore(PlayerState ps, IReadOnlySet<string>? previouslyLayeredKeys = null)
    {
        foreach (EPlayerAttributeType pa in Enum.GetValues<EPlayerAttributeType>())
        {
            if (pa is EPlayerAttributeType.Experience or EPlayerAttributeType.Level or EPlayerAttributeType.Health) continue;
            string key = pa.ToString();
            bool hasModifierLayer = ps.AuraAdd.ContainsKey(key)
                || ps.AuraMult.ContainsKey(key)
                || ps.AuraAdditiveMult.ContainsKey(key)
                || ps.HourAdd.ContainsKey(key)
                || ps.HourMult.ContainsKey(key)
                || ps.HourAdditiveMult.ContainsKey(key)
                || ps.DayAdd.ContainsKey(key)
                || ps.DayMult.ContainsKey(key)
                || ps.DayAdditiveMult.ContainsKey(key);
            bool wasPreviouslyLayered = previouslyLayeredKeys != null && previouslyLayeredKeys.Contains(key);
            if (!hasModifierLayer && !wasPreviouslyLayered && pa != EPlayerAttributeType.RerollCostModifier) continue;
            if (!hasModifierLayer && !wasPreviouslyLayered && !_run.PlayerAttributes.ContainsKey(pa) && !ps.Attributes.ContainsKey(key)) continue;
            int eff = ClampEffectivePlayerAttributeDisplay(pa, (int)Math.Round(ps.GetAttribute(key)));
            if (_run.PlayerAttributes.GetValueOrDefault(pa, 0) != eff)
                _run.PlayerAttributes[pa] = eff;
            _run.LastDerivedPlayerAttributes[pa] = eff;
        }

        int curMaxHp = Math.Max(1, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth));
        int curHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, curMaxHp);
        int clampedHp = Math.Clamp(curHp, 0, curMaxHp);
        if (clampedHp != curHp ||
            !_run.BasePlayerAttributes.TryGetValue("Health", out double layeredBaseHp) ||
            Math.Abs(layeredBaseHp - clampedHp) > 1e-6)
        {
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, clampedHp);
        }
        else
        {
            _run.LastDerivedPlayerAttributes[EPlayerAttributeType.Health] = clampedHp;
        }
    }

    private void ClearTrackedPlayerTempModifiers(bool clearHour, bool clearDay, bool clearAura = false)
    {
        if (clearHour)
        {
            _playerHourAdd.Clear();
            _playerHourMult.Clear();
            _run.PlayerHourAdditiveMult.Clear();
        }
        if (clearDay)
        {
            _playerDayAdd.Clear();
            _playerDayMult.Clear();
            _run.PlayerDayAdditiveMult.Clear();
        }
        if (clearAura)
        {
            _run.PlayerAuraAdd.Clear();
            _run.PlayerAuraMult.Clear();
            _run.PlayerAuraAdditiveMult.Clear();
        }
    }

    // ── V9 Stage A：棋盘单真值同步、战后状态归零、激活遭遇卡与 [BoardAudit] 日志 ──

    /// <summary>
    /// 棋盘单真值校准与不变式校验（必须在 BuyCard、MoveCard、SellCard、SelectChoice、战斗结算、Transform、快照恢复后执行）：
    ///   1) 清理 HandGrid/StashGrid 中无效或非玩家物品引用，消除重复/跨区双重占位；
    ///   2) 检测并修复“存在于 RunState.Cards 但未落在任何 BoardGrid（幽灵状态）”或“重叠/越界/未解锁占位/Tiny 宽度不一致”卡牌；
    ///   3) 将 HandGrid/StashGrid 的唯一权威槽位写回 RunState.Cards，同步补齐 GameSimEventCardMoved 与 dirtyCardIds 以便下发最新 SimUpdateCard。
    /// </summary>
    public List<IGameSimEvent> ReconcileAndVerifyBoardInvariants(
        string opName,
        ICollection<string>? dirtyCardIds = null)
    {
        var events = new List<IGameSimEvent>();
        ReconcileAndVerifyBoardInvariants(opName, dirtyCardIds, events, preSnapshot: null);
        return events;
    }

    private static void EmitMoveEventIfNotPresent(
        List<IGameSimEvent>? events,
        string instanceId,
        EInventorySection section,
        EContainerSocketId socket)
    {
        if (events == null) return;
        bool exists = events.Any(ev =>
            ev is GameSimEventCardMoved mv &&
            string.Equals(mv.InstanceId, instanceId, StringComparison.Ordinal) &&
            mv.ToInventory == section &&
            mv.ToSocket == socket);
        if (!exists)
            events.Add(new GameSimEventCardMoved(instanceId, ECombatantId.Player, section, socket));
    }

    private static HashSet<string>? CollectNewlyIntroducedCardIds(List<IGameSimEvent>? events)
    {
        if (events == null || events.Count == 0)
            return null;
        HashSet<string>? ids = null;
        for (int i = 0; i < events.Count; i++)
        {
            switch (events[i])
            {
                case GameSimEventCardSpawned sp when !string.IsNullOrEmpty(sp.InstanceId):
                    ids ??= new HashSet<string>(StringComparer.Ordinal);
                    ids.Add(sp.InstanceId);
                    break;
                case GameSimEventCardTransformed tr when tr.TransformedCards is { Count: > 0 }:
                    ids ??= new HashSet<string>(StringComparer.Ordinal);
                    for (int k = 0; k < tr.TransformedCards.Count; k++)
                    {
                        string tid = tr.TransformedCards[k].InstanceId;
                        if (!string.IsNullOrEmpty(tid))
                            ids.Add(tid);
                    }
                    break;
            }
        }
        return ids;
    }

    private void SyncDisplacedCorePlacementsAndEmitDiffs(
        PlayerState corePlayer,
        IReadOnlyDictionary<string, (EInventorySection? Section, EContainerSocketId? Socket)> preSnapshot,
        ICollection<string>? dirtyCardIds,
        List<IGameSimEvent>? events,
        string? skipMoveEventForId = null)
    {
        var newlyIntroducedIds = CollectNewlyIntroducedCardIds(events);
        bool repairedNewlyIntroduced = false;

        void CheckSection(IEnumerable<CardInstance> cards, EInventorySection sec)
        {
            foreach (var core in cards)
            {
                var entry = FindEntryByCoreCard(core);
                if (entry == null || entry.Owner != ECombatantId.Player || entry.Type != ECardType.Item)
                    continue;
                int clampedSlot = Math.Clamp(core.StartSlot, 0, 9);
                core.StartSlot = clampedSlot;
                var socket = (EContainerSocketId)clampedSlot;
                bool entryDesync = entry.Section != sec || entry.Socket != socket;
                if (entryDesync)
                {
                    entry.Section = sec;
                    entry.Socket = socket;
                }

                // B011 / B013：仅当卡牌在操作前快照 preSnapshot 中已存在且槽位/容器确实变化时才算“位移”；
                // 本帧新生成（CardSpawned）或新变形（CardTransformed）的衍生卡原本就不在 preSnapshot 中，严禁为其误发 GameSimEventCardMoved！
                bool existedInPre = preSnapshot.TryGetValue(entry.InstanceId, out var prev);
                bool movedFromPre = existedInPre && (prev.Section != sec || prev.Socket != socket);
                bool isNewlyIntroduced = !existedInPre || (newlyIntroducedIds != null && newlyIntroducedIds.Contains(entry.InstanceId));
                if (entryDesync || movedFromPre)
                {
                    dirtyCardIds?.Add(entry.InstanceId);
                    if (isNewlyIntroduced)
                    {
                        if (entryDesync) repairedNewlyIntroduced = true;
                    }
                    else if (!string.Equals(entry.InstanceId, skipMoveEventForId, StringComparison.Ordinal))
                    {
                        EmitMoveEventIfNotPresent(events, entry.InstanceId, sec, socket);
                    }
                }
            }
        }

        CheckSection(corePlayer.Hand.Cards, EInventorySection.Hand);
        CheckSection(corePlayer.Stash.Cards, EInventorySection.Stash);

        if (repairedNewlyIntroduced && events != null)
        {
            ReconcileSpawnedEventPlacements(events);
            ReconcileTransformedEventPlacements(events);
        }
    }

    private List<IGameSimEvent> ReconcileAndVerifyBoardInvariants(
        string opName,
        ICollection<string>? dirtyCardIds,
        List<IGameSimEvent>? events,
        IReadOnlyDictionary<string, (EInventorySection? Section, EContainerSocketId? Socket)>? preSnapshot = null,
        string? skipMoveEventForId = null)
    {
        _run.HandGrid.UnlockedMask = _run.UnlockedSlots;
        _run.StashGrid.UnlockedMask = 1023;

        var emittedEvents = new List<IGameSimEvent>();
        var baseline = preSnapshot ?? SnapshotPlayerItemPlacements();

        var ownedItems = _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
            .OrderBy(c => c.Section == EInventorySection.Stash ? 1 : 0)
            .ThenBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
            .ThenBy(c => c.InstanceId, StringComparer.Ordinal)
            .ToList();

        var ownedCores = new HashSet<CardInstance>();
        foreach (var item in ownedItems)
        {
            // 若该卡已在 HandGrid/StashGrid 中，严禁调用 EnsureCoreCard 用陈旧的 entry.Socket 反向覆盖网格权威 StartSlot！
            CardInstance core;
            if (item.CoreCard != null &&
                (_run.HandGrid.Cards.Contains(item.CoreCard) || _run.StashGrid.Cards.Contains(item.CoreCard)))
            {
                core = item.CoreCard;
            }
            else
            {
                core = EnsureCoreCard(item);
            }
            SyncEntrySizeFromCore(item, core);
            ownedCores.Add(core);
        }

        // 1. 移除网格中不再属于当前玩家 Item 列表的幽灵引用
        _run.HandGrid.Cards.RemoveAll(c => !ownedCores.Contains(c));
        _run.StashGrid.Cards.RemoveAll(c => !ownedCores.Contains(c));

        // 2. 消除同一卡牌同时出现在 HandGrid 与 StashGrid 的双重占位
        var handSet = new HashSet<CardInstance>(_run.HandGrid.Cards);
        for (int i = _run.StashGrid.Cards.Count - 1; i >= 0; i--)
        {
            var sc = _run.StashGrid.Cards[i];
            if (!handSet.Contains(sc)) continue;
            var entry = FindEntryByCoreCard(sc);
            if (entry?.Section == EInventorySection.Stash)
                _run.HandGrid.Remove(sc);
            else
                _run.StashGrid.Remove(sc);
        }

        // 2b. #2689 折叠空间（hex_p_pocket_fold）局外常驻缩格同步：
        //     在网格不变量检查与重排前实时为盘面最右侧 1 件中型/大型物品挂载光环层 Tiny 压缩 1 格尺寸（严守 Layer 1 禁写 ExtraTags、禁缩原版 Small、不占附魔槽），
        //     并在目标切换或移入背包时自动归还旧卡原尺寸且触发尾部 GameStateSync 强对齐客户端 3D 卡面尺寸与槽位。
        SyncHextechPocketFoldOutOfCombat(dirtyCardIds, flagTailSyncOnTargetSwitch: true);

        // 3. 若任一网格违反不变量（重叠/越界/未解锁/宽度），按当前位置重排修复
        if (!_run.HandGrid.ValidateInvariants(out string handErr))
        {
            LogBoardAudit(opName + ":RepairHand", null, null, null, null, handErr);
            RebuildGridDeterministically(_run.HandGrid, _run.StashGrid, EInventorySection.Hand);
        }
        if (!_run.StashGrid.ValidateInvariants(out string stashErr))
        {
            LogBoardAudit(opName + ":RepairStash", null, null, null, null, stashErr);
            RebuildGridDeterministically(_run.StashGrid, _run.HandGrid, EInventorySection.Stash);
        }

        // 4. 补放“在 RunState.Cards 但不在 HandGrid/StashGrid”的幽灵卡牌（如 Transform 宽度变大）
        foreach (var item in ownedItems)
        {
            var core = item.CoreCard!;
            bool inHand = _run.HandGrid.Cards.Contains(core);
            bool inStash = _run.StashGrid.Cards.Contains(core);
            if (inHand || inStash) continue;

            EInventorySection preferredSec = item.Section ?? EInventorySection.Hand;
            BoardGrid primary = preferredSec == EInventorySection.Stash ? _run.StashGrid : _run.HandGrid;
            BoardGrid fallback = preferredSec == EInventorySection.Stash ? _run.HandGrid : _run.StashGrid;
            int preferredSlot = item.Socket.HasValue ? (int)item.Socket.Value : core.StartSlot;

            bool placed = false;
            if (primary.CountFreeUnlockedSlots() >= core.SlotWidth)
            {
                if (preferredSlot >= 0)
                    placed = primary.TryPlaceWithDisplaceOrSwap(core, preferredSlot);
                if (!placed)
                    placed = primary.TryAddAuto(core);
            }
            if (!placed && fallback.CountFreeUnlockedSlots() >= core.SlotWidth)
            {
                placed = fallback.TryAddAuto(core);
            }

            if (placed)
            {
                dirtyCardIds?.Add(item.InstanceId);
            }
            else
            {
                // 任务 1 防护：手牌与背包均无可用空位且该玩家物品未能落入任何网格时，严禁保留 Socket==null 幽灵物品在 _run.Cards 中
                // （原版客户端 BoardManager.SpawnCards 会把 LeftSocketId==null 的卡摆上上方 Opponent 选项架并显示买价），
                // 直接按权威卖价折算金币并回收清除，触发尾部 GameStateSync 对齐客户端。
                int autoSellGold = _run.ResolveAuthoritativeSellPrice(item, _repo.GameMode.StandardPrices);
                if (autoSellGold > 0)
                    _run.AddPlayerGold(autoSellGold);
                _run.Cards.Remove(item.InstanceId);
                dirtyCardIds?.Remove(item.InstanceId);
                var disposeEv = new GameSimEventCardDisposed(item.InstanceId, ECardDisposalReason.Cleared);
                emittedEvents.Add(disposeEv);
                events?.Add(disposeEv);
                _needsTailStateSyncThisCommand = true;
                LogBoardAudit(opName + ":GhostUnplacedEvicted", item.InstanceId, item.TemplateId.ToString(),
                    $"{item.Section}:{item.Socket}", $"AutoSold(+{autoSellGold}g)", "no free space in hand or stash");
            }
        }

        // 5. 将唯一真值（HandGrid/StashGrid）写回 RunState.Cards，并为全部已有槽位变动卡牌记录 Dirty + GameSimEventCardMoved；
        //    对本帧新生成（CardSpawned）或新变形（CardTransformed）且原本不在 baseline 的新卡严禁误发 CardMoved（改由下方事件坐标校准同步终态）
        var newlyIntroducedIds = CollectNewlyIntroducedCardIds(events);
        bool repairedNewlyIntroduced = false;

        void CommitGrid(BoardGrid grid, EInventorySection sec)
        {
            foreach (var gridCard in grid.Cards)
            {
                var item = FindEntryByCoreCard(gridCard);
                if (item == null) continue;

                var newSocket = (EContainerSocketId)Math.Clamp(gridCard.StartSlot, 0, 9);
                SyncEntrySizeFromCore(item, gridCard);
                bool changed = item.Section != sec || item.Socket != newSocket;
                item.Section = sec;
                item.Socket = newSocket;

                bool existedInBaseline = baseline.TryGetValue(item.InstanceId, out var prev);
                bool changedFromBaseline = existedInBaseline
                                           && (prev.Section != sec || prev.Socket != newSocket);
                bool isNewlyIntroduced = !existedInBaseline || (newlyIntroducedIds != null && newlyIntroducedIds.Contains(item.InstanceId));
                if (changed || changedFromBaseline)
                {
                    dirtyCardIds?.Add(item.InstanceId);
                    if (isNewlyIntroduced)
                    {
                        if (changed) repairedNewlyIntroduced = true;
                    }
                    else if (!string.Equals(item.InstanceId, skipMoveEventForId, StringComparison.Ordinal))
                    {
                        bool alreadyEmitted = events != null && events.Any(ev =>
                            ev is GameSimEventCardMoved mv &&
                            mv.InstanceId == item.InstanceId &&
                            mv.ToInventory == sec &&
                            mv.ToSocket == newSocket);
                        if (!alreadyEmitted)
                        {
                            var mvEvt = new GameSimEventCardMoved(item.InstanceId, ECombatantId.Player, sec, newSocket);
                            emittedEvents.Add(mvEvt);
                            events?.Add(mvEvt);
                        }
                    }
                }
            }
        }

        CommitGrid(_run.HandGrid, EInventorySection.Hand);
        CommitGrid(_run.StashGrid, EInventorySection.Stash);
        if (repairedNewlyIntroduced && events != null)
        {
            ReconcileSpawnedEventPlacements(events);
            ReconcileTransformedEventPlacements(events);
        }
        return emittedEvents;
    }

    private void RebuildGridDeterministically(BoardGrid targetGrid, BoardGrid overflowGrid, EInventorySection targetSection)
    {
        var snapshot = targetGrid.Cards
            .OrderBy(c => c.StartSlot >= 0 ? c.StartSlot : 99)
            .ThenBy(c => c.InstanceId, StringComparer.Ordinal)
            .ToList();
        targetGrid.Cards.Clear();

        foreach (var card in snapshot)
        {
            int desired = card.StartSlot;
            bool placed = false;
            if (targetGrid.CountFreeUnlockedSlots() >= card.SlotWidth)
            {
                if (desired >= 0)
                    placed = targetGrid.TryPlaceWithDisplaceOrSwap(card, desired);
                if (!placed)
                    placed = targetGrid.TryAddAuto(card);
            }
            if (!placed && overflowGrid.CountFreeUnlockedSlots() >= card.SlotWidth)
            {
                if (overflowGrid.TryAddAuto(card))
                {
                    var entry = FindEntryByCoreCard(card);
                    if (entry != null)
                        entry.Section = targetSection == EInventorySection.Hand ? EInventorySection.Stash : EInventorySection.Hand;
                }
            }
        }
    }

    private void ReconcileSpawnedEventPlacements(List<IGameSimEvent> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not GameSimEventCardSpawned sp || string.IsNullOrEmpty(sp.InstanceId))
                continue;
            if (_run.Cards.TryGetValue(sp.InstanceId, out var entry) &&
                entry.Type == ECardType.Item &&
                (entry.Section != sp.Section || entry.Socket != sp.Socket))
            {
                events[i] = new GameSimEventCardSpawned(
                    sp.InstanceId,
                    entry.TemplateId.ToString(),
                    sp.Type,
                    sp.CombatantId,
                    entry.Section,
                    entry.Socket);
            }
        }
    }

    private void ReconcileTransformedEventPlacements(List<IGameSimEvent> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not GameSimEventCardTransformed tr || tr.TransformedCards == null || tr.TransformedCards.Count == 0)
                continue;

            bool needsUpdate = false;
            var updatedList = new List<SimEventCardTransformation>(tr.TransformedCards.Count);
            foreach (var item in tr.TransformedCards)
            {
                if (_run.Cards.TryGetValue(item.InstanceId, out var entry) &&
                    (entry.Section != item.Section || entry.Socket != item.Socket))
                {
                    needsUpdate = true;
                    updatedList.Add(new SimEventCardTransformation(
                        item.InstanceId,
                        item.TemplateId,
                        item.Type,
                        item.CombatantId,
                        entry.Section,
                        entry.Socket));
                }
                else
                {
                    updatedList.Add(item);
                }
            }

            if (needsUpdate)
            {
                events[i] = new GameSimEventCardTransformed(tr.ExecutionContextId, tr.OriginalInstanceId, updatedList);
            }
        }
    }

    private void ClearPostCombatTransientStatusAndSync(List<IGameSimEvent> events, ICollection<string>? dirtyCardIds = null)
    {
        foreach (var entry in _run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player) continue;
            entry.State = ECardState.Alive;
            if (entry.CoreCard == null) continue;

            var core = entry.CoreCard;
            // T4 完整清理：调用 CardInstance.ResetForCombat 一次性清零 CombatAdd / CombatMult / CombatAdditiveMult /
            // CombatZeroMultCount / CombatTags / CombatRemovedTags / EffectiveCombatWidthCap / 定时战斗修饰与全部战中状态
            core.ResetForCombat(_repo);
            core.TransformedFromInstanceId = null;
        }

        // 先清除 Combat 临时状态并重算局外光环，确保固有/光环飞行为 1、纯战斗临时状态为 0，弹药恢复至 EffectiveAmmoMax
        RecalculateAurasAndSyncBoard(events);

        // V14.2 问题 4 通用根治：战斗回放可能由原版卡或任意自定义机制临时修改伤害/护盾/冷却/Custom_* 等属性，
        // 战后服务端虽已清除 CombatAdd/CombatMult，但客户端本地卡牌内存仍残留战中最终值；
        // 因此战后首帧必须将所有核心战斗属性强刷回服务端权威局外基线，杜绝“本战临时增益看似永久”的视觉残留。
        ECardAttributeType[] postCombatResetAttrs =
        [
            ECardAttributeType.DamageAmount,
            ECardAttributeType.ShieldApplyAmount,
            ECardAttributeType.BurnApplyAmount,
            ECardAttributeType.PoisonApplyAmount,
            ECardAttributeType.HealAmount,
            ECardAttributeType.RegenApplyAmount,
            ECardAttributeType.CooldownMax,
            ECardAttributeType.HasteAmount,
            ECardAttributeType.SlowAmount,
            ECardAttributeType.FreezeAmount,
            ECardAttributeType.ChargeAmount,
            ECardAttributeType.CritChance,
            ECardAttributeType.Multicast,
            ECardAttributeType.Lifesteal,
            ECardAttributeType.Counter,
            ECardAttributeType.SellPrice,
            ECardAttributeType.Custom_0,
            ECardAttributeType.Custom_1,
            ECardAttributeType.Custom_2,
            ECardAttributeType.Custom_3,
            ECardAttributeType.Custom_4,
            ECardAttributeType.Custom_5,
            ECardAttributeType.Custom_6,
            ECardAttributeType.Custom_7,
            ECardAttributeType.Custom_8,
        ];

        foreach (var entry in _run.Cards.Values)
        {
            // D3-P1-06：放宽至 ECardType.Item 与 ECardType.Skill，确保技能战中瞬态状态与 Custom_0..8 计数器同样战后归零/还原，
            // 同时保持 Ammo / Flying / Heated / Chilled 仅作用于 Item
            if (entry.Owner != ECombatantId.Player || entry.Type is not (ECardType.Item or ECardType.Skill)) continue;

            var core = entry.CoreCard;
            bool isItem = entry.Type == ECardType.Item;
            if (isItem)
            {
                core?.RefillAmmoToMax();
                int ammoMax = core != null ? Math.Max(0, core.EffectiveAmmoMax) : entry.Attributes.GetValueOrDefault(ECardAttributeType.AmmoMax, 0);
                int outFlying = (core != null && core.GetAttribute("Flying") > 0) ? 1 : 0;
                int outHeated = (core != null && core.GetAttribute("Heated") > 0) ? 1 : 0;
                int outChilled = (core != null && core.GetAttribute("Chilled") > 0) ? 1 : 0;

                entry.Attributes[ECardAttributeType.Freeze] = 0;
                entry.Attributes[ECardAttributeType.Slow] = 0;
                entry.Attributes[ECardAttributeType.Haste] = 0;
                entry.Attributes[ECardAttributeType.Flying] = outFlying;
                if (ammoMax > 0 || entry.Attributes.ContainsKey(ECardAttributeType.Ammo))
                    entry.Attributes[ECardAttributeType.Ammo] = ammoMax;

                // 在战后首帧 NetMessageGameSim.Data.Cards 显式下发这些属性的归零/弹药补满/局外基线还原 SimUpdateCard
                entry.PendingForceSyncAttributes[ECardAttributeType.Freeze] = 0;
                entry.PendingForceSyncAttributes[ECardAttributeType.Slow] = 0;
                entry.PendingForceSyncAttributes[ECardAttributeType.Haste] = 0;
                entry.PendingForceSyncAttributes[ECardAttributeType.Flying] = outFlying;
                entry.PendingForceSyncAttributes[ECardAttributeType.Heated] = outHeated;
                entry.PendingForceSyncAttributes[ECardAttributeType.Chilled] = outChilled;
                if (ammoMax > 0 || entry.Attributes.ContainsKey(ECardAttributeType.Ammo))
                    entry.PendingForceSyncAttributes[ECardAttributeType.Ammo] = ammoMax;
            }
            else
            {
                entry.Attributes[ECardAttributeType.Freeze] = 0;
                entry.Attributes[ECardAttributeType.Slow] = 0;
                entry.Attributes[ECardAttributeType.Haste] = 0;
                entry.PendingForceSyncAttributes[ECardAttributeType.Freeze] = 0;
                entry.PendingForceSyncAttributes[ECardAttributeType.Slow] = 0;
                entry.PendingForceSyncAttributes[ECardAttributeType.Haste] = 0;
            }

            foreach (var attrType in postCombatResetAttrs)
            {
                if (!isItem && attrType == ECardAttributeType.SellPrice) continue;
                if (core != null)
                {
                    string attrName = attrType.ToString();
                    bool existsOnCore = core.HasAnyAttributeKey(attrName);
                    if (!existsOnCore)
                    {
                        if (entry.Attributes.ContainsKey(attrType))
                        {
                            if (CardInstance.IsOutputMagnitudeAttribute(attrName))
                            {
                                // 战后 CoreCard 已无该输出量级属性（如战中临时附魔或光环撤销）：直接移除该键并交由 ToSimCard 下发 Delete，
                                // 绝不强刷 0 值触发官方 CardGemGroupController 渲染假「0」伤害/护盾/治疗宝石。
                                entry.Attributes.Remove(attrType);
                                entry.PendingForceSyncAttributes.Remove(attrType);
                            }
                            else
                            {
                                entry.Attributes[attrType] = 0;
                                entry.PendingForceSyncAttributes[attrType] = 0;
                            }
                        }
                        continue;
                    }

                    int attrCap = (int)core.GetCardAttributeCap(attrName);
                    int restored = attrType == ECardAttributeType.SellPrice
                        ? _run.ResolveAuthoritativeSellPrice(entry, _repo.GameMode.StandardPrices)
                        : SafeMath.ToSafeInt(core.GetAttribute(attrName), -attrCap, attrCap);
                    entry.Attributes[attrType] = restored;
                    entry.PendingForceSyncAttributes[attrType] = restored;
                }
                else if (entry.Attributes.TryGetValue(attrType, out int existingVal))
                {
                    entry.PendingForceSyncAttributes[attrType] = existingVal;
                }
            }
            dirtyCardIds?.Add(entry.InstanceId);
        }
    }

    /// <summary>在战后升级、跨天与战利品触发完成后重填并强制同步玩家物品弹药，保证局外 Ammo 与最新 AmmoMax 一致。</summary>
    private void RefillPostAdvanceAmmoAndSync(ICollection<string>? dirtyCardIds = null)
    {
        foreach (var entry in _run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player || entry.Type != ECardType.Item) continue;

            var core = entry.CoreCard;
            core?.RefillAmmoToMax();
            int ammoMax = core != null
                ? Math.Max(0, core.EffectiveAmmoMax)
                : entry.Attributes.GetValueOrDefault(ECardAttributeType.AmmoMax, 0);

            if (ammoMax > 0)
                entry.Attributes[ECardAttributeType.AmmoMax] = ammoMax;

            if (ammoMax > 0 || entry.Attributes.ContainsKey(ECardAttributeType.Ammo))
            {
                entry.Attributes[ECardAttributeType.Ammo] = ammoMax;
                entry.PendingForceSyncAttributes[ECardAttributeType.Ammo] = ammoMax;
                dirtyCardIds?.Add(entry.InstanceId);
            }
        }
    }

    private bool ActivateEncounterCard(
        string? encId,
        RunState.CardEntry? selectedCard,
        List<IGameSimEvent> events,
        bool emitPurchaseIfSelected)
    {
        if (string.IsNullOrEmpty(encId))
        {
            if (!string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId) &&
                _run.Cards.Remove(_run.ActiveEncounterCardInstanceId, out var oldActive))
            {
                events.Add(new GameSimEventCardDisposed(oldActive.InstanceId, ECardDisposalReason.Cleared));
            }
            _run.ActiveEncounterCardInstanceId = null;
            return false;
        }

        if (selectedCard != null)
        {
            if (!string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId) &&
                !string.Equals(_run.ActiveEncounterCardInstanceId, selectedCard.InstanceId, StringComparison.Ordinal) &&
                _run.Cards.Remove(_run.ActiveEncounterCardInstanceId, out var oldActive))
            {
                events.Add(new GameSimEventCardDisposed(oldActive.InstanceId, ECardDisposalReason.Cleared));
            }

            _run.SelectionSet.Remove(selectedCard.InstanceId);
            selectedCard.Owner = null;
            selectedCard.Section = null;
            selectedCard.Socket = selectedCard.Type == ECardType.PvpEncounter ? null : EContainerSocketId.Socket_5;
            selectedCard.State = ECardState.Alive;
            _run.Cards[selectedCard.InstanceId] = selectedCard;
            _run.ActiveEncounterCardInstanceId = selectedCard.InstanceId;

            if (emitPurchaseIfSelected)
            {
                events.Add(new GameSimEventCardPurchased(
                    selectedCard.InstanceId,
                    0u,
                    selectedCard.Socket,
                    null,
                    null));
            }
            return false;
        }

        // P0-14：兼容原版 GUID 与自定义非 GUID Mod 遭遇 ID 的顶栏复用判定
        if (!string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId) &&
            _run.Cards.TryGetValue(_run.ActiveEncounterCardInstanceId, out var currentActive) &&
            string.Equals(RunState.ResolveCoreTemplateId(currentActive), encId, StringComparison.OrdinalIgnoreCase))
        {
            currentActive.Owner = null;
            currentActive.Section = null;
            currentActive.Socket = currentActive.Type == ECardType.PvpEncounter ? null : EContainerSocketId.Socket_5;
            currentActive.State = ECardState.Alive;
            return false;
        }

        if (!string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId) &&
            _run.Cards.Remove(_run.ActiveEncounterCardInstanceId, out var prevActive))
        {
            events.Add(new GameSimEventCardDisposed(prevActive.InstanceId, ECardDisposalReason.Cleared));
        }

        var poolTpl = _pool.Get(encId);
        var coreTpl = _repo.GetCard(encId);
        ECardType cardType = ShopEngine.ParseCardType(poolTpl?.Type ?? coreTpl?.Type ?? "EventEncounter");
        string prefix = cardType switch
        {
            ECardType.PedestalEncounter => "ped",
            ECardType.CombatEncounter => "cbt",
            ECardType.PvpEncounter => "pvp",
            _ => "enc",
        };

        RunState.CardEntry newActive;
        if (poolTpl != null)
        {
            newActive = _shop.CreateEncounterCandidate(poolTpl, cardType, prefix);
        }
        else
        {
            Guid wireGuid = ResolveSafeWireGuid(encId, cardType);
            bool isCustomNonGuid = !string.Equals(encId, wireGuid.ToString(), StringComparison.OrdinalIgnoreCase);
            newActive = new RunState.CardEntry
            {
                InstanceId = _shop.NewId(prefix),
                TemplateId = wireGuid,
                CustomCardId = isCustomNonGuid ? encId : null,
                Type = cardType,
                Size = ShopEngine.ParseSize(coreTpl?.Size ?? "Medium"),
                Tier = ShopEngine.ParseTier(coreTpl?.StartingTier ?? "Bronze"),
            };
            if (isCustomNonGuid)
                _run.VisualBindingsRevision++;
            RunState.PopulateMetaFromTemplate(newActive, null, coreTpl);
        }

        newActive.Owner = null;
        newActive.Section = null;
        newActive.Socket = cardType == ECardType.PvpEncounter ? null : EContainerSocketId.Socket_5;
        newActive.State = ECardState.Alive;
        _run.Cards[newActive.InstanceId] = newActive;
        _run.ActiveEncounterCardInstanceId = newActive.InstanceId;
        // P0-14：彻底废除同包伪造 GameSimEventCardDealt + GameSimEventCardPurchased 双事件！
        // 客户端经 StateTransitioned -> BoardManager.OnEncounterPlaced 原生渲染顶栏，并在命令出口按需附带尾部 GameStateSync 精确对齐实例 ID（中央货架 0 幽灵卡）。
        _synthesizedEncounterCardThisCommand = true;
        return true;
    }

    private RunState.CardEntry? DetachActiveEncounterCardForShelfOp()
    {
        if (string.IsNullOrEmpty(_run.ActiveEncounterCardInstanceId)) return null;
        if (_run.Cards.Remove(_run.ActiveEncounterCardInstanceId, out var active))
        {
            _run.SelectionSet.Remove(active.InstanceId);
            return active;
        }
        return null;
    }

    private void RestoreActiveEncounterCardAfterShelfOp(RunState.CardEntry? activeCard)
    {
        if (activeCard == null) return;
        activeCard.Owner = null;
        activeCard.Section = null;
        // PvpEncounter 必须保持 Socket=null，使客户端 DataExtensions.Update 清零旧货架 LeftSocketId，
        // 让 BoardManager.OnCardPurchased 走默认 21 号对手头像槽（2097152）而非落到 Socket_5。
        activeCard.Socket = activeCard.Type == ECardType.PvpEncounter ? null : EContainerSocketId.Socket_5;
        activeCard.State = ECardState.Alive;
        _run.Cards[activeCard.InstanceId] = activeCard;
        _run.ActiveEncounterCardInstanceId = activeCard.InstanceId;
    }

    private List<IGameSimEvent> ClearShelfPreservingActiveEncounter(bool preserveActiveEncounter)
    {
        var active = preserveActiveEncounter ? DetachActiveEncounterCardForShelfOp() : null;
        var evs = _shop.ClearShelf();
        if (preserveActiveEncounter)
        {
            RestoreActiveEncounterCardAfterShelfOp(active);
        }
        else
        {
            _run.ActiveEncounterCardInstanceId = null;
            _run.ParentEncounterTemplateId = null;
            ClearInactiveRerollRulesForExit();
        }
        return evs;
    }

    /// <summary>
    /// 彻底离开当前遭遇/战利品/海克斯上下文时清理失效重随规则与计数，
    /// 防止随后拆包拍下的 PreSplitGameSim 携带已销毁遭遇的脏 RerollRules / RerollsRemaining 污染客户端状态机。
    /// </summary>
    private void ClearInactiveRerollRulesForExit()
    {
        _run.BaseRerollCost = null;
        _run.FreeFirstShopRerollPending = false;
        _run.RerollCost = 0;
        _run.RerollsRemaining = 0;
        if (_run.SelectionRules.RerollRules != null)
        {
            _run.SelectionRules = RunState.CloneRules(_run.SelectionRules) with { RerollRules = null };
        }
    }

    private List<IGameSimEvent> DealEncounterShelfPreservingActiveEncounter(
        string encId,
        bool isReroll,
        PlayerState? playerState,
        IReadOnlyDictionary<string, CardTier>? ownedMaxTiers,
        int? spawnCountOverride = null)
    {
        var active = DetachActiveEncounterCardForShelfOp();
        bool skipSyntheticDiscounts = HasOfficialDealBuyPriceAbility(encId);
        var evs = _shop.DealEncounterShelf(
            encId,
            isReroll,
            playerState,
            ownedMaxTiers,
            _shop.ActiveRules,
            _shop.ArchetypeIndex,
            applySyntheticDiscounts: !skipSyntheticDiscounts,
            spawnCountOverride: spawnCountOverride);
        RestoreActiveEncounterCardAfterShelfOp(active);
        return evs;
    }

    private bool TryCycleMonsterLootPagePreservingActiveEncounter(out List<IGameSimEvent> events)
    {
        var active = DetachActiveEncounterCardForShelfOp();
        try
        {
            return _shop.TryCycleMonsterLootPage(out events);
        }
        finally
        {
            RestoreActiveEncounterCardAfterShelfOp(active);
        }
    }

    private bool TryDealCurrentMonsterLootPagePreservingActiveEncounter(out List<IGameSimEvent> events)
    {
        var active = DetachActiveEncounterCardForShelfOp();
        try
        {
            return _shop.TryDealCurrentMonsterLootPage(out events);
        }
        finally
        {
            RestoreActiveEncounterCardAfterShelfOp(active);
        }
    }

    private List<IGameSimEvent> DealHourEncountersAndClearActive(int? spawnCountOverride = null)
        => DealHourEncountersAndClearActiveCore(spawnCountOverride, omitStateTransition: false);

    private List<IGameSimEvent> DealHourEncountersAndClearActiveCore(int? spawnCountOverride, bool omitStateTransition)
    {
        _run.ActiveEncounterCardInstanceId = null;
        _run.ParentEncounterTemplateId = null;
        bool advanceRerollStream = false;
        if (!omitStateTransition &&
            _run.PendingRerollNextChoiceEncounters &&
            _run.Hour != (uint)_mode.HoursInADay)
        {
            _run.PendingRerollNextChoiceEncounters = false;
            advanceRerollStream = true;
        }
        var events = _shop.DealHourEncounters(
            BuildCorePlayerFromRun(),
            _run.VisitedDayEncounterIds,
            _shop.ActiveRules,
            _shop.ArchetypeIndex,
            spawnCountOverride: spawnCountOverride,
            omitStateTransition: omitStateTransition,
            advanceRerollStream: advanceRerollStream);
        if (_run.State == ERunState.Choice && _run.Hour == (uint)_mode.HoursInADay)
        {
            EnsurePendingHour6PvpOpponentLocked(events);
        }
        else if (_run.State == ERunState.Choice)
        {
            _run.PendingPvpGhost = null;
            _run.CurrentPvpOpponent = null;
        }
        return events;
    }

    private string ResolvePortraitAnchorEncounterId(string encId)
    {
        if (string.IsNullOrWhiteSpace(encId)) return encId;
        var tpl = _pool.Get(encId);
        var core = _repo.GetCard(encId);
        var cardType = ShopEngine.ParseCardType(tpl?.Type ?? core?.Type ?? "EventEncounter");
        if (cardType == ECardType.EncounterStep && !string.IsNullOrWhiteSpace(_run.ParentEncounterTemplateId))
            return _run.ParentEncounterTemplateId!;
        return encId;
    }

    private string? ResolveClientTransitionEncounterId(string? serverEncounterId)
    {
        if (string.IsNullOrWhiteSpace(serverEncounterId) || string.IsNullOrWhiteSpace(_run.ParentEncounterTemplateId))
            return serverEncounterId;
        var tpl = _pool.Get(serverEncounterId);
        var core = _repo.GetCard(serverEncounterId);
        var cardType = ShopEngine.ParseCardType(tpl?.Type ?? core?.Type ?? "EventEncounter");
        return cardType == ECardType.EncounterStep ? _run.ParentEncounterTemplateId : serverEncounterId;
    }

    private void NormalizeChildStepTransitionEvents(List<IGameSimEvent> events, string? serverEncounterId)
    {
        string? effectiveClientId = ResolveClientTransitionEncounterId(serverEncounterId);
        if (string.IsNullOrWhiteSpace(effectiveClientId) ||
            string.Equals(effectiveClientId, serverEncounterId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is GameSimEventStateTransitioned st &&
                st.ToState == ERunState.Encounter)
            {
                events[i] = new GameSimEventStateTransitioned(st.ToState, effectiveClientId);
            }
        }
    }

    private void EnsureActiveParentPortraitCardAnchored(List<IGameSimEvent> events)
    {
        string? candidateId = !string.IsNullOrWhiteSpace(_run.ParentEncounterTemplateId)
            ? _run.ParentEncounterTemplateId
            : _run.CurrentEncounterId;
        if (string.IsNullOrWhiteSpace(candidateId)) return;

        string anchorId = ResolvePortraitAnchorEncounterId(candidateId);
        if (!string.IsNullOrWhiteSpace(_run.ActiveEncounterCardInstanceId) &&
            _run.Cards.TryGetValue(_run.ActiveEncounterCardInstanceId, out var active) &&
            active.Type is ECardType.EventEncounter or ECardType.PedestalEncounter &&
            string.Equals(RunState.ResolveCoreTemplateId(active), anchorId, StringComparison.OrdinalIgnoreCase))
        {
            active.Owner = null;
            active.Section = null;
            active.Socket = EContainerSocketId.Socket_5;
            active.State = ECardState.Alive;
            return;
        }

        ActivateEncounterCard(anchorId, selectedCard: null, events, emitPurchaseIfSelected: false);
    }

    private void EnsureRunExclusionSetInitialized()
    {
        if (_run.ExclusionSetInitialized) return;
        if (_repo.GameMode?.ExclusionSet != null)
        {
            foreach (string id in _repo.GameMode.ExclusionSet)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    _run.ExclusionSet.Add(id);
            }
        }
        _run.ExclusionSetInitialized = true;
    }

    private void ApplyExclusionSetActionsFromExecutedStep(RunState.CardEntry stepEntry, PlayerState preStepPlayer)
    {
        var coreTpl = stepEntry.CoreCard?.Template ?? _repo.GetCard(RunState.ResolveCoreTemplateId(stepEntry));
        if (coreTpl?.Abilities == null || coreTpl.Abilities.Count == 0) return;

        var preStepCtx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, preStepPlayer, preStepPlayer, _rng)
        {
            CurrentDay = (int)_run.Day,
            CurrentHour = (int)_run.Hour,
            CurrentEncounterId = _run.CurrentEncounterId,
            PlayMode = _run.PlayMode.ToString(),
            SelfCard = stepEntry.CoreCard,
            TriggerSourceCard = stepEntry.CoreCard,
        };

        foreach (var ability in coreTpl.Abilities.Values)
        {
            if (ability.Trigger == null ||
                !string.Equals(ability.Trigger.Type, "TTriggerOnCardSelected", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!ValueAndConditionEvaluator.EvaluatePrerequisites(ability.Prerequisites, preStepCtx))
                continue;

            ApplyExclusionSetRuleNode(ability.Action);
        }
    }

    private void ApplyExclusionSetRuleNode(RuleNode? node)
    {
        if (node == null) return;
        switch (node.Type)
        {
            case "TActionAnd":
                if (node.Actions != null)
                {
                    foreach (var sub in node.Actions)
                        ApplyExclusionSetRuleNode(sub);
                }
                break;

            case "TActionGameAddToExclusionSet":
                EnsureRunExclusionSetInitialized();
                if (node.Ids != null)
                {
                    foreach (string id in node.Ids)
                    {
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        if (_run.CustomRules?.AllowMultiplePartnerPortals == true &&
                            string.Equals(id, OfficialStartingEventCatalog.PartnerPortalCardId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        _run.ExclusionSet.Add(id);
                    }
                }
                break;

            case "TActionGameRemoveFromExclusionSet":
                EnsureRunExclusionSetInitialized();
                if (node.Ids != null)
                {
                    foreach (string id in node.Ids)
                    {
                        if (!string.IsNullOrWhiteSpace(id))
                            _run.ExclusionSet.Remove(id);
                    }
                }
                break;
        }
    }

    private static bool HasFlagAttributeOrTag(
        RunState.CardEntry card,
        BazaarCore.Models.CardTemplate? coreTpl,
        CardPool.CardTemplate? poolTpl,
        string flagName)
    {
        if (card.CoreCard != null)
        {
            if (card.CoreCard.HasTag(flagName) || card.CoreCard.HasHiddenTag(flagName))
                return true;
            if (card.CoreCard.GetAttribute(flagName) > 0 ||
                (card.CoreCard.BaseAttributes.TryGetValue(flagName, out double bVal) && bVal > 0) ||
                (card.CoreCard.PermanentAdd.TryGetValue(flagName, out double pVal) && pVal > 0) ||
                (card.CoreCard.HourAdd.TryGetValue(flagName, out double hVal) && hVal > 0) ||
                (card.CoreCard.DayAdd.TryGetValue(flagName, out double dVal) && dVal > 0) ||
                (card.CoreCard.AuraAdd.TryGetValue(flagName, out double aVal) && aVal > 0))
            {
                return true;
            }
        }
        if (coreTpl != null &&
            ((coreTpl.Tags != null && coreTpl.Tags.Any(t => t.Equals(flagName, StringComparison.OrdinalIgnoreCase))) ||
             (coreTpl.HiddenTags != null && coreTpl.HiddenTags.Any(t => t.Equals(flagName, StringComparison.OrdinalIgnoreCase))) ||
             (coreTpl.Attributes != null && coreTpl.Attributes.TryGetValue(flagName, out double tplVal) && tplVal > 0)))
        {
            return true;
        }
        if (poolTpl != null &&
            ((poolTpl.Tags != null && poolTpl.Tags.Any(t => t.Equals(flagName, StringComparison.OrdinalIgnoreCase))) ||
             (poolTpl.HiddenTags != null && poolTpl.HiddenTags.Any(t => t.Equals(flagName, StringComparison.OrdinalIgnoreCase)))))
        {
            return true;
        }
        return false;
    }

    private bool IsCardUnsellable(RunState.CardEntry card)
    {
        string tplId = RunState.ResolveCoreTemplateId(card);
        if (string.Equals(tplId, HistoricalChaosService.VersionAnchorTemplateId, StringComparison.OrdinalIgnoreCase))
            return true;
        return HasFlagAttributeOrTag(card, _repo.GetCard(tplId), _pool.Get(tplId), "Unsellable");
    }

    /// <summary>V4「版本乱战（version_chaos）」开局 Day 1 自动赠送「版本定格锚」（若 Mod 未加载则优雅降级仅保留最右自动保护）。</summary>
    private void GrantVersionChaosStartingAnchorIfEnabled(List<IGameSimEvent> events)
    {
        if (!_run.CustomRules.HasMutator(MutatorCatalog.VersionChaos))
            return;

        var anchorTpl = _repo.GetCard(HistoricalChaosService.VersionAnchorTemplateId);
        if (anchorTpl != null)
        {
            var clampedTier = SpawnQueryEngine.ClampToSupportedTier(anchorTpl, CardTier.Legendary);
            string anchorId = _shop.NewId("itm");
            var anchorCore = new CardInstance(anchorTpl, clampedTier, enchantment: null, instanceId: anchorId);
            var spawned = RegisterSpawnedCoreCard(anchorCore, EInventorySection.Hand, -1, emitSpawnEvent: true, events);
            if (spawned != null)
            {
                spawned.CustomCardId = HistoricalChaosService.VersionAnchorTemplateId;
                _run.VisualBindingsRevision++;
            }
        }

        // Day 1 首日洗牌（若历史图鉴已加载）
        ApplyDailyVersionChaosOnDayAdvance(day: 1, events: events);
    }

    /// <summary>V4「版本乱战（version_chaos）」每日历史版本大洗牌与全盘重绑。</summary>
    private void ApplyDailyVersionChaosOnDayAdvance(int day, List<IGameSimEvent>? events = null)
    {
        if (!_run.CustomRules.HasMutator(MutatorCatalog.VersionChaos))
            return;
        var catalog = _modHost?.HistoricalCatalog;
        if (catalog == null || !catalog.IsLoaded)
            return;

        var nextOverrides = HistoricalChaosService.BuildDailyVersionChaosOverrides(
            _run,
            catalog,
            day,
            out bool isGoldenNostalgiaDay,
            out string summaryZh);

        _run.CustomRules.HistoricalCardOverrides = nextOverrides.Count > 0 ? nextOverrides : null;
        _run.IsGoldenNostalgiaDay = isGoldenNostalgiaDay;
        _run.DailyVersionChaosSummaryZh = summaryZh;
        ApplyCurrentHistoricalOverridesInPlace(targetEvents: events);
    }

    /// <summary>V4 奇境一 H4 试用故障模块映射为本场终局战 CombatModifiers。</summary>
    private static CombatModifiers ApplyTrialFaultModuleToCombatModifiers(CombatModifiers baseMods, string trialModuleId)
    {
        string clean = trialModuleId.Trim().ToLowerInvariant();
        var rule = new EncounterCombatRules();
        bool applyCircular = false;
        int circularCharge = 0;
        int lagBurst = 0;
        double lagBoost = 0;
        int lagPeriodic = 0;
        int halfChargedInterval = 0;

        if (clean.Contains("ouroboros"))
        {
            applyCircular = true;
            circularCharge = 400;
        }
        else if (clean.Contains("lag"))
        {
            lagBurst = 1000;
            lagBoost = 45.0;
            lagPeriodic = 8000;
        }
        else if (clean.Contains("ghost") || clean.Contains("echo"))
        {
            halfChargedInterval = 3000;
        }
        else
        {
            return baseMods;
        }

        var merged = baseMods.WithEncounterCombatRules(new EncounterCombatRules
        {
            CircularBoardTrial = applyCircular,
            OpeningLagBurstMs = lagBurst,
            OpeningLagPlayerBoostPct = lagBoost,
            HalfChargedMulticastIntervalMs = halfChargedInterval,
        });

        if (circularCharge <= 0 && lagPeriodic <= 0)
            return merged;

        return new CombatModifiers
        {
            CooldownReductionPct = merged.CooldownReductionPct,
            CooldownReductionP1Pct = merged.CooldownReductionP1Pct,
            MinCooldownFloorMs = merged.MinCooldownFloorMs,
            MinCooldownFloorP1Ms = merged.MinCooldownFloorP1Ms,
            MinCooldownFloorP2Ms = merged.MinCooldownFloorP2Ms,
            DamageAndDotMultiplier = merged.DamageAndDotMultiplier,
            DamageAndDotMultiplierP1 = merged.DamageAndDotMultiplierP1,
            DamageAndDotMultiplierP2 = merged.DamageAndDotMultiplierP2,
            HealthMultiplierP1 = merged.HealthMultiplierP1,
            HealthMultiplierP2 = merged.HealthMultiplierP2,
            EnemyHealthCap = merged.EnemyHealthCap,
            OffenseMultiplierP2 = merged.OffenseMultiplierP2,
            CooldownReductionP2Pct = merged.CooldownReductionP2Pct,
            BonusMulticastAll = merged.BonusMulticastAll,
            BonusMulticastP1 = merged.BonusMulticastP1,
            BonusMulticastP2 = merged.BonusMulticastP2,
            MaxBonusMulticastCap = merged.MaxBonusMulticastCap,
            BonusCritChance = merged.BonusCritChance,
            BonusCritChanceP1 = merged.BonusCritChanceP1,
            BonusCritChanceP2 = merged.BonusCritChanceP2,
            CritPercentMultiplierOverride = merged.CritPercentMultiplierOverride,
            CritPercentMultiplierOverrideP1 = merged.CritPercentMultiplierOverrideP1,
            CritPercentMultiplierOverrideP2 = merged.CritPercentMultiplierOverrideP2,
            ShieldAndRegenMultiplier = merged.ShieldAndRegenMultiplier,
            ShieldAndRegenMultiplierP1 = merged.ShieldAndRegenMultiplierP1,
            ShieldAndRegenMultiplierP2 = merged.ShieldAndRegenMultiplierP2,
            SandstormStartOffsetMs = merged.SandstormStartOffsetMs,
            SandstormEnabled = merged.SandstormEnabled,
            PeriodicFreezeIntervalMs = merged.PeriodicFreezeIntervalMs,
            PeriodicFreezeDurationMs = merged.PeriodicFreezeDurationMs,
            TimelineSampleIntervalMs = merged.TimelineSampleIntervalMs,
            MaxDurationMsOverride = merged.MaxDurationMsOverride,
            PeriodicEffects = merged.PeriodicEffects,
            P1HextechIds = merged.P1HextechIds,
            P2HextechIds = merged.P2HextechIds,
            P1StashCards = merged.P1StashCards,
            P1CircularBoard = merged.P1CircularBoard || applyCircular,
            P2CircularBoard = merged.P2CircularBoard,
            P1CircularAdjacentChargeMs = Math.Max(merged.P1CircularAdjacentChargeMs, circularCharge),
            P2CircularAdjacentChargeMs = merged.P2CircularAdjacentChargeMs,
            P1OpeningLagBurstMs = Math.Max(merged.P1OpeningLagBurstMs, lagBurst),
            P1OpeningLagBoostPct = Math.Max(merged.P1OpeningLagBoostPct, lagBoost),
            P1PeriodicLagBurstIntervalMs = Math.Max(merged.P1PeriodicLagBurstIntervalMs, lagPeriodic),
            P2OpeningLagBurstMs = merged.P2OpeningLagBurstMs,
            P2OpeningLagBoostPct = merged.P2OpeningLagBoostPct,
            P2PeriodicLagBurstIntervalMs = merged.P2PeriodicLagBurstIntervalMs,
            P1HalfChargedMulticastIntervalMs = Math.Max(merged.P1HalfChargedMulticastIntervalMs, halfChargedInterval),
            P2HalfChargedMulticastIntervalMs = merged.P2HalfChargedMulticastIntervalMs,
            BossSwapPlayerIntervalMs = merged.BossSwapPlayerIntervalMs,
            BossSwapChargeMs = merged.BossSwapChargeMs,
        };
    }

    private bool HasCardAutoSellOnExitFlag(RunState.CardEntry card)
    {
        string tplId = RunState.ResolveCoreTemplateId(card);
        return HasFlagAttributeOrTag(card, _repo.GetCard(tplId), _pool.Get(tplId), "WillAutoSellOnExit");
    }

    private void ApplyWillAutoSellOnExitIfNeeded(List<IGameSimEvent> events)
    {
        bool ruleAutoSell = _run.SelectionRules.WillAutoSellOnExit;

        var candidates = new List<RunState.CardEntry>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // 1. 若当前 SelectionRules.WillAutoSellOnExit == true，结算留在货架未拿取（Owner == null）的 Item/Skill
        //    （严禁误卖已拿入 Hand/Stash/Skills 的普通卡）
        if (ruleAutoSell)
        {
            foreach (string selId in _run.SelectionSet.ToList())
            {
                if (string.Equals(selId, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
                    continue;
                if (!_run.Cards.TryGetValue(selId, out var entry)) continue;
                if (entry.Owner != null) continue;
                if (entry.Type is not (ECardType.Item or ECardType.Skill)) continue;
                if (IsCardUnsellable(entry)) continue;
                if (seenIds.Add(entry.InstanceId))
                    candidates.Add(entry);
            }
        }

        // 2. 对明确携带 WillAutoSellOnExit 标记/属性的已持有或货架转移卡，离开 Encounter/Loot 时自动出售兑现
        foreach (var entry in _run.Cards.Values.ToList())
        {
            if (string.Equals(entry.InstanceId, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
                continue;
            if (entry.Type is not (ECardType.Item or ECardType.Skill)) continue;
            if (!HasCardAutoSellOnExitFlag(entry)) continue;
            if (IsCardUnsellable(entry)) continue;
            if (seenIds.Add(entry.InstanceId))
                candidates.Add(entry);
        }

        if (candidates.Count == 0) return;

        int autoSoldGold = 0;
        bool removedOwned = false;
        var selCards = CollectSelectionCoreCards();
        foreach (var entry in candidates)
        {
            var coreCard = EnsureCoreCard(entry);
            // P0-22：统一调用单一权威卖价函数（含 Value 与 DoubleEconomy），先到账金币再触发卖卡钩子
            int sell = _run.ResolveAuthoritativeSellPrice(entry, _repo.GameMode.StandardPrices);
            if (sell > 0)
            {
                _run.AddPlayerGold(sell);
                autoSoldGold += sell;
            }

            // P1-14 修复：自动卖出离场前正式派发 TTriggerOnCardSold（让卖卡产衍生/加属性/减价等触发器生效）
            var p1AutoSell = BuildCorePlayerFromRun();
            var soldBatch = OutOfCombatController.OnCardSoldOrConsumed(
                p1AutoSell,
                coreCard,
                _repo,
                _rng,
                removeAfterTrigger: entry.Owner == ECombatantId.Player,
                currentEncounterId: _run.CurrentEncounterId,
                activeEncounterCard: _run.CurrentEncounterCoreCard,
                selectionCards: selCards.Count > 0 ? selCards : null);

            if (entry.Owner == ECombatantId.Player)
            {
                RemoveOwnedEntryFromRun(entry);
                removedOwned = true;
            }
            else
            {
                _run.SelectionSet.Remove(entry.InstanceId);
                _run.Cards.Remove(entry.InstanceId);
            }

            ApplyOutOfCombatBatch(
                p1AutoSell,
                soldBatch,
                events,
                excludeRemovedInstanceId: entry.InstanceId,
                syncBoardDiffs: false,
                xpType: EExperienceType.Item);

            events.Add(new GameSimEventCardSold(entry.InstanceId, (uint)Math.Max(0, sell)));
            events.Add(new GameSimEventCardDisposed(entry.InstanceId, ECardDisposalReason.Sold));
        }

        if (autoSoldGold > 0)
        {
            LogBoardAudit("WillAutoSellOnExit", _run.CurrentEncounterId, _run.CurrentEncounterId, "Shelf", $"AutoSold(+{autoSoldGold}g)");
        }
        RecalculateAurasAndSyncBoard(events);
        if (removedOwned)
        {
            ReconcileAndVerifyBoardInvariants("WillAutoSellOnExit", null, events);
        }
    }

    private LockedPvpBoard BuildLockedPvpBoardSnapshot()
    {
        string displayName = string.IsNullOrWhiteSpace(_run.Username) ? _run.AccountId : _run.Username;
        string heroName = (_run.Hero == EHero.Common ? EHero.Vanessa : _run.Hero).ToString();
        return new LockedPvpBoard(
            AccountId: _run.AccountId,
            Username: displayName,
            Hero: heroName,
            Day: _run.Day,
            HealthMax: Math.Max(100, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth)),
            Prestige: Math.Max(1, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 20)),
            Level: Math.Max(1, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1)),
            Victories: _run.Victories,
            Gold: Math.Max(0, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0)),
            Income: Math.Max(0, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, _run.CustomRules?.StartingIncome ?? GameDefaults.StartingIncome)),
            RunSnapshotJson: RunSnapshotSerializer.Serialize(_run, extraMutators: GetEffectiveCustomMutators()),
            ActiveHextechIds: _run.ActiveHextechIds.Count > 0 ? _run.ActiveHextechIds.ToArray() : null);
    }

    /// <summary>
    /// 从锁定盘面快照提取玩家激活的海克斯 ID 列表：优先读取持久化字段 <see cref="LockedPvpBoard.ActiveHextechIds"/>，
    /// 若为旧版锁板（null）则自动回退扫描已重建盘面中的虚拟海克斯技能与 RunSnapshotJson，确保 100% 向后兼容。
    /// </summary>
    private IReadOnlyList<string> ResolveHextechIdsFromLockedBoard(LockedPvpBoard board, PlayerState? builtPlayerState)
    {
        if (board.ActiveHextechIds is { Count: > 0 })
            return board.ActiveHextechIds;

        var fromSkills = HextechAugmentCatalog.ExtractActiveIdsFromSkills(builtPlayerState?.Skills);
        if (fromSkills.Count > 0)
            return fromSkills;

        if (!string.IsNullOrWhiteSpace(board.RunSnapshotJson))
        {
            try
            {
                if (RunSnapshotSerializer.TryDeserialize(board.RunSnapshotJson, _repo, out var restoredRun, out _, extraMutators: GetEffectiveCustomMutators())
                    && restoredRun is { ActiveHextechIds.Count: > 0 })
                {
                    return restoredRun.ActiveHextechIds.ToArray();
                }
            }
            catch { }
        }
        return Array.Empty<string>();
    }

    private PlayerState BuildPlayerStateFromLockedBoard(
        LockedPvpBoard board,
        string simPlayerId,
        string cardIdPrefix,
        out List<RunState.CardEntry> boardEntries,
        out Dictionary<string, CardInstance> coreMap)
    {
        try
        {
            if (RunSnapshotSerializer.TryDeserialize(board.RunSnapshotJson, _repo, out var restoredRun, out _, extraMutators: GetEffectiveCustomMutators()) &&
                restoredRun != null)
            {
                return BuildSymmetricPlayerStateFromRun(
                    restoredRun,
                    simPlayerId,
                    board.Username,
                    cardIdPrefix,
                    out boardEntries,
                    out coreMap);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RunEngine] 反序列化锁定盘面失败，降级为空白保底盘面: {ex.Message}");
        }

        boardEntries = new List<RunState.CardEntry>();
        coreMap = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        int lockedFallbackIncome = Math.Max(0, board.Income);
        var fallback = PlayerStateFactory.CreateFromGhost(
            playerId: simPlayerId,
            displayName: board.Username,
            hero: string.IsNullOrWhiteSpace(board.Hero) ? "Vanessa" : board.Hero,
            initialHealthMax: Math.Max(100, board.HealthMax),
            initialPrestige: Math.Max(1, board.Prestige),
            initialGold: Math.Max(0, board.Gold),
            initialIncome: lockedFallbackIncome,
            unlockedHandSlots: 10,
            level: Math.Max(1, board.Level),
            wins: (int)board.Victories,
            customRules: _run.CustomRules);
        fallback.Hand.UnlockedMask = 1023;
        var fbItem = _repo.AlwaysSpawnableItems.FirstOrDefault() ?? _repo.CardsById.Values.FirstOrDefault(c => c.Type == "Item");
        if (fbItem != null)
        {
            var fbCard = new CardInstance(fbItem, CardTier.Bronze, null, cardIdPrefix + "pvp_locked_fb_0");
            fallback.Hand.TryAddAuto(fbCard);
            coreMap[fbCard.InstanceId] = fbCard;
        }
        return fallback;
    }

    private PlayerState BuildOpponentPlayerStateFromLockedBoard(LockedPvpBoard board)
        => BuildPlayerStateFromLockedBoard(board, "opponent", "opp_", out _, out _);

    /// <summary>
    /// 无尽模式 Day 11+ PvE 野怪全员相对缩放：
    /// 1) 将野怪装备品阶抬升至当层最低品阶（防 Day 20+ 回归的 Day 1~9 经典怪装备停留在青铜/白银）；
    /// 2) 对原生低等级（Lv &lt; 10）经典野怪的面板血量进行基础对齐抬升至 Day 10 基线，再叠加 CombatModifiers 的无尽倍率缩放。
    /// </summary>
    private void ApplyEndlessPveMonsterReinforcements(PlayerState p2Core, int day)
    {
        var scaling = EndlessTowerScaler.Compute(day, _run.CustomRules.EndlessMaxDay);
        bool changed = false;

        int nativeLevel = Math.Max(1, p2Core.Level);
        int day10BaselineHp = 2000 + Math.Min(10, nativeLevel) * 120;
        if (nativeLevel < 10 && p2Core.HealthMax < day10BaselineHp)
        {
            p2Core.Attributes["HealthMax"] = day10BaselineHp;
            p2Core.Attributes["Health"] = day10BaselineHp;
            changed = true;
        }
        if (p2Core.Level < day)
        {
            p2Core.Level = day;
            changed = true;
        }

        for (int i = 0; i < p2Core.Hand.Cards.Count; i++)
        {
            var card = p2Core.Hand.Cards[i];
            if (!string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                continue;
            var targetTier = card.Tier < scaling.MinimumGhostItemTier
                ? scaling.MinimumGhostItemTier
                : card.Tier;
            targetTier = SpawnQueryEngine.ClampToSupportedTier(card.Template, targetTier);
            if (targetTier > card.Tier)
            {
                card.SetTier(targetTier, isTemporary: true);
                changed = true;
            }
        }

        if (changed)
            p2Core.PrepareForCombat();
    }

    /// <summary>
    /// Part A 防逃课：在触发日（Day 12 或无尽每 15 天复刷日）开天瞬间冻结玩家完整快照。
    /// 若玩家手牌不足 2 件，自动以当天标准 T1 镜像盘兜底，彻底杜绝空盘逃课。
    /// </summary>
    public void FreezeDayStartMirrorSnapshot(int day)
    {
        var snap = BuildCorePlayerFromRun();
        var frozen = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(
            snap,
            playerId: "mirror_boss",
            displayName: "镜中之我",
            hpMultiplier: 1.0,
            cardIdPrefix: "mir_");

        // #6394 根治：仅当玩家真正空盘（Hand.Cards.Count == 0）时才用 T1 随机幽灵防逃课，
        // 合法的单核 1 卡构筑（单摩天楼/单健身房/单巨石/单潜艇等）在第 12/27 天必须真实镜像玩家自己。
        if (frozen.Hand.Cards.Count == 0)
        {
            var rng = new Random(HashCode.Combine(day, _run.RunId, "mirror_t1_fallback"));
            var t1Ghost = _ghosts.PickTieredOpponentForDay(day, maxTier: 1, rng, _repo, minTier: 1)
                ?? _ghosts.PickTieredOpponentForDay(day, maxTier: 1, rng, _repo)
                ?? _ghosts.PickOpponent(day, (int)_run.Victories, (int)_run.Defeats, rng, _repo);
            if (t1Ghost != null)
            {
                var fallbackState = PvpGhostPool.ToPlayerState(t1Ghost, _repo);
                frozen = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(
                    fallbackState,
                    playerId: "mirror_boss",
                    displayName: "镜中之我",
                    hpMultiplier: 1.0,
                    cardIdPrefix: "mir_fb_");
            }
        }

        _run.DayStartMirrorSnapshot = frozen;
        _run.DayStartMirrorSnapshotDay = day;
    }

    private PlayerState BuildDayStartMirrorBossPlayer(CardTemplate encTpl, PlayerState currentPlayer, int combatSeed)
    {
        // #6394 根治：仅消费当天的冻结镜像快照，绝不泄漏过期天数（如 Day 12 泄漏到 Day 27）的旧快照
        var validFrozenSnapshot = _run.DayStartMirrorSnapshot != null
            && _run.DayStartMirrorSnapshotDay == (int)_run.Day
            ? _run.DayStartMirrorSnapshot
            : null;
        return PlayerStateFactory.BuildDayStartMirrorBossPlayer(
            encTpl: encTpl,
            frozenDayStartSnapshot: validFrozenSnapshot,
            currentPlayer: currentPlayer,
            repo: _repo,
            t1FallbackBuilder: () =>
            {
                var rng = new Random(combatSeed ^ 0x4D1770);
                var t1Ghost = _ghosts.PickTieredOpponentForDay((int)_run.Day, maxTier: 1, rng, _repo, minTier: 1)
                    ?? _ghosts.PickTieredOpponentForDay((int)_run.Day, maxTier: 1, rng, _repo)
                    ?? _ghosts.PickOpponent((int)_run.Day, (int)_run.Victories, (int)_run.Defeats, rng, _repo);
                return t1Ghost != null ? PvpGhostPool.ToPlayerState(t1Ghost, _repo) : BuildFallbackMonsterPlayer();
            });
    }

    private void ApplyBossRushWaveReinforcements(PlayerState bossPlayer, BossRushWaveConfig waveCfg, int seed)
    {
        bool mutated = false;
        if (waveCfg.MinimumEquipmentTier > CardTier.Bronze)
        {
            foreach (var item in bossPlayer.Hand.Cards)
            {
                if (item.Tier < waveCfg.MinimumEquipmentTier)
                {
                    var clamped = SpawnQueryEngine.ClampToSupportedTier(item.Template, waveCfg.MinimumEquipmentTier);
                    if (clamped > item.Tier)
                    {
                        item.SetTier(clamped, isTemporary: true);
                        mutated = true;
                    }
                }
            }
        }

        var rng = new Random(seed ^ 0x51A7F3);
        var existingIds = new HashSet<string>(bossPlayer.Skills.Select(s => s.Template.Id), StringComparer.OrdinalIgnoreCase);

        // Part B：第 6 波起复用 endless_combat_skills.json 按 Boss 主 Tag 体系补技（6-10波上限8 -> 11-20波12 -> 21-30波16 -> 31-50波硬封顶20）
        int totalSkillCap = BossRushCatalog.GetBossTotalSkillCapForWave(waveCfg.Wave);
        if (totalSkillCap > 0 && bossPlayer.Skills.Count < totalSkillCap)
        {
            var boardTags = bossPlayer.Hand.Cards
                .SelectMany(c => c.Template.Tags)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var skillTier = waveCfg.Wave >= 20 ? CardTier.Diamond : CardTier.Gold;
            var pickedFromIndex = _ghosts.EndlessTiers.PickBonusCombatSkillsUpToCap(
                existingIds, boardTags, totalSkillCap, skillTier, rng, _repo);
            int idxCounter = 0;
            foreach (var (tplId, clampedTier) in pickedFromIndex)
            {
                if (bossPlayer.Skills.Count >= EndlessTierIndex.HardMaxOpponentSkills) break;
                var skTpl = _repo.GetCard(tplId);
                if (skTpl == null) continue;
                bossPlayer.Skills.Add(new CardInstance(skTpl, clampedTier, null, $"boss_sk_{waveCfg.Wave}_{idxCounter++}"));
                existingIds.Add(tplId);
                mutated = true;
            }
        }
        else if (waveCfg.BonusReinforceSkills > 0 && bossPlayer.Skills.Count < EndlessTierIndex.HardMaxOpponentSkills)
        {
            // P3-08：兜底路径严格过滤调试/空图技能，且仍受 20 技能硬封顶约束
            var skillCandidates = _repo.CardsById.Values
                .Where(c => string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
                            !existingIds.Contains(c.Id) &&
                            !MonsterPool.IsBlockedDebugOrBlankArtSkill(c) &&
                            !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(c.ArtKey) &&
                            !c.InternalName.Contains("TEST", StringComparison.OrdinalIgnoreCase) &&
                            !c.InternalName.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase))
                .ToList();
            for (int i = 0; i < waveCfg.BonusReinforceSkills && skillCandidates.Count > 0 && bossPlayer.Skills.Count < EndlessTierIndex.HardMaxOpponentSkills; i++)
            {
                int idx = rng.Next(skillCandidates.Count);
                var skTpl = skillCandidates[idx];
                skillCandidates.RemoveAt(idx);
                var tier = SpawnQueryEngine.ClampToSupportedTier(skTpl, waveCfg.MinimumEquipmentTier);
                bossPlayer.Skills.Add(new CardInstance(skTpl, tier, null, $"boss_sk_{waveCfg.Wave}_{i}"));
                existingIds.Add(skTpl.Id);
                mutated = true;
            }
        }

        // Part B：每 5 波关底 Boss（第 10/15/20/.../50 波）挂载 1->2 枚白名单非对称战斗海克斯（仅限 IsOpponentCombatEligible == true）
        int hexCount = BossRushCatalog.GetBossCombatHextechCountForWave(waveCfg.Wave);
        if (hexCount > 0)
        {
            var hexPicks = EndlessTierIndex.PickOpponentCombatHextechByCount(hexCount, waveCfg.Wave, rng, existingIds);
            foreach (var aug in hexPicks)
            {
                string markerId = HextechAugmentCatalog.VisualBindingPrefix + aug.Id;
                if (!existingIds.Add(markerId)) continue;
                var syntheticTpl = new CardTemplate
                {
                    Id = markerId,
                    Type = "Skill",
                    InternalName = aug.NameEn,
                    ArtKey = $"Hextech_{aug.Id}",
                    SpawningEligibility = "GuidOnly",
                    StartingTier = "Diamond",
                    Size = "Small",
                    Localization = new LocalizationBlock
                    {
                        Title = new LocalizedText { Text = aug.NameZh },
                        Description = new LocalizedText { Text = aug.DescZh }
                    }
                };
                bossPlayer.Skills.Add(new CardInstance(syntheticTpl, CardTier.Diamond, null, $"boss_hex_{waveCfg.Wave}_{aug.Id}"));
                mutated = true;
            }
        }

        if (mutated)
        {
            bossPlayer.PrepareForCombat();
        }
    }

    private void SaveCombatReplayIfEligible(
        bool isPvp,
        bool win,
        int combatSeed,
        CombatResult result,
        PlayerState p1Core,
        PlayerState p2Core,
        SimPvpOpponent? pvpInfo,
        string? lobbyId,
        CombatSim? combatSim,
        bool isDraw = false,
        string? opponentAccountId = null,
        IReadOnlyList<RunState.CardEntry>? oppEntries = null)
    {
        if (_socialSink == null || _run.IsSandboxRun || string.IsNullOrWhiteSpace(_run.AccountId))
            return;

        try
        {
            string combatTypeTag = _run.CustomRules.SpecialModeId switch
            {
                ESpecialModeId.BossRush when !isPvp => "BOSS_RUSH",
                ESpecialModeId.EndlessTower => isPvp ? "ENDLESS_PVP" : "ENDLESS_PVE",
                ESpecialModeId.DailyChallenge => isPvp ? "DAILY_PVP" : "DAILY_PVE",
                _ => isPvp ? "PVP" : "PVE",
            };
            string replayId = $"rep_{_run.RunId}_d{_run.Day}h{_run.Hour}_{Guid.NewGuid():N}"[..Math.Min(48, $"rep_{_run.RunId}_d{_run.Day}h{_run.Hour}_".Length + 12)];
            string summaryJson = JsonSerializer.Serialize(new
            {
                mode = _run.CustomRules.SpecialModeId.ToString(),
                preset = _run.CustomRules.PresetId.ToString(),
                mutators = _run.CustomRules.MutatorIds,
                day = _run.Day,
                hour = _run.Hour,
                playerMaxHp = p1Core.HealthMax,
                playerRemHp = result.Player1RemainingHp,
                opponentMaxHp = p2Core.HealthMax,
                opponentRemHp = result.Player2RemainingHp,
                playerItems = p1Core.Hand.Cards.Select(c => new { id = c.Template.Id, tier = c.Tier.ToString(), ench = c.Enchantment }).ToList(),
                opponentItems = p2Core.Hand.Cards.Select(c => new { id = c.Template.Id, tier = c.Tier.ToString(), ench = c.Enchantment }).ToList(),
            });
            string displayName = string.IsNullOrWhiteSpace(_run.Username) ? _run.AccountId : _run.Username;
            string oppName = pvpInfo?.Name ?? p2Core.DisplayName ?? "未知对手";
            string oppHero = (pvpInfo?.Hero ?? EHero.Common).ToString();

            // P0-26：采集本场己方与敌方真自定义卡的视觉绑定序列化为 VisualBindingsJson，支持历史战报离线 Mod 皮肤回放
            string? visualBindingsJson = BuildReplayVisualBindingsJson(oppEntries);

            if (DeferPostResponsePersistence)
            {
                var socialSink = _socialSink;
                string runIdSnap = _run.RunId;
                uint daySnap = _run.Day;
                string accountIdSnap = _run.AccountId;
                string heroSnap = _run.Hero.ToString();
                string? tourneySessionIdSnap = _run.TournamentSessionId?.ToString();
                int durationMsSnap = result.DurationMs;
                EnqueueDeferredPostResponseAction(() =>
                {
                    try
                    {
                        byte[]? deferredSimPayload = combatSim != null ? Codec.WriteMessage(new NetMessageCombatSim(combatSim)) : null;
                        socialSink.SaveCombatReplay(new CombatReplayRecord(
                            ReplayId: replayId,
                            RunId: runIdSnap,
                            LobbyId: lobbyId,
                            CombatType: combatTypeTag,
                            Day: daySnap,
                            PlayerAccountId: accountIdSnap,
                            PlayerUsername: displayName,
                            PlayerHero: heroSnap,
                            OpponentName: oppName,
                            OpponentHero: oppHero,
                            PlayerWon: win,
                            DurationMs: durationMsSnap,
                            Seed: combatSeed,
                            SummaryJson: summaryJson,
                            CombatSimMsgPack: deferredSimPayload,
                            TournamentSessionId: tourneySessionIdSnap,
                            OpponentAccountId: opponentAccountId,
                            IsDraw: isDraw,
                            VisualBindingsJson: visualBindingsJson));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RunEngine] 异步保存战斗回放异常（已忽略）: {ex.Message}");
                    }
                });
                return;
            }

            byte[]? simPayload = combatSim != null ? Codec.WriteMessage(new NetMessageCombatSim(combatSim)) : null;

            _socialSink.SaveCombatReplay(new CombatReplayRecord(
                ReplayId: replayId,
                RunId: _run.RunId,
                LobbyId: lobbyId,
                CombatType: combatTypeTag,
                Day: _run.Day,
                PlayerAccountId: _run.AccountId,
                PlayerUsername: displayName,
                PlayerHero: _run.Hero.ToString(),
                OpponentName: oppName,
                OpponentHero: oppHero,
                PlayerWon: win,
                DurationMs: result.DurationMs,
                Seed: combatSeed,
                SummaryJson: summaryJson,
                CombatSimMsgPack: simPayload,
                TournamentSessionId: _run.TournamentSessionId?.ToString(),
                OpponentAccountId: opponentAccountId,
                IsDraw: isDraw,
                VisualBindingsJson: visualBindingsJson));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RunEngine] 保存战斗回放异常（已忽略）: {ex.Message}");
        }
    }

    /// <summary>
    /// 整局离线复盘书战后每日归档：直接从本次正式战斗产出的 CombatResult 零二次模拟提取曲线、单卡统计与因果联动边，
    /// 通过 DeferPostResponsePersistence 异步写入 SQLite run_daily_reports（沙盒与竞技场严格跳过）。
    /// </summary>
    private void SaveRunDailyReportIfEligible(
        bool isPvp,
        bool win,
        bool isDraw,
        CombatResult result,
        CombatMetricsSummary? prebuiltSummary,
        PlayerState simP1,
        PlayerState simP2,
        PlayerState selfCore,
        PlayerState oppCore,
        bool playerIsSimSide2,
        SimPvpOpponent? pvpInfo,
        CardPool.CardTemplate? encTpl,
        Data.MonsterTemplate? monster,
        int? playerHpStartOverride,
        int? opponentHpStartOverride)
    {
        if (_db == null ||
            _run.IsSandboxRun ||
            _run.CustomRules.SpecialModeId == ESpecialModeId.SandboxLab ||
            string.IsNullOrWhiteSpace(_run.RunId) ||
            _run.RunId.StartsWith("arena_", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            string combatType = isPvp ? "PVP" : "PVE";
            string resultText = isDraw ? "draw" : (win ? "win" : "lose");
            string oppHero = isPvp
                ? (pvpInfo != null && pvpInfo.Hero != EHero.Common
                    ? pvpInfo.Hero.ToString()
                    : (!string.IsNullOrWhiteSpace(_run.PendingPvpGhost?.Hero) ? _run.PendingPvpGhost!.Hero : oppCore.Hero))
                : "Common";

            string oppName;
            if (isPvp)
            {
                oppName = !string.IsNullOrWhiteSpace(pvpInfo?.Name)
                    ? pvpInfo!.Name
                    : (!string.IsNullOrWhiteSpace(_run.PendingPvpGhost?.DisplayName)
                        ? _run.PendingPvpGhost!.DisplayName!
                        : (!string.IsNullOrWhiteSpace(oppCore.DisplayName) ? oppCore.DisplayName : PlannerCatalogConstants.GetHeroNameZh(oppHero)));
            }
            else
            {
                var coreEncTpl = !string.IsNullOrWhiteSpace(encTpl?.Id) ? _repo.GetCard(encTpl!.Id) : null;
                string? encZh = coreEncTpl != null ? GhostBoardValidator.ResolveCardNameZh(coreEncTpl, _repo) : null;
                oppName = !string.IsNullOrWhiteSpace(encZh)
                    ? encZh!
                    : (!string.IsNullOrWhiteSpace(encTpl?.DisplayTitle)
                        ? encTpl!.DisplayTitle
                        : (!string.IsNullOrWhiteSpace(monster?.InternalName)
                            ? monster!.InternalName
                            : (!string.IsNullOrWhiteSpace(oppCore.DisplayName) ? oppCore.DisplayName : "未知野怪")));
            }

            if (DeferPostResponsePersistence)
            {
                // 将高技能大战斗的 9 万条事件提取、每日复盘聚合与 JSON 序列化整体移出 session.Gate 锁外异步执行，
                // 锁内仅克隆只读盘面快照，彻底消灭战后持锁阻塞
                var dbRef = _db;
                var repoRef = _repo;
                var modHostRef = _modHost;
                string runIdSnap = _run.RunId;
                int daySnap = (int)Math.Max(1u, _run.Day);
                int masterSeedSnap = _run.MasterSeed;
                var contentSelectionSnap = BazaarCore.Mods.RunContentSelection.FromRules(_run.CustomRules);
                var selectedModsSnap = contentSelectionSnap.SelectedModIds?.ToList();
                string creatorSnap = _run.Username;
                var selfSnap = selfCore.CloneForCombat();
                var oppSnap = oppCore.CloneForCombat();
                var simP1Snap = ReferenceEquals(simP1, selfCore) ? selfSnap : (ReferenceEquals(simP1, oppCore) ? oppSnap : simP1.CloneForCombat());
                var simP2Snap = ReferenceEquals(simP2, oppCore) ? oppSnap : (ReferenceEquals(simP2, selfCore) ? selfSnap : simP2.CloneForCombat());
                var resultRef = result;
                var prebuiltRef = prebuiltSummary;

                EnqueueDeferredPostResponseAction(() =>
                {
                    try
                    {
                        var summary = prebuiltRef ?? CombatMetricsSink.ExtractSummaryFromCombatResult(resultRef, simP1Snap, simP2Snap);
                        var dailyRecord = RunReportBuilder.BuildDailyRecord(
                            summary: summary,
                            selfCore: selfSnap,
                            oppCore: oppSnap,
                            repo: repoRef,
                            modHost: modHostRef,
                            day: daySnap,
                            combatType: combatType,
                            resultText: resultText,
                            opponentName: oppName,
                            opponentHero: oppHero,
                            playerIsSimSide2: playerIsSimSide2,
                            playerHpStartOverride: playerHpStartOverride,
                            opponentHpStartOverride: opponentHpStartOverride,
                            masterSeed: masterSeedSnap,
                            selectedModIds: selectedModsSnap,
                            creatorUsername: creatorSnap,
                            runId: runIdSnap,
                            contentSelection: contentSelectionSnap);
                        string summaryJson = RunReportBuilder.SerializeDailyRecord(dailyRecord);
                        if (!string.IsNullOrWhiteSpace(summaryJson))
                        {
                            dbRef.SaveRunDailyReport(runIdSnap, daySnap, combatType, summaryJson);
                        }
                    }
                    catch (Exception ex) { Console.WriteLine($"[RunEngine] 异步保存每日复盘摘要异常（已忽略）: {ex.Message}"); }
                });
                return;
            }

            var syncSummary = prebuiltSummary ?? CombatMetricsSink.ExtractSummaryFromCombatResult(result, simP1, simP2);
            var syncDailyRecord = RunReportBuilder.BuildDailyRecord(
                summary: syncSummary,
                selfCore: selfCore,
                oppCore: oppCore,
                repo: _repo,
                modHost: _modHost,
                day: (int)Math.Max(1u, _run.Day),
                combatType: combatType,
                resultText: resultText,
                opponentName: oppName,
                opponentHero: oppHero,
                playerIsSimSide2: playerIsSimSide2,
                playerHpStartOverride: playerHpStartOverride,
                opponentHpStartOverride: opponentHpStartOverride,
                masterSeed: _run.MasterSeed,
                selectedModIds: _run.CustomRules.SelectedModIds,
                creatorUsername: _run.Username,
                runId: _run.RunId,
                contentSelection: BazaarCore.Mods.RunContentSelection.FromRules(_run.CustomRules));

            string syncSummaryJson = RunReportBuilder.SerializeDailyRecord(syncDailyRecord);
            if (string.IsNullOrWhiteSpace(syncSummaryJson))
                return;

            _db.SaveRunDailyReport(_run.RunId, (int)Math.Max(1u, _run.Day), combatType, syncSummaryJson);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RunEngine] 生成或保存每日复盘摘要异常（已忽略）: {ex.Message}");
        }
    }

    /// <summary>P0-19（合流胶水 #6）：为战中运行期变形生成的卡牌解析零借壳协议模板 GUID（自定义卡确定性映射为独立 RFC 4122 UUIDv5）。</summary>
    private Guid? ResolveCombatWireTemplateGuid(string coreTemplateId)
    {
        if (string.IsNullOrWhiteSpace(coreTemplateId)) return null;
        string safe = _pool.ResolveSafeWireTemplateId(coreTemplateId);
        if (Guid.TryParse(safe, out var parsed) && parsed != Guid.Empty)
            return parsed;
        Guid standalone = StandaloneCardIdentity.ResolveWireGuid(coreTemplateId);
        return standalone != Guid.Empty ? standalone : null;
    }

    /// <summary>解析卡牌条目应登记至 ActiveCombatOpponentCustomCardIds 的绑定键（兼容真自定义卡与历史/原位 Patch 卡，绝不篡改 CustomCardId）。</summary>
    private bool TryResolveVisualOverrideLookupId(RunState.CardEntry? entry, out string? lookupId)
    {
        lookupId = null;
        if (entry == null)
            return false;

        if (!string.IsNullOrWhiteSpace(entry.CustomCardId))
        {
            lookupId = entry.CustomCardId;
            return true;
        }

        string tplKey = entry.TemplateId != Guid.Empty ? entry.TemplateId.ToString("D") : string.Empty;
        if (string.IsNullOrEmpty(tplKey))
            return false;

        if ((_runModContext != null && _runModContext.TryResolveVisualBinding(tplKey, out _))
            || (_runVisualBindings != null && _runVisualBindings.ContainsKey(tplKey))
            || (_modHost?.VisualBindingsByCustomId != null && _modHost.VisualBindingsByCustomId.ContainsKey(tplKey)))
        {
            lookupId = tplKey;
            return true;
        }

        return false;
    }

    /// <summary>P0-19（合流胶水 #6）：战中变形产出自定义卡或历史/原位 Patch 卡时自动回写临时视觉绑定、按类型登记并自增 VisualBindingsRevision。</summary>
    private void OnCombatRuntimeCardTransformed(string newInstanceId, string newCoreTemplateId, Guid resolvedWireGuid)
    {
        if (string.IsNullOrWhiteSpace(newCoreTemplateId)) return;
        string trimmedTpl = newCoreTemplateId.Trim();
        bool isNativeGuid = Guid.TryParse(trimmedTpl, out var parsedGuid) && parsedGuid != Guid.Empty;

        BazaarCore.Mods.CustomCardVisualBinding? srcBinding = null;
        if (_runModContext != null && _runModContext.TryResolveVisualBinding(trimmedTpl, out var runB))
            srcBinding = runB;
        else if (_runVisualBindings != null && _runVisualBindings.TryGetValue(trimmedTpl, out var vb))
            srcBinding = vb;
        else if (_modHost?.VisualBindingsByCustomId != null && _modHost.VisualBindingsByCustomId.TryGetValue(trimmedTpl, out var hb))
            srcBinding = hb;

        // P0-25 / Wire6：严格区分原位 Patch（IsPatchOverride=true，含历史卡）与全新独立自定义卡；
        // 原位 Patch / 历史卡已由 /api/mods/active-bindings 的 templateCatalog 按 templateId 全量下发，
        // 战中变形为原位 Patch 卡绝不污染 ActiveCombatOpponentCustomCardIds 或递增 VisualBindingsRevision。
        bool isPatchOverride = srcBinding?.IsPatchOverride == true || (_pool.Get(trimmedTpl)?.IsPatchOverride == true);
        bool isCustom = !isPatchOverride && (!isNativeGuid || srcBinding != null || (_pool.Get(trimmedTpl)?.IsCustomModCard == true));
        if (!isCustom) return;

        _combatTransientCustomCardIds.Add(trimmedTpl);
        if (!string.IsNullOrWhiteSpace(newInstanceId) && newInstanceId.StartsWith("opp_", StringComparison.OrdinalIgnoreCase))
            _run.ActiveCombatOpponentCustomCardIds[newInstanceId] = trimmedTpl;

        if (_runModContext != null)
        {
            string effectiveWireId = resolvedWireGuid != Guid.Empty
                ? resolvedWireGuid.ToString("D")
                : StandaloneCardIdentity.ResolveWireGuidString(trimmedTpl);
            var transient = srcBinding != null
                ? srcBinding.BindToInstance(newInstanceId)
                : new BazaarCore.Mods.CustomCardVisualBinding
                {
                    CustomTemplateId = trimmedTpl,
                    InstanceId = newInstanceId,
                    StandaloneTemplateId = effectiveWireId,
                    BaseVisualTemplateId = effectiveWireId,
                    IsCustomBorrowShell = false,
                };
            if (!string.IsNullOrWhiteSpace(effectiveWireId))
            {
                if (string.IsNullOrWhiteSpace(transient.StandaloneTemplateId))
                    transient.StandaloneTemplateId = effectiveWireId;
                if (string.IsNullOrWhiteSpace(transient.BaseVisualTemplateId))
                    transient.BaseVisualTemplateId = effectiveWireId;
            }
            transient.IsCustomBorrowShell = false;
            _runModContext.RegisterTransientVisualBinding(transient);
        }

        _run.VisualBindingsRevision++;
    }

    private string? BuildReplayVisualBindingsJson(IReadOnlyList<RunState.CardEntry>? oppEntries)
    {
        var sourceBindings = _runModContext?.GetMergedVisualCatalog()
            ?? _runVisualBindings
            ?? _modHost?.VisualBindingsByCustomId;

        var usedCustomIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _run.Cards.Values)
        {
            if (!string.IsNullOrWhiteSpace(entry.CustomCardId))
                usedCustomIds.Add(entry.CustomCardId!);
        }
        if (oppEntries != null)
        {
            foreach (var oe in oppEntries)
            {
                if (!string.IsNullOrWhiteSpace(oe.CustomCardId))
                    usedCustomIds.Add(oe.CustomCardId!);
            }
        }
        foreach (string oppCid in _run.ActiveCombatOpponentCustomCardIds.Values)
        {
            if (!string.IsNullOrWhiteSpace(oppCid))
                usedCustomIds.Add(oppCid);
        }
        foreach (string transientCid in _combatTransientCustomCardIds)
        {
            if (!string.IsNullOrWhiteSpace(transientCid))
                usedCustomIds.Add(transientCid);
        }

        if (usedCustomIds.Count == 0)
            return null;

        var replayBindings = new Dictionary<string, BazaarCore.Mods.CustomCardVisualBinding>(StringComparer.OrdinalIgnoreCase);
        foreach (string cid in usedCustomIds)
        {
            if (BazaarCore.Models.HextechAugmentCatalog.TryResolveVisualBinding(cid, out var hexBinding) && hexBinding != null)
                replayBindings[cid] = hexBinding;
            else if (sourceBindings != null && sourceBindings.TryGetValue(cid, out var binding) && binding != null)
                replayBindings[cid] = binding;
        }
        if (replayBindings.Count == 0)
            return null;

        return JsonSerializer.Serialize(replayBindings);
    }

    /// <summary>
    /// 镜像池指南 B2：校验 PvP 镜像原始天数对当前对局天数是否合法：
    /// - 无尽爬塔（EndlessTower）：经 BuildScaledEndlessGhost 产出的镜像 Day 等于目标层数，要求 ghostDay == runDay；
    /// - 非无尽且 runDay &lt;= 15：精确匹配当天 ghostDay == runDay；
    /// - 非无尽且 runDay &gt; 15：接受全部 Day &gt;= 13 终局大池镜像（取消 &lt;= 15 截断上限，涵盖 Day 13/14/15 及 Day 16+ 真实盘面）。
    /// </summary>
    public static bool IsGhostDayValidForRunDay(int runDay, int ghostDay, ESpecialModeId mode, bool isEndless = false)
    {
        if (isEndless || mode == ESpecialModeId.EndlessTower)
            return ghostDay == runDay;
        if (runDay <= 15)
            return ghostDay == runDay;
        return ghostDay >= 13;
    }

    private void EnsurePendingHour6PvpOpponentLocked(List<IGameSimEvent>? events = null)
    {
        if (_runEnded || _run.State != ERunState.Choice || _run.Hour != (uint)_mode.HoursInADay)
            return;

        int day = (int)_run.Day;
        var tourneyLobby = _lobbies?.FindLobbyForRun(_run.TournamentSessionId, _run.AccountId);
        MatchupAssignment? tourneyAssignment = null;
        int fallbackIncome = Math.Max(0, tourneyLobby?.Rules?.StartingIncome ?? _run.CustomRules?.StartingIncome ?? _mode.StartingIncome);
        string ghostPartition = PvpGhostPool.ResolveGhostPoolPartitionLocal(
            _run.CustomRules,
            PvpGhostPool.HasTrueCustomCard(_run),
            _modHost);

        if (tourneyLobby != null && !string.IsNullOrWhiteSpace(_run.AccountId))
        {
            // P0-4 并发安全：进入 Day X Hour 6 时锁定本方快照，避免任何跨会话直接读取 RunState
            if (tourneyLobby.TournamentSessionId is Guid previewSid && previewSid != Guid.Empty)
            {
                _pvpCoordinator?.LockPlayerBoardForDay(
                    previewSid,
                    _run.Day,
                    BuildLockedPvpBoardSnapshot());
            }

            tourneyAssignment = _lobbies!.EnsureAndGetAssignment(tourneyLobby, _run.Day, _run.AccountId, _sessions);
            if (tourneyLobby.TournamentSessionId is Guid oppPreviewSid && oppPreviewSid != Guid.Empty &&
                tourneyAssignment != null &&
                !tourneyAssignment.OpponentIsBot &&
                _pvpCoordinator != null)
            {
                var lockedOpp = _pvpCoordinator.TryGetLockedBoard(
                    oppPreviewSid,
                    _run.Day,
                    tourneyAssignment.OpponentAccountId);
                if (lockedOpp != null)
                {
                    EHero liveHero = PvpGhostPool.ParseHero(lockedOpp.Hero);
                    int liveHp = Math.Max(100, lockedOpp.HealthMax);
                    int livePrestige = Math.Max(1, lockedOpp.Prestige);
                    int liveLevel = Math.Max(1, lockedOpp.Level);
                    int liveGold = Math.Max(0, lockedOpp.Gold);
                    int liveIncome = lockedOpp.Income >= 0 ? lockedOpp.Income : fallbackIncome;
                    _run.CurrentPvpOpponent = BuildRichSimPvpOpponent(
                        displayName: tourneyAssignment.OpponentUsername,
                        accountId: tourneyAssignment.OpponentAccountId,
                        hero: liveHero,
                        victories: lockedOpp.Victories,
                        prestige: livePrestige,
                        level: liveLevel,
                        rating: 1200 + (int)lockedOpp.Victories * 40);
                    _run.OpponentHero = liveHero;
                    _run.OpponentAttributes = RunState.CreateDefaultCombatantAttributes(
                        liveHp,
                        liveHp,
                        prestige: livePrestige,
                        level: liveLevel,
                        gold: liveGold,
                        income: liveIncome);
                    EmitHour6OpponentInitializedIfNeeded(events, liveHero);
                    return;
                }
            }
        }

        var pinned = TryResolvePinnedGhostForDay(day);
        if (pinned != null)
            _run.PendingPvpGhost = pinned;

        // 镜像池指南 B2：预览锁定同样使用 IsGhostDayValidForRunDay + 镜像自身真实天数血量校验，确保 Day 16+ 预览与开战 100% 锁定同一对手
        bool ghostPartitionOk = _run.PendingPvpGhost != null && (
            string.Equals(_run.PendingPvpGhost.PoolPartition, ghostPartition, StringComparison.OrdinalIgnoreCase)
            || (_run.IsCustomRuleRun && string.Equals(_run.PendingPvpGhost.PoolPartition, PvpGhostPool.StandardPartition, StringComparison.OrdinalIgnoreCase)));
        bool ghostValid = _run.PendingPvpGhost != null
                       && IsGhostDayValidForRunDay(day, _run.PendingPvpGhost.Day, _run.CustomRules.SpecialModeId, isEndless: _run.CustomRules.IsEndlessEnabled)
                       && ghostPartitionOk
                       && IsLockedGhostCompliant(_run.PendingPvpGhost)
                       && (_run.IsCustomRuleRun || (!_run.PendingPvpGhost.IsCustomRule && Storage.Persistence.IsSaneGhostForDay(Math.Max(1, _run.PendingPvpGhost.Day), _run.PendingPvpGhost.HealthMax)));
        if (pinned == null && !ghostValid)
        {
            var ghostRng = tourneyAssignment != null
                ? new Random(tourneyAssignment.BattleSeed)
                : (_run.CustomRules.FixedRunSeed is int dSeed && dSeed != 0
                    ? DailyChallengeSeedGenerator.CreateStreamRng(dSeed, DailyChallengeSeedGenerator.StreamPvpOpponent, day, (int)_run.Hour)
                    : Random.Shared);
            try
            {
                PvpGhostPool.GhostBoard? bossRushMilestonePreview = (
                    _run.CustomRules.SpecialModeId == ESpecialModeId.BossRush
                    && BossRushCatalog.GetWave(day).IsMilestonePvpWave)
                    ? _ghosts?.PickTieredOpponentForDay(day, maxTier: 1, ghostRng, _repo)
                    : null;
                _run.PendingPvpGhost = bossRushMilestonePreview ?? _ghosts?.PickOpponent(
                    day,
                    (int)_run.Victories,
                    (int)_run.Defeats,
                    ghostRng,
                    _repo,
                    includeCustomRuleGhosts: _run.IsCustomRuleRun,
                    poolPartition: ghostPartition,
                    recentOpponentHeroes: _run.RecentPvpOpponentHeroes,
                    filter: BuildGhostMatchFilter());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RunEngine][WARN] PickOpponent failed on Day {day}, falling back to emergency ghost: {ex.Message}");
                _run.PendingPvpGhost = null;
            }
            _run.PendingPvpGhost ??= BuildEmergencyFallbackGhost(day, ghostPartition, ghostRng);
        }

        var ghost = _run.PendingPvpGhost ?? BuildEmergencyFallbackGhost(day, ghostPartition, Random.Shared);
        EHero oppHero = PvpGhostPool.ParseHero(ghost.Hero);
        // Wave 4A #1 (H-1) & #11：非锦标赛幽灵 accountId 嵌入 Day 与 BoardId 保证跨天必异；名牌优先使用剧本 DisplayName
        string oppAccountId = tourneyAssignment?.OpponentAccountId
            ?? $"ghost_{oppHero}_d{_run.Day}_{(!string.IsNullOrWhiteSpace(ghost.BoardId) ? ghost.BoardId : Guid.NewGuid().ToString("N"))}";
        string oppDisplayName = tourneyAssignment != null
            ? tourneyAssignment.OpponentUsername
            : (!string.IsNullOrWhiteSpace(ghost.DisplayName)
                ? ghost.DisplayName
                : (string.IsNullOrWhiteSpace(ghost.Hero) ? "Challenger" : ghost.Hero));

        int previewHp = pinned != null ? Math.Max(1, ghost.HealthMax) : Math.Max(100, ghost.HealthMax);
        if (tourneyLobby != null && tourneyAssignment is { OpponentIsBot: true })
        {
            int baseHp = _mode.StartingHealth > 0 ? _mode.StartingHealth : GameDefaults.StartingHealth;
            previewHp = Math.Max(50, previewHp + (tourneyLobby.Rules.StartingHealth - baseHp));
        }

        _run.CurrentPvpOpponent = BuildRichSimPvpOpponent(
            displayName: oppDisplayName,
            accountId: oppAccountId,
            hero: oppHero,
            victories: (uint)Math.Max(0, ghost.Wins),
            prestige: Math.Max(1, ghost.Prestige),
            level: Math.Max(1, ghost.Level),
            rating: 1000 + (int)(ghost.EstimatedWinRate * 500));
        _run.OpponentHero = oppHero;
        _run.OpponentAttributes = RunState.CreateDefaultCombatantAttributes(
            previewHp,
            previewHp,
            prestige: Math.Max(1, ghost.Prestige),
            level: Math.Max(1, ghost.Level),
            gold: Math.Max(0, ghost.Gold),
            income: ghost.Income.HasValue ? Math.Max(0, ghost.Income.Value) : fallbackIncome);
        if (ghost.HealthRegen > 0)
            _run.OpponentAttributes[EPlayerAttributeType.HealthRegen] = ghost.HealthRegen;
        if (ghost.Shield > 0)
            _run.OpponentAttributes[EPlayerAttributeType.Shield] = ghost.Shield;
        if (ghost.Burn > 0)
            _run.OpponentAttributes[EPlayerAttributeType.Burn] = ghost.Burn;
        if (ghost.Poison > 0)
            _run.OpponentAttributes[EPlayerAttributeType.Poison] = ghost.Poison;
        if (ghost.PercentDamageReduction > 0)
            _run.OpponentAttributes[EPlayerAttributeType.PercentDamageReduction] = Math.Clamp(ghost.PercentDamageReduction, 0, 100);
        EmitHour6OpponentInitializedIfNeeded(events, oppHero);
    }

    private static readonly JsonSerializerOptions PinnedBoardJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 4.1 归一化开局复制进本局的固定镜像盘面：JSON 往返深拷贝并重写 Day/SourceDay/TargetDay/BoardId/PoolPartition/IsPlayerGhost，
    /// 保留 DisplayName、Items、Skills、SocketEffects 等全部字段且避免无尽模式放大或预览/开战名牌闪烁。
    /// </summary>
    private static PvpGhostPool.GhostBoard NormalizePinnedBoard(
        PvpGhostPool.GhostBoard board,
        int day,
        string lineupId,
        string partition)
    {
        var node = JsonSerializer.SerializeToNode(board, PinnedBoardJsonOpts) as JsonObject
                   ?? new JsonObject();
        node["Day"] = day;
        node["SourceDay"] = day;
        node["TargetDay"] = day;
        node["BoardId"] = $"lineup_{lineupId}_d{day}";
        node["PoolPartition"] = partition;
        node["Source"] = "custom";
        node["IsPlayerGhost"] = false;
        return node.Deserialize<PvpGhostPool.GhostBoard>(PinnedBoardJsonOpts) ?? board;
    }

    /// <summary>
    /// 4.2 固定对手剧本唯一解析入口：锦标赛始终返回 null；首次访问时按 RunId 从 DB 懒加载缓存（单测可直接预填 PinnedGhostCache）；
    /// 若当天盘面因 Mod 被删等原因已无任何合法物品则回落随机。
    /// </summary>
    private PvpGhostPool.GhostBoard? TryResolvePinnedGhostForDay(int day)
    {
        if (IsTournamentRun()) return null;
        _run.PinnedGhostCache ??= _db?.LoadRunGhosts(_run.RunId, "pinned") ?? new();
        if (!_run.PinnedGhostCache.TryGetValue(day, out var board) || board == null) return null;
        return PvpGhostPool.HasAnyValidItem(board, _repo) ? board : null;
    }

    /// <summary>
    /// V13.1 Hour 6 保底（根因 #7）：当幽灵镜像池异常、锁超时或为空时，本地构造符合当天合理血量/等级/卡槽的安全兜底对手镜像，
    /// 绝不中断 Hour 6 推进或令客户端拿不到 PvpOpponent。
    /// </summary>
    /// <summary>
    /// B122：复验已锁定的 PendingPvpGhost 是否符合当前 GameData.db 与客户端资产白名单合规性；
    /// 防止历史存档或跨版本切换后残留含缺失立绘 / Temporary Art 占位卡的对手镜像进入战斗。
    /// </summary>
    private bool IsLockedGhostCompliant(PvpGhostPool.GhostBoard? ghost)
    {
        if (ghost == null) return false;
        bool poolWlEnabled = _pool != null && _pool.WhitelistEnabled;
        IReadOnlySet<string>? validIds = poolWlEnabled ? _pool!.ValidCardIds : null;
        return _ghosts != null
            ? _ghosts.IsGhostBoardCompliant(ghost, _repo, validIds, enforceWhitelist: poolWlEnabled || _ghosts.WhitelistEnabled)
            : PvpGhostPool.IsGhostBoardCompliantStatic(ghost, _repo, validIds);
    }

    private PvpGhostPool.GhostBoard BuildEmergencyFallbackGhost(int day, string ghostPartition, Random rng)
    {
        IReadOnlySet<string>? validIds = (_pool != null && _pool.WhitelistEnabled) ? _pool.ValidCardIds : null;
        return PvpGhostPool.BuildDynamicFallbackGhost(
            day: day,
            rng: rng,
            repo: _repo,
            poolPartition: ghostPartition,
            isCustomRule: _run.IsCustomRuleRun,
            recentOpponentHeroes: _run.RecentPvpOpponentHeroes,
            validCardIds: validIds,
            endlessTiers: _ghosts?.EndlessTiers,
            boardIdPrefix: "emergency_fallback");
    }

    private static void EmitHour6OpponentInitializedIfNeeded(List<IGameSimEvent>? events, EHero oppHero)
    {
        if (events == null) return;
        bool alreadyEmitted = events.Any(e =>
            e is GameSimEventPlayerInitialized init &&
            init.CombatantId == ECombatantId.Opponent &&
            init.Hero == oppHero);
        if (!alreadyEmitted)
        {
            events.Add(new GameSimEventPlayerInitialized
            {
                CombatantId = ECombatantId.Opponent,
                Hero = oppHero,
            });
        }
    }

    private LobbyStore.PvpBarrierDecision? CheckTournamentPvpBarrier()
    {
        if (_lobbies == null || string.IsNullOrWhiteSpace(_run.AccountId))
            return null;
        return _lobbies.CheckPvpBarrier(_run.TournamentSessionId, _run.AccountId, _run.Day, _run, _sessions);
    }

    private static bool IsEncounterTypeName(string? typeName)
        => !string.IsNullOrWhiteSpace(typeName)
        && (typeName.Equals("EventEncounter", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("CombatEncounter", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("PvpEncounter", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("PedestalEncounter", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("EncounterStep", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 进战（PvE/PvP）生成 CombatSpawnSim 前，彻底销毁所有仍留在 SelectionSet 或处于无主/遭遇态的卡，
    /// 仅按需保留 PvE 击败后要在 Loot 顶栏展示的 ActiveEncounterCardInstanceId（PvP 一律全清）。
    /// </summary>
    private void CleanupSelectionAndEncountersBeforeCombat(List<IGameSimEvent> events, bool preserveActiveMonsterPortrait)
    {
        _run.ParentEncounterTemplateId = null;
        string? keepActiveId = preserveActiveMonsterPortrait ? _run.ActiveEncounterCardInstanceId : null;
        if (!preserveActiveMonsterPortrait)
            _run.ActiveEncounterCardInstanceId = null;

        var disposed = new HashSet<string>(StringComparer.Ordinal);
        foreach (string selId in _run.SelectionSet.ToList())
        {
            if (string.Equals(selId, keepActiveId, StringComparison.Ordinal))
                continue;
            if (_run.Cards.Remove(selId) && disposed.Add(selId))
                events.Add(new GameSimEventCardDisposed(selId, ECardDisposalReason.Cleared));
        }
        _run.SelectionSet.Clear();

        var staleIds = _run.Cards.Values
            .Where(c => !string.Equals(c.InstanceId, keepActiveId, StringComparison.Ordinal) &&
                        (c.Owner == null ||
                         c.Type is ECardType.EventEncounter or ECardType.CombatEncounter or ECardType.PvpEncounter or ECardType.PedestalEncounter or ECardType.EncounterStep))
            .Select(c => c.InstanceId)
            .ToList();
        foreach (string sid in staleIds)
        {
            if (_run.Cards.Remove(sid) && disposed.Add(sid))
                events.Add(new GameSimEventCardDisposed(sid, ECardDisposalReason.Cleared));
        }
    }

    /// <summary>
    /// 将锦标赛房间定制的起始生命差值、初始装备（如有空闲格子）及初始技能公平同步赋予 AI 对手，避免成为单方数值碾压。
    /// </summary>
    private void ApplyTournamentRulesToAiBot(PlayerState p2Core, CustomRunRuleSet? rules)
    {
        if (rules == null) return;
        bool mutated = false;

        int baseStartHp = _mode.StartingHealth > 0 ? _mode.StartingHealth : GameDefaults.StartingHealth;
        int hpDelta = rules.StartingHealth - baseStartHp;
        if (hpDelta != 0)
        {
            int adjustedHp = Math.Max(50, p2Core.HealthMax + hpDelta);
            p2Core.Attributes["HealthMax"] = adjustedHp;
            p2Core.Attributes["Health"] = adjustedHp;
            p2Core.CurrentHealth = adjustedHp;
            mutated = true;
        }

        int baseStartIncome = _mode.StartingIncome >= 0 ? _mode.StartingIncome : GameDefaults.StartingIncome;
        if (rules.StartingIncome != baseStartIncome && rules.StartingIncome >= 0)
        {
            p2Core.Attributes["Income"] = rules.StartingIncome;
            mutated = true;
        }

        if (rules.StartingItems is { Count: > 0 })
        {
            int itemSeq = 0;
            foreach (var spec in rules.StartingItems)
            {
                var ci = TryCreatePresetCoreCard(spec, $"ai_itm_{itemSeq++}", allowEnchantment: true);
                if (ci == null || !string.Equals(ci.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (p2Core.Hand.CountFreeUnlockedSlots() >= ci.SlotWidth && p2Core.Hand.TryAddAuto(ci))
                    mutated = true;
            }
        }

        var aiExistingSkillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in p2Core.Skills)
        {
            if (!string.IsNullOrWhiteSpace(existing?.Template?.Id))
                aiExistingSkillIds.Add(existing.Template.Id);
        }

        if (rules.StartingSkills is { Count: > 0 })
        {
            int skillSeq = 0;
            foreach (var spec in rules.StartingSkills)
            {
                string normId = spec?.TemplateId?.Trim() ?? "";
                if (string.IsNullOrEmpty(normId) || !aiExistingSkillIds.Add(normId))
                    continue;
                var ci = TryCreatePresetCoreCard(spec, $"ai_skl_{skillSeq++}", allowEnchantment: false);
                if (ci == null || !string.Equals(ci.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (MonsterPool.IsBlockedDebugOrBlankArtSkill(ci.Template))
                    continue;
                aiExistingSkillIds.Add(ci.Template.Id);
                p2Core.Skills.Add(ci);
                mutated = true;
            }
        }

        // P2-3：同步房间规则中技能型开局官方活动（如地下反抗军 / 安尼克西亚破坏者），保证锦标赛人机对抗双方开局活动技能对称
        if (rules.StartingOfficialEventIds is { Count: > 0 })
        {
            int evSkillSeq = 0;
            foreach (string rawEventId in rules.StartingOfficialEventIds)
            {
                var evMeta = OfficialStartingEventCatalog.TryResolve(rawEventId);
                if (evMeta == null
                    || !string.Equals(evMeta.GrantType, "skill", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(evMeta.CardId))
                    continue;
                if (!aiExistingSkillIds.Add(evMeta.CardId))
                    continue;
                var evTpl = _repo.GetCard(evMeta.CardId);
                if (evTpl == null || !string.Equals(evTpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (MonsterPool.IsBlockedDebugOrBlankArtSkill(evTpl))
                    continue;
                var tier = ShopEngine.ToCoreTier(ShopEngine.ParseTier(evTpl.StartingTier));
                var ci = new CardInstance(evTpl, tier, null, $"ai_evskl_{evSkillSeq++}");
                p2Core.Skills.Add(ci);
                mutated = true;
            }
        }

        // D6-P2-05：同步锦标赛房间突变词条（AllEnchanted / GoldenStart）与高阶加成（ShopHighTierBonusPct）至 AI 镜像，保证公平对称
        var aiRuleRng = new Random(HashCode.Combine(p2Core.PlayerId, _run.Day, rules.GetHashCode()));
        if (rules.HasMutator(MutatorCatalog.GoldenStart))
        {
            p2Core.Hand.UnlockedMask |= 0b01_1111_1110;
            foreach (var item in p2Core.Hand.Cards)
            {
                var clampedGold = SpawnQueryEngine.ClampToSupportedTier(item.Template, CardTier.Gold);
                if (clampedGold > item.Tier)
                {
                    item.SetTier(clampedGold, isTemporary: false);
                    mutated = true;
                }
            }
            foreach (var sk in p2Core.Skills)
            {
                var clampedGold = SpawnQueryEngine.ClampToSupportedTier(sk.Template, CardTier.Gold);
                if (clampedGold > sk.Tier)
                {
                    sk.SetTier(clampedGold, isTemporary: false);
                    mutated = true;
                }
            }
        }

        if (rules.ShopHighTierBonusPct > 1e-3)
        {
            double upgradeProb = Math.Clamp(rules.ShopHighTierBonusPct / 100.0, 0.0, 1.0);
            foreach (var card in p2Core.Hand.Cards.Concat(p2Core.Skills))
            {
                if (card.Tier >= CardTier.Diamond || card.Tier == CardTier.Legendary) continue;
                if (aiRuleRng.NextDouble() < upgradeProb)
                {
                    var nextTier = SpawnQueryEngine.ClampToSupportedTier(card.Template, card.Tier + 1);
                    if (nextTier > card.Tier)
                    {
                        card.SetTier(nextTier, isTemporary: false);
                        mutated = true;
                    }
                }
            }
        }

        if (rules.HasMutator(MutatorCatalog.AllEnchanted))
        {
            int p2MaxSlots = Math.Max(1, p2Core.MaxEnchantmentSlots);
            foreach (var item in p2Core.Hand.Cards)
            {
                if (!string.IsNullOrWhiteSpace(item.Enchantment)) continue;
                string? pickEnch = ShopEngine.PickRandomLegalEnchantment(item.Template, aiRuleRng);
                if (string.IsNullOrWhiteSpace(pickEnch)) continue;
                item.TryApplyEnchantmentUnified(pickEnch, DurationTarget.Permanent, p2MaxSlots, preventOverride: false);
                mutated = true;
            }
        }

        if (mutated)
        {
            p2Core.PrepareForCombat();
        }
    }

    private void LogBoardAudit(
        string opName,
        string? cardId,
        string? templateId,
        string? fromLoc,
        string? toLoc,
        string? rejectReason = null)
    {
        string maskBits = Convert.ToString(_run.UnlockedSlots & 0x3FF, 2).PadLeft(10, '0');
        string line =
            $"[BoardAudit] op={opName} state={_run.State} card={cardId ?? "-"} tpl={templateId ?? "-"} " +
            $"from={fromLoc ?? "-"} to={toLoc ?? "-"} unlockMask=0x{_run.UnlockedSlots:X3}({maskBits}) " +
            $"hand={_run.HandGrid.FormatOccupancyDiagram()} stash={_run.StashGrid.FormatOccupancyDiagram()}" +
            (string.IsNullOrEmpty(rejectReason) ? "" : $" reject={rejectReason}");
        if (_boardAuditLogs.Count >= 128)
            _boardAuditLogs.RemoveAt(0);
        _boardAuditLogs.Add(line);
        if (BoardAuditConsoleEnabled || !string.IsNullOrEmpty(rejectReason))
            Console.WriteLine(line);
    }

    // ── Wave 3 Batch 3B 协议、触发器、状态机与挑战收口辅助方法 ───────────────────

    /// <summary>
    /// P1-31：恢复构造尾部执行的无副作用局外光环重算：
    /// 仅重建 CoreCard.AuraAdd/AuraMult/AuraTags、PlayerAuraAdd/Mult、有效属性与 LastOutOfCombatAuraTargets，
    /// 绝不发射 GameSimEvent、绝不修改 PermanentAdd/PermanentMult，且刷新 RerollCost。
    /// </summary>
    private void RecalculateAurasSilentlyOnResume()
    {
        try
        {
            _shop.RestoreActiveShelfDiscountsFromRun();
            var p1 = BuildCorePlayerFromRun();
            var selCards = CollectSelectionCoreCards();
            IReadOnlyList<CardInstance>? externalAuras = _run.CurrentEncounterCoreCard != null
                ? new[] { _run.CurrentEncounterCoreCard }
                : null;
            IReadOnlyList<AuraEngine.AuraEffectTargetsSnapshot>? snaps = null;
            AuraEngine.RecalculateAuras(
                p1,
                p2: null,
                scope: RuleScope.OutOfCombat,
                day: (int)_run.Day,
                hour: (int)_run.Hour,
                repo: _repo,
                selectionCards: selCards.Count > 0 ? selCards : null,
                onAuraSnapshot: s => snaps = s,
                externalAuraCards: externalAuras,
                currentEncounterId: _run.CurrentEncounterId);

            SyncTrackedPlayerTempModifiersFromCore(p1);
            SyncEffectivePlayerAttributesFromCore(p1);
            _shop.RefreshEffectiveRerollCost();

            // 静默填充初始光环目标快照，使恢复后的首次移卡也能准确比对出退活（RemovedFrom）集合
            _run.LastOutOfCombatAuraTargets.Clear();
            if (snaps != null)
            {
                foreach (var snap in snaps)
                {
                    if (string.IsNullOrEmpty(snap.SourceCardInstanceId) || string.IsNullOrEmpty(snap.AuraId)) continue;
                    string key = snap.SourceCardInstanceId + "|" + snap.AuraId;
                    if (!_run.LastOutOfCombatAuraTargets.TryGetValue(key, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        _run.LastOutOfCombatAuraTargets[key] = set;
                    }
                    foreach (string cid in snap.TargetCardInstanceIds)
                        if (!string.IsNullOrEmpty(cid)) set.Add("C:" + cid);
                    foreach (string pid in snap.TargetPlayerIds)
                        if (!string.IsNullOrEmpty(pid)) set.Add("P:" + pid);
                }
            }

            // 静默刷新表现属性（丢弃事件列表，仅同步 CoreCard 光环层至 CardEntry.Attributes）
            _ = _run.SyncAllEntriesFromCoreCardsAndDiff(_repo.GameMode.StandardPrices, emitSyntheticRefreshEvent: false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RunEngine][WARN] RecalculateAurasSilentlyOnResume skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// P1-10：消费 CombatResult.TemporaryTransforms，在 DespawnMessage 发射 GameSimEventCardTransformReverted
    /// 并标记原卡纳入同步，修复客户端战中临时变形卡（如变废品/魔化）战后无法还原展示的问题。
    /// </summary>
    /// <summary>
    /// 将单场战斗产生的战时临时变形全部折回根原卡并清理全部中间/终态变形产物（含敌方战中变形），
    /// 供战后收尾与回归单测直接验证零泄漏不变量。
    /// </summary>
    public void ApplyPostCombatTemporaryTransformReverts(
        IReadOnlyList<CombatTemporaryTransformRecord> records,
        List<IGameSimEvent> despawnEvents,
        HashSet<string> dirtyCardIds)
        => EmitPostCombatTemporaryTransformReverts(records, despawnEvents, dirtyCardIds);

    private void EmitPostCombatTemporaryTransformReverts(
        IReadOnlyList<CombatTemporaryTransformRecord>? records,
        List<IGameSimEvent> despawnEvents,
        HashSet<string> dirtyCardIds)
        => EmitPostCombatTemporaryTransformRevertsWithOwner(records, despawnEvents, dirtyCardIds, selfSimPlayerId: "player", stripSimIdPrefix: null);

    private static bool IsCombatTemporaryPhantomCard(CardInstance? card)
        => card != null && (card.IsCombatTemporary
            || (!string.IsNullOrEmpty(card.InstanceId)
                && card.InstanceId.StartsWith("hex_phantom_", StringComparison.OrdinalIgnoreCase)));

    private static void RemoveCombatTemporaryCardsFromPlayerCore(PlayerState? core)
    {
        if (core == null) return;
        var handTemps = core.Hand.Cards.Where(IsCombatTemporaryPhantomCard).ToList();
        foreach (var temp in handTemps)
            core.Hand.Remove(temp);
        var stashTemps = core.Stash.Cards.Where(IsCombatTemporaryPhantomCard).ToList();
        foreach (var temp in stashTemps)
            core.Stash.Remove(temp);
    }

    private void EmitPostCombatTemporaryTransformRevertsWithOwner(
        IReadOnlyList<CombatTemporaryTransformRecord>? records,
        List<IGameSimEvent> despawnEvents,
        HashSet<string> dirtyCardIds,
        string selfSimPlayerId,
        string? stripSimIdPrefix)
    {
        if (records == null || records.Count == 0) return;

        var selfRecords = new List<CombatTemporaryTransformRecord>();
        var emittedDisposedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ev in despawnEvents)
        {
            if (ev is GameSimEventCardDisposed disp && !string.IsNullOrEmpty(disp.InstanceId))
                emittedDisposedIds.Add(disp.InstanceId);
        }

        // 1. 敌方战中临时变形产物同样必须在 DespawnMessage 显式释放，杜绝中间体残留于客户端 Data.Entities
        foreach (var rec in records)
        {
            if (rec == null || string.IsNullOrEmpty(rec.OriginalCardInstanceId))
                continue;
            if (!string.Equals(rec.OwnerPlayerId, selfSimPlayerId, StringComparison.OrdinalIgnoreCase))
            {
                if (rec.TransformedInstanceIds != null)
                {
                    foreach (string oppTransId in rec.TransformedInstanceIds)
                    {
                        if (string.IsNullOrWhiteSpace(oppTransId) || _run.Cards.ContainsKey(oppTransId))
                            continue;
                        if (emittedDisposedIds.Add(oppTransId))
                            despawnEvents.Add(new GameSimEventCardDisposed(oppTransId, ECardDisposalReason.Cleared));
                    }
                }
                continue;
            }
            selfRecords.Add(rec);
        }

        if (selfRecords.Count == 0) return;

        // 2. BUG-D5MK 核心根治：对玩家侧链式临时变形（如 Mak 回收桶 P0 -> P1 -> P2 -> P3）沿父链折叠归并至根原卡 P0，
        //    将整条链的全部中间与终态产物 [P1, P2, P3] 一并放进单条 GameSimEventCardTransformReverted，彻底杜绝后续跳步泄漏！
        var parentByProduct = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rec in selfRecords)
        {
            if (rec.TransformedInstanceIds == null) continue;
            foreach (string tid in rec.TransformedInstanceIds)
            {
                if (!string.IsNullOrWhiteSpace(tid) && !string.Equals(tid, rec.OriginalCardInstanceId, StringComparison.Ordinal))
                    parentByProduct.TryAdd(tid, rec.OriginalCardInstanceId);
            }
        }

        string ResolveChainRootId(string origId)
        {
            string cur = origId;
            var visited = new HashSet<string>(StringComparer.Ordinal) { cur };
            for (int hops = 0; hops < 64; hops++)
            {
                if (!parentByProduct.TryGetValue(cur, out string? parent) || string.IsNullOrEmpty(parent))
                    break;
                if (!visited.Add(parent))
                    break;
                cur = parent;
            }
            return cur;
        }

        var rootOrder = new List<string>();
        var groupedByRoot = new Dictionary<string, (CombatTemporaryTransformRecord FirstRecord, List<string> TransformedIds, HashSet<string> SeenIds)>(StringComparer.Ordinal);
        foreach (var rec in selfRecords)
        {
            string rootId = ResolveChainRootId(rec.OriginalCardInstanceId);
            if (!groupedByRoot.TryGetValue(rootId, out var group))
            {
                group = (rec, new List<string>(), new HashSet<string>(StringComparer.Ordinal));
                groupedByRoot[rootId] = group;
                rootOrder.Add(rootId);
            }
            if (rec.TransformedInstanceIds != null)
            {
                foreach (string tid in rec.TransformedInstanceIds)
                {
                    if (!string.IsNullOrWhiteSpace(tid) && group.SeenIds.Add(tid))
                        group.TransformedIds.Add(tid);
                }
            }
        }

        foreach (string rootOrigId in rootOrder)
        {
            var (rec, transformedIds, _) = groupedByRoot[rootOrigId];
            string localOrigId = !string.IsNullOrEmpty(stripSimIdPrefix) &&
                rootOrigId.StartsWith(stripSimIdPrefix, StringComparison.Ordinal)
                ? rootOrigId[stripSimIdPrefix.Length..]
                : rootOrigId;

            if (!_run.Cards.TryGetValue(localOrigId, out var origEntry))
            {
                // P0-03 双保险反查：按 CoreCard.InstanceId 反查真实 CardEntry，彻底消除 UUID 割裂导致的查空与错 ID 透传
                origEntry = _run.Cards.Values.FirstOrDefault(c =>
                    c.CoreCard != null &&
                    string.Equals(c.CoreCard.InstanceId, localOrigId, StringComparison.Ordinal));
                if (origEntry == null && rec.OriginalSlot is >= 0 and <= 9 && !string.IsNullOrEmpty(rec.OriginalTemplateId))
                {
                    EInventorySection? origSec = ParseSection(rec.OriginalSection);
                    EContainerSocketId origSock = (EContainerSocketId)rec.OriginalSlot;
                    origEntry = _run.Cards.Values.FirstOrDefault(c =>
                        c.Owner == ECombatantId.Player &&
                        c.Section == origSec &&
                        c.Socket == origSock &&
                        string.Equals(RunState.ResolveCoreTemplateId(c), rec.OriginalTemplateId, StringComparison.OrdinalIgnoreCase));
                }
            }

            if (origEntry == null)
            {
                // P0-03 & BUG-D5MK：即便根原卡已不在 _run.Cards，仍必须显式销毁其全部变形产物，严禁孤儿实体滞留客户端 Data.Entities
                Console.WriteLine($"[RunEngine][WARN] EmitPostCombatTemporaryTransformRevertsWithOwner disposed unresolved chain root id={localOrigId}, tpl={rec.OriginalTemplateId}, products={transformedIds.Count}");
                foreach (string tid in transformedIds)
                {
                    if (!_run.Cards.ContainsKey(tid) && emittedDisposedIds.Add(tid))
                        despawnEvents.Add(new GameSimEventCardDisposed(tid, ECardDisposalReason.Cleared));
                }
                continue;
            }

            ECardType cardType = origEntry.Type;
            string wireTplId = origEntry.TemplateId.ToString();
            EInventorySection? section = origEntry.Section ?? ParseSection(rec.OriginalSection);
            EContainerSocketId? socket = origEntry.Socket
                ?? (rec.OriginalSlot is >= 0 and <= 9 ? (EContainerSocketId)rec.OriginalSlot : null);

            var origTransform = new SimEventCardTransformation(
                origEntry.InstanceId,
                wireTplId,
                cardType,
                ECombatantId.Player,
                section,
                socket);

            despawnEvents.Add(new GameSimEventCardTransformReverted(origTransform, transformedIds));
            dirtyCardIds.Add(origEntry.InstanceId);
        }
    }

    /// <summary>
    /// BUG-D5MK 终极零泄漏对账网：扫描本次 <see cref="CombatSim"/> 全帧向客户端下发过的全部战中变形产物（含定时未到期变形、
    /// 多跳链式变形与敌方变形），凡未留存于 <c>_run.Cards</c> 且未被任何 <c>CardDisposed</c> 或 <c>CardTransformReverted</c> 覆盖的实例，
    /// 统一补发 <c>GameSimEventCardDisposed(Cleared)</c>，确保客户端 <c>Data.Entities</c> 战后零残留无主卡。
    /// </summary>
    private void DisposeUnreclaimedCombatRuntimeCards(CombatSim? combatSim, List<IGameSimEvent> despawnEvents)
    {
        if (combatSim?.Frames == null || combatSim.Frames.Count == 0)
            return;

        var coveredIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < despawnEvents.Count; i++)
        {
            switch (despawnEvents[i])
            {
                case GameSimEventCardDisposed disp when !string.IsNullOrEmpty(disp.InstanceId):
                    coveredIds.Add(disp.InstanceId);
                    break;
                case GameSimEventCardTransformReverted rev when rev.TransformedCardInstanceIds != null:
                    for (int j = 0; j < rev.TransformedCardInstanceIds.Count; j++)
                    {
                        string tid = rev.TransformedCardInstanceIds[j];
                        if (!string.IsNullOrEmpty(tid))
                            coveredIds.Add(tid);
                    }
                    break;
            }
        }

        for (int f = 0; f < combatSim.Frames.Count; f++)
        {
            var frameEvents = combatSim.Frames[f]?.Events;
            if (frameEvents == null || frameEvents.Count == 0)
                continue;
            for (int e = 0; e < frameEvents.Count; e++)
            {
                if (frameEvents[e] is not CombatSimEventCardTransformed tfEv || tfEv.TransformedCards == null)
                    continue;
                for (int k = 0; k < tfEv.TransformedCards.Count; k++)
                {
                    string prodId = tfEv.TransformedCards[k].InstanceId;
                    if (string.IsNullOrWhiteSpace(prodId) || _run.Cards.ContainsKey(prodId))
                        continue;
                    if (coveredIds.Add(prodId))
                        despawnEvents.Add(new GameSimEventCardDisposed(prodId, ECardDisposalReason.Cleared));
                }
            }
        }
    }

    /// <summary>
    /// #92：战后还原战斗中发生的 UntilEndOfCombat 临时附魔（含敌方灵能扩散/实验车库施加的新增 null->B 与覆写 A->B），
    /// 发射官方原生 GameSimEventCardEnchanted(IsReverted=true) 彻底清理客户端附魔文字与卡面 Shader 光效且跳过 3 秒附魔动画。
    /// 仅消费当前玩家侧记录，按需剥离同步 PvP canonicalP2 的 "opp_" 前缀，并跳过本次已在 ApplyPostCombatPermanentSync 产生新永久附魔的卡。
    /// </summary>
    public void EmitPostCombatTemporaryEnchantmentRevertsWithOwner(
        IReadOnlyList<CombatTemporaryEnchantmentRecord>? records,
        List<IGameSimEvent> despawnEvents,
        HashSet<string> dirtyCardIds,
        string selfSimPlayerId,
        string? stripSimIdPrefix)
    {
        if (records == null || records.Count == 0) return;

        HashSet<string>? permanentlyEnchantedIds = null;
        for (int i = 0; i < despawnEvents.Count; i++)
        {
            if (despawnEvents[i] is GameSimEventCardEnchanted enchEv &&
                !enchEv.IsReverted &&
                !string.IsNullOrEmpty(enchEv.InstanceId))
            {
                permanentlyEnchantedIds ??= new HashSet<string>(StringComparer.Ordinal);
                permanentlyEnchantedIds.Add(enchEv.InstanceId);
            }
        }

        var emittedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rec in records)
        {
            if (rec == null || string.IsNullOrEmpty(rec.CardInstanceId))
                continue;
            if (!string.Equals(rec.OwnerPlayerId, selfSimPlayerId, StringComparison.OrdinalIgnoreCase))
                continue;

            string localId = !string.IsNullOrEmpty(stripSimIdPrefix) &&
                rec.CardInstanceId.StartsWith(stripSimIdPrefix, StringComparison.Ordinal)
                ? rec.CardInstanceId[stripSimIdPrefix.Length..]
                : rec.CardInstanceId;

            if (!_run.Cards.TryGetValue(localId, out var origEntry))
            {
                origEntry = _run.Cards.Values.FirstOrDefault(c =>
                    c.CoreCard != null &&
                    string.Equals(c.CoreCard.InstanceId, localId, StringComparison.Ordinal));
            }
            if (origEntry == null || origEntry.Owner != ECombatantId.Player)
                continue;
            if (!emittedIds.Add(origEntry.InstanceId))
                continue;
            if (permanentlyEnchantedIds != null && permanentlyEnchantedIds.Contains(origEntry.InstanceId))
                continue;

            // B044 + Layer 1B：通过中枢失效回放附魔缓存，强制本次 SimUpdateCard 显式下发原永久附魔，消除业务层裸改附魔字段
            EnchantmentConvergenceHub.InvalidateWireEnchantmentCache(origEntry);
            despawnEvents.Add(new GameSimEventCardEnchanted
            {
                InstanceId = origEntry.InstanceId,
                EnchantmentType = origEntry.Enchantment,
                IsReverted = true,
            });
            dirtyCardIds.Add(origEntry.InstanceId);
        }
    }

    /// <summary>
    /// P1-36：PvE 胜利同时触发 Fates 复活时，将本场野怪胜利战利品预生成并压入 SuspendedStates，
    /// 让玩家先完成 Fates 复活，退出 Fates 后自动弹栈恢复并重签战利品卡，避免两者丢弃其一。
    /// </summary>
    private void SuspendMonsterVictoryLootForFates(CardPool.CardTemplate? encTpl, PlayerState p1Core)
    {
        string? monsterEncId = _run.CurrentEncounterId;
        string? prevParentId = _run.ParentEncounterTemplateId;
        string? prevActiveId = _run.ActiveEncounterCardInstanceId;
        RunState.CardEntry? prevActiveCard = !string.IsNullOrEmpty(prevActiveId)
            ? _run.Cards.GetValueOrDefault(prevActiveId)
            : null;

        var activeProtected = DetachActiveEncounterCardForShelfOp();
        _ = _shop.DealMonsterVictoryLoot(
            encTpl,
            _lastCombatMonster,
            p1Core,
            chooseOne: _run.CustomRules.MonsterLootChooseOne);
        RestoreActiveEncounterCardAfterShelfOp(activeProtected);

        if (_run.State == ERunState.Loot && _run.SelectionSet.Count > 0)
        {
            var lootSnap = new SuspendedStateSnapshot
            {
                State = ERunState.Loot,
                CurrentEncounterId = monsterEncId,
                ParentEncounterTemplateId = prevParentId,
                ActiveEncounterCardInstanceId = prevActiveId,
                ActiveEncounterCard = prevActiveCard,
                CurrentBoardId = _run.CurrentBoardId,
                SelectionSet = new List<string>(_run.SelectionSet),
                SelectionRules = RunState.CloneRules(_run.SelectionRules),
                RerollCost = _run.RerollCost,
                BaseRerollCost = _run.BaseRerollCost,
                RerollsRemaining = _run.RerollsRemaining,
                SelectionsMadeInCurrentContext = 0,
                CurrentMaxSelections = _run.CurrentMaxSelections,
                PendingEncounterExitXp = 0,
                MonsterLootPageIndex = _run.MonsterLootPageIndex,
            };
            foreach (var kv in _run.ActiveShelfDiscounts)
                lootSnap.ActiveShelfDiscounts[kv.Key] = kv.Value;
            foreach (var kv in _run.ActiveShelfOriginalPrices)
                lootSnap.ActiveShelfOriginalPrices[kv.Key] = kv.Value;
            foreach (var page in _run.MonsterLootPages)
                lootSnap.MonsterLootPages.Add(new List<RunState.MonsterLootPageItemState>(page));

            foreach (string selId in _run.SelectionSet)
            {
                if (string.Equals(selId, prevActiveId, StringComparison.Ordinal)) continue;
                if (_run.Cards.TryGetValue(selId, out var cand) && cand.Owner == null)
                    lootSnap.SuspendedCards.Add(cand);
            }

            _run.SuspendedStates.Push(lootSnap);
        }

        // 清空战利品临时货架，为即将进入的 Fates 腾出干净现场
        _shop.ClearShelf();
        _run.ActiveEncounterCardInstanceId = null;
        _run.ParentEncounterTemplateId = null;
    }

    /// <summary>
    /// 夺舍镜像（MirrorLootEnabled）：从 PvP 对手盘面（手牌物品 + 技能）提取合法可收集战利品模板，
    /// 自动排除虚拟海克斯载体、幻镜复刻瞬态幻影与空图/调试系统卡。
    /// </summary>
    private BazaarServer.Data.MonsterTemplate? BuildMirrorLootTemplate(PlayerState? oppCore, string? opponentName)
    {
        if (oppCore == null) return null;

        var items = new List<BazaarServer.Data.MonsterTemplate.MonsterItem>();
        var skills = new List<BazaarServer.Data.MonsterTemplate.MonsterItem>();

        foreach (var card in oppCore.Hand.Cards)
        {
            if (card?.Template == null || string.IsNullOrWhiteSpace(card.Template.Id)) continue;
            if (!string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(card.InstanceId) && card.InstanceId.StartsWith("hex_phantom_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(card.Template.Id, out _))
                continue;

            var poolTpl = _pool.GetIfAssetValid(card.Template.Id);
            if (poolTpl == null || !_pool.IsPlayerSpawnable(poolTpl, allowGuidOnly: true))
                continue;

            string? primaryEnch = !string.IsNullOrWhiteSpace(card.Enchantment) && !ShopEngine.IsDeprecatedEnchantmentName(card.Enchantment)
                ? card.Enchantment
                : null;
            var attrs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (card.IsTiny && card.Template.CardSize != CardSize.Small)
                attrs["Tiny"] = 1;

            items.Add(new BazaarServer.Data.MonsterTemplate.MonsterItem
            {
                SocketId = $"Socket_{Math.Clamp(card.StartSlot, 0, 9)}",
                TemplateId = card.Template.Id,
                Tier = card.Tier.ToString(),
                EnchantmentType = primaryEnch ?? string.Empty,
                Attributes = attrs,
            });
        }

        foreach (var skill in oppCore.Skills)
        {
            if (skill?.Template == null || string.IsNullOrWhiteSpace(skill.Template.Id)) continue;
            if (!string.Equals(skill.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase)) continue;
            if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(skill.Template.Id, out _))
                continue;
            if (MonsterPool.IsBlockedDebugOrBlankArtSkill(skill.Template))
                continue;

            var poolTpl = _pool.GetIfAssetValid(skill.Template.Id);
            if (poolTpl == null || !_pool.IsPlayerSpawnable(poolTpl, allowGuidOnly: true))
                continue;

            skills.Add(new BazaarServer.Data.MonsterTemplate.MonsterItem
            {
                SocketId = string.Empty,
                TemplateId = skill.Template.Id,
                Tier = skill.Tier.ToString(),
                EnchantmentType = string.Empty,
                Attributes = new Dictionary<string, int>(),
            });
        }

        if (items.Count == 0 && skills.Count == 0)
            return null;

        return new BazaarServer.Data.MonsterTemplate
        {
            Id = $"mirror_loot_d{_run.Day}",
            InternalName = string.IsNullOrWhiteSpace(opponentName) ? "Mirror Opponent" : opponentName!,
            HealthMax = Math.Max(1, oppCore.HealthMax),
            Level = Math.Max(1, oppCore.Level),
            Items = items,
            Skills = skills,
        };
    }

    /// <summary>
    /// 若 PvP 胜利同时因濒死触发 Fates 复活且开启夺舍镜像，先把夺舍战利品压入 SuspendedStates 并标记 PendingAdvanceDayAfterMirrorLoot，
    /// 让玩家先完成 Fates 复活，退出 Fates 后自动弹栈领取夺舍战利品再推进天次（二者皆不丢失）。
    /// </summary>
    private void SuspendMirrorVictoryLootForFates(BazaarServer.Data.MonsterTemplate mirrorLootTemplate, PlayerState p1Core)
    {
        _run.CurrentEncounterId = null;
        _run.ParentEncounterTemplateId = null;
        _ = _shop.DealMonsterVictoryLoot(
            combatEncounterTpl: null,
            mirrorLootTemplate,
            p1Core,
            chooseOne: _run.CustomRules.MonsterLootChooseOne);

        if (_run.State == ERunState.Loot && _run.SelectionSet.Count > 0)
        {
            if (!_run.SelectionRules.CanExit)
            {
                var safeLootRules = RunState.CloneRules(_run.SelectionRules);
                safeLootRules.CanExit = true;
                _run.SelectionRules = safeLootRules;
            }
            _run.PendingAdvanceDayAfterMirrorLoot = true;

            var lootSnap = new SuspendedStateSnapshot
            {
                State = ERunState.Loot,
                CurrentEncounterId = null,
                ParentEncounterTemplateId = null,
                ActiveEncounterCardInstanceId = null,
                ActiveEncounterCard = null,
                CurrentBoardId = _run.CurrentBoardId,
                SelectionSet = new List<string>(_run.SelectionSet),
                SelectionRules = RunState.CloneRules(_run.SelectionRules),
                RerollCost = _run.RerollCost,
                BaseRerollCost = _run.BaseRerollCost,
                RerollsRemaining = _run.RerollsRemaining,
                SelectionsMadeInCurrentContext = 0,
                CurrentMaxSelections = _run.CurrentMaxSelections,
                PendingEncounterExitXp = 0,
                MonsterLootPageIndex = _run.MonsterLootPageIndex,
            };
            foreach (var kv in _run.ActiveShelfDiscounts)
                lootSnap.ActiveShelfDiscounts[kv.Key] = kv.Value;
            foreach (var kv in _run.ActiveShelfOriginalPrices)
                lootSnap.ActiveShelfOriginalPrices[kv.Key] = kv.Value;
            foreach (var page in _run.MonsterLootPages)
                lootSnap.MonsterLootPages.Add(new List<RunState.MonsterLootPageItemState>(page));

            foreach (string selId in _run.SelectionSet)
            {
                if (_run.Cards.TryGetValue(selId, out var cand) && cand.Owner == null)
                    lootSnap.SuspendedCards.Add(cand);
            }

            _run.SuspendedStates.Push(lootSnap);
        }

        _shop.ClearShelf();
        _run.ActiveEncounterCardInstanceId = null;
        _run.ParentEncounterTemplateId = null;
    }

    /// <summary>
    /// P1-16：统一的局外金币变更入口，维护 Custom_3 追踪并在重入守卫下驱动 TTriggerOnPlayerAttributeChanged("Gold")。
    /// </summary>
    private void MutatePlayerGold(int delta, List<IGameSimEvent> events, bool trackCustom3OnGain = true)
    {
        if (delta == 0) return;
        int prevGold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int nextGold;
        if (delta > 0 && trackCustom3OnGain)
        {
            _run.AddPlayerGold(delta);
            nextGold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        }
        else
        {
            nextGold = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.Gold, delta, minBase: 0);
        }

        if (nextGold != prevGold)
        {
            DispatchPlayerAttributeChanged("Gold", prevGold, nextGold, events);
        }
    }

    /// <summary>
    /// P1-16：统一的局外最大生命变更入口，维护 Health 合法边界并在重入守卫下驱动 TTriggerOnPlayerAttributeChanged("HealthMax")。
    /// </summary>
    private void MutatePlayerHealthMax(int delta, List<IGameSimEvent> events, bool clampHealth = true)
    {
        if (delta == 0) return;
        int prevMax = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, _mode.StartingHealth);
        int nextMax = _run.AdjustBasePlayerAttribute(EPlayerAttributeType.HealthMax, delta, minBase: 1);
        if (clampHealth)
        {
            // P2-03：统一收敛为 SetBasePlayerAttribute，确保 BasePlayerAttributes["Health"] 同步更新
            int curHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, nextMax);
            int targetHp = delta > 0
                ? Math.Min(nextMax, curHp + delta)
                : Math.Min(curHp, nextMax);
            _run.SetBasePlayerAttribute(EPlayerAttributeType.Health, targetHp);
        }

        if (nextMax != prevMax)
        {
            DispatchPlayerAttributeChanged("HealthMax", prevMax, nextMax, events);
        }
    }

    /// <summary>
    /// P1-16：带最大重入深度守卫（上限 4）的玩家属性变化触发器派发（驱动 Bootstraps / Healthy Tip / Tea Set / Hammock 等）。
    /// </summary>
    private void DispatchPlayerAttributeChanged(
        string attributeName,
        int prevValue,
        int curValue,
        List<IGameSimEvent> events)
    {
        if (prevValue == curValue) return;
        if (_attrChangeDispatchDepth >= 4) return;
        if (!HasAnyPlayerAttributeChangedTrigger(attributeName, prevValue, curValue)) return;

        _attrChangeDispatchDepth++;
        try
        {
            var ps = BuildCorePlayerFromRun();
            var batch = OutOfCombatController.OnPlayerAttributeChanged(
                ps,
                attributeName,
                prevValue,
                curValue,
                _repo,
                _rng,
                currentEncounterId: _run.CurrentEncounterId,
                activeEncounterCard: _run.CurrentEncounterCoreCard,
                captureAuraSnapshots: _run.SelectionSet.Count == 0);

            if (batch.PlayerAttributeChanges.Count > 0 ||
                batch.SpawnedCards.Count > 0 ||
                batch.RemovedCards.Count > 0 ||
                batch.TransformedCards.Count > 0 ||
                batch.UpgradedCards.Count > 0 ||
                batch.EnchantedCards.Count > 0 ||
                batch.CardAttributeChanges.Count > 0 ||
                batch.QuestLogs.Count > 0 ||
                batch.RerollRequests.Count > 0 ||
                batch.DealtSelectionRequests.Count > 0 ||
                batch.ExitSelectionRequested ||
                batch.TriggeredAbilityLogs.Count > 0)
            {
                ApplyOutOfCombatBatch(ps, batch, events, syncBoardDiffs: true);
            }
        }
        finally
        {
            _attrChangeDispatchDepth--;
        }
    }

    private bool HasAnyPlayerAttributeChangedTrigger(string attributeName, int prevValue, int curValue)
    {
        if (_run.CurrentEncounterCoreCard != null &&
            CardHasPlayerAttrChangedTrigger(_run.CurrentEncounterCoreCard, _run.CurrentEncounterCoreCard.Template, null, attributeName, prevValue, curValue))
        {
            return true;
        }

        foreach (var entry in _run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player) continue;
            var ci = entry.CoreCard;
            var tpl = ci?.Template ?? _repo.GetCard(RunState.ResolveCoreTemplateId(entry));
            if (CardHasPlayerAttrChangedTrigger(ci, tpl, entry.Enchantment, attributeName, prevValue, curValue))
                return true;
        }
        return false;
    }

    private static bool CardHasPlayerAttrChangedTrigger(
        CardInstance? ci,
        BazaarCore.Models.CardTemplate? tpl,
        EEnchantmentType? entryEnchantment,
        string attributeName,
        int prevValue,
        int curValue)
    {
        if (ci != null)
        {
            if (!ci.IsDestroyed && !ci.IsDisabled)
            {
                var abilities = ci.ActiveAbilities;
                for (int i = 0; i < abilities.Count; i++)
                {
                    var ab = abilities[i];
                    if (string.Equals(ab.WorksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase)) continue;
                    if (TriggerMatchesPlayerAttrChanged(ab.Trigger, attributeName, prevValue, curValue))
                        return true;
                }
            }
        }
        else if (tpl != null)
        {
            foreach (var ab in tpl.Abilities.Values)
            {
                if (string.Equals(ab.WorksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase)) continue;
                if (TriggerMatchesPlayerAttrChanged(ab.Trigger, attributeName, prevValue, curValue))
                    return true;
            }
            if (entryEnchantment.HasValue &&
                tpl.Enchantments.TryGetValue(entryEnchantment.Value.ToString(), out var enchData) &&
                enchData?.Abilities != null)
            {
                foreach (var ab in enchData.Abilities.Values)
                {
                    if (string.Equals(ab.WorksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase)) continue;
                    if (TriggerMatchesPlayerAttrChanged(ab.Trigger, attributeName, prevValue, curValue))
                        return true;
                }
            }
        }

        if (tpl?.Quests is { Count: > 0 } quests)
        {
            for (int q = 0; q < quests.Count; q++)
            {
                var entries = quests[q].Entries;
                for (int e = 0; e < entries.Count; e++)
                {
                    if (TriggerMatchesPlayerAttrChanged(entries[e].Trigger, attributeName, prevValue, curValue))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool TriggerMatchesPlayerAttrChanged(RuleNode? trigger, string attributeName, int prevValue, int curValue)
    {
        if (trigger == null) return false;
        if (string.Equals(trigger.Type, "TTriggerOnPlayerAttributeChanged", StringComparison.OrdinalIgnoreCase))
        {
            string? attrFilter = trigger.ResolveAttributeChangedFilter(isPlayer: true);
            if (!string.IsNullOrEmpty(attrFilter) && !string.Equals(attrFilter, attributeName, StringComparison.OrdinalIgnoreCase))
                return false;
            if (trigger.ChangeType == "Gain" && curValue <= prevValue) return false;
            if (trigger.ChangeType == "Loss" && curValue >= prevValue) return false;
            return true;
        }
        if (trigger.Triggers is { Count: > 0 } children)
        {
            for (int i = 0; i < children.Count; i++)
            {
                if (TriggerMatchesPlayerAttrChanged(children[i], attributeName, prevValue, curValue))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// P2-07：在局外技能/物品直接修改单卡属性或玩家非 PvP 声望、且事件流尚未包含对应光环刷新或 PlayerPrestigeChanged 时，
    /// 按需补发 <see cref="GameSimEventEffectExecuted"/> 对齐官方 ItemController / PrestigeBarController 刷新通道（绝不填充客户端 0 消费的 GameSim.VfxKeys）。
    /// </summary>
    private void EmitOutOfCombatEffectExecutedIfNeeded(OutOfCombatBatchResult batch, List<IGameSimEvent> events)
    {
        if (batch.CardAttributeChanges.Count == 0 && batch.PlayerAttributeChanges.Count == 0)
            return;

        if (batch.CardAttributeChanges.Count > 0)
        {
            var coveredCardIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ev in events)
            {
                if (ev is GameSimEventEffectAuraExecuted auraEv)
                {
                    if (auraEv.AppliedTo != null)
                    {
                        foreach (var t in auraEv.AppliedTo)
                            if (t is EffectTargetCard etc) coveredCardIds.Add(etc.Target.Value);
                    }
                    if (auraEv.RemovedFrom != null)
                    {
                        foreach (var t in auraEv.RemovedFrom)
                            if (t is EffectTargetCard etc) coveredCardIds.Add(etc.Target.Value);
                    }
                }
                else if (ev is GameSimEventEffectExecuted effEv && effEv.Target is EffectTargetCard etc2)
                {
                    coveredCardIds.Add(etc2.Target.Value);
                }
            }

            foreach (var ch in batch.CardAttributeChanges)
            {
                if (ch.Card == null) continue;
                var entry = FindEntryByCoreCard(ch.Card);
                if (entry == null || !_run.Cards.ContainsKey(entry.InstanceId)) continue;
                if (entry.Type != ECardType.Item) continue;
                if (!coveredCardIds.Add(entry.InstanceId)) continue;

                events.Add(new GameSimEventEffectExecuted
                {
                    ExecutionContextId = "ooc_" + entry.InstanceId,
                    EffectId = "ooc_card_modify",
                    ActionType = EActionCommandType.CardModifyAttribute,
                    Target = new EffectTargetCard { Target = new InstanceId(entry.InstanceId) },
                });
            }
        }

        bool hasPrestigeChange = batch.PlayerAttributeChanges.Any(c =>
            c.Attribute.Equals("Prestige", StringComparison.OrdinalIgnoreCase) && Math.Abs(c.Delta) > 1e-6);
        if (hasPrestigeChange &&
            _run.State != ERunState.PVPCombat &&
            !events.Any(e => e is GameSimEventPlayerPrestigeChanged) &&
            !events.Any(e => e is GameSimEventEffectExecuted ee && ee.Target is EffectTargetPlayer { Target: ECombatantId.Player }))
        {
            events.Add(new GameSimEventEffectExecuted
            {
                ExecutionContextId = "ooc_prestige",
                EffectId = "ooc_prestige_modify",
                ActionType = EActionCommandType.PlayerModifyAttribute,
                Target = new EffectTargetPlayer { Target = ECombatantId.Player },
            });
        }
    }

    private bool IsCurrentSelectionEncounterChoice()
    {
        if (_run.State != ERunState.Choice || _run.SelectionSet.Count == 0)
            return false;
        foreach (string sid in _run.SelectionSet)
        {
            if (!_run.Cards.TryGetValue(sid, out var entry))
                return false;
            if (entry.Type is not (ECardType.EventEncounter or ECardType.CombatEncounter or ECardType.PedestalEncounter or ECardType.PvpEncounter))
                return false;
        }
        return true;
    }

    private bool IsSuspendedSnapshotEncounterChoice(SuspendedStateSnapshot snap)
    {
        if (snap.State != ERunState.Choice)
            return false;
        if (snap.SuspendedCards.Count > 0)
        {
            return snap.SuspendedCards.All(c =>
                c.Type is ECardType.EventEncounter or ECardType.CombatEncounter or ECardType.PedestalEncounter or ECardType.PvpEncounter);
        }
        if (snap.SelectionSet.Count > 0)
        {
            return snap.SelectionSet.All(id =>
                _run.Cards.TryGetValue(id, out var ce) &&
                ce.Type is ECardType.EventEncounter or ECardType.CombatEncounter or ECardType.PedestalEncounter or ECardType.PvpEncounter);
        }
        return true;
    }

    private void RecordSuspendedChoiceEncountersAsOffered(SuspendedStateSnapshot snap)
    {
        void TryAdd(RunState.CardEntry? entry)
        {
            if (entry == null) return;
            if (entry.Type is not (ECardType.EventEncounter or ECardType.CombatEncounter or ECardType.PedestalEncounter))
                return;
            string tplId = string.IsNullOrWhiteSpace(entry.CustomCardId)
                ? entry.TemplateId.ToString()
                : entry.CustomCardId!;
            if (!string.IsNullOrWhiteSpace(tplId))
                _run.OfferedDayEncounterIds.Add(tplId);
        }

        if (snap.SuspendedCards.Count > 0)
        {
            foreach (var ce in snap.SuspendedCards)
                TryAdd(ce);
        }
        else
        {
            foreach (string id in snap.SelectionSet)
            {
                if (_run.Cards.TryGetValue(id, out var ce))
                    TryAdd(ce);
            }
        }
        _run.OfferedDayEncounterDay = _run.Day;
        _run.OfferedDayEncounterLastHour = _run.Hour;
    }

    /// <summary>
    /// P1-17：消费 OutOfCombatBatchResult 中由 TActionGameDealCards / TActionGameReroll（含 SpawnCount 透传）/ TActionExitSelection 产生的队列请求。
    /// </summary>
    private void ConsumeOutOfCombatBatchRequests(OutOfCombatBatchResult batch, List<IGameSimEvent> events)
    {
        if ((batch.RerollEntries.Count > 0 || batch.RerollRequests.Count > 0) && !_runEnded)
        {
            var rerollItems = batch.RerollEntries.Count > 0
                ? batch.RerollEntries
                : batch.RerollRequests.Select(t => (RerollType: t, SpawnCount: (int?)null)).ToList();

            foreach (var (rawType, spawnCount) in rerollItems)
            {
                string rerollType = string.IsNullOrWhiteSpace(rawType) ? "All" : rawType.Trim();
                if (rerollType.Equals("AllEncounters", StringComparison.OrdinalIgnoreCase))
                {
                    // #1594 护栏 + 重掷代币双态根治：
                    // 1) 当前已处于常规小时遭遇 Choice（非 Hour 6 PvP）：原位重抽遭遇并省略冗余 StateTransitioned(Choice->Choice)，
                    //    防止原版客户端 TransitionOutComponent 异步清场与 CardDealt 竞态锁门；
                    // 2) 当前处于非遭遇选择态（商店/奇遇/战利品/祭坛/升级/拾取物品货架/Hour 6 PvP）：不静默吞掉、绝不清空当前货架，
                    //    置 PendingRerollNextChoiceEncounters=true 延至下次返回/进入小时遭遇 Choice 自动重掷并清零。
                    if (IsCurrentSelectionEncounterChoice() && _run.Hour != (uint)_mode.HoursInADay)
                    {
                        _run.SelectionsMadeInCurrentContext = 0;
                        _run.PendingRerollNextChoiceEncounters = false;
                        events.AddRange(DealHourEncountersAndClearActiveCore(
                            spawnCountOverride: spawnCount,
                            omitStateTransition: true));
                    }
                    else
                    {
                        _run.PendingRerollNextChoiceEncounters = true;
                    }
                }
                else if (_run.State == ERunState.Encounter && !string.IsNullOrEmpty(_run.CurrentEncounterId))
                {
                    var prevWireReroll = _run.ResolveWireRerollFields();
                    var shelfEvents = DealEncounterShelfPreservingActiveEncounter(
                        _run.CurrentEncounterId,
                        isReroll: true,
                        playerState: BuildCorePlayerFromRun(),
                        ownedMaxTiers: _run.GetOwnedMaxTiers(),
                        spawnCountOverride: spawnCount);
                    NormalizeChildStepTransitionEvents(shelfEvents, _run.CurrentEncounterId);
                    events.AddRange(shelfEvents);
                    var nextWireReroll = _run.ResolveWireRerollFields();
                    if (nextWireReroll != prevWireReroll && (nextWireReroll.RerollCost.HasValue || prevWireReroll.RerollCost.HasValue))
                    {
                        events.Add(new GameSimEventRunRerollCostChanged(nextWireReroll.RerollCost ?? _run.RerollCost));
                    }
                }
            }
        }

        // W1-B P0-01 接缝：优先消费强类型 DealtSelectionPayloads（完整透传 SelectionContextRules），无载荷时向后兼容 DealtSelectionRequests
        if ((batch.DealtSelectionPayloads.Count > 0 || batch.DealtSelectionRequests.Count > 0) && !_runEnded)
        {
            var payloads = batch.DealtSelectionPayloads.Count > 0
                ? batch.DealtSelectionPayloads
                : batch.DealtSelectionRequests.Select(r => new DealtCardsPayload(r.Cards, r.SpawnMode, null, null)).ToList();

            foreach (var payload in payloads)
            {
                var dealtCards = payload.Cards;
                if (dealtCards == null || dealtCards.Count == 0) continue;
                bool replace = !string.Equals(payload.SpawnMode, "Add", StringComparison.OrdinalIgnoreCase);
                // 问题 6 修复：替换货架前先记下原最大选卡上限；清空后重置已选计数 SelectionsMadeInCurrentContext = 0，
                // 并在未下发新 SelectionContextRules 时保活最大选卡上限，防止退化为无限拿卡或误拒死锁
                int? prevMaxSelections = replace ? _shop.CurrentMaxSelections : null;
                if (replace)
                {
                    events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: true));
                    _run.SelectionsMadeInCurrentContext = 0;
                }

                if (payload.SelectionContextRules != null)
                {
                    var prevWireReroll = _run.ResolveWireRerollFields();
                    EncounterStepEngine.ApplySelectionRulesData(_run, _shop, payload.SelectionContextRules, defaultSingleFreeForReplace: replace);
                    var nextWireReroll = _run.ResolveWireRerollFields();
                    if (nextWireReroll != prevWireReroll && (nextWireReroll.RerollCost.HasValue || prevWireReroll.RerollCost.HasValue))
                    {
                        events.Add(new GameSimEventRunRerollCostChanged(nextWireReroll.RerollCost ?? _run.RerollCost));
                    }
                }
                else if (replace)
                {
                    int? keptMax = prevMaxSelections ?? (_run.SelectionRules.CanSelectMultiple
                        ? (_run.SelectionRules.SelectionIsFree ? dealtCards.Count : (int?)null)
                        : 1);
                    _shop.SetCurrentMaxSelections(keptMax);
                }

                foreach (var ci in dealtCards)
                {
                    var cardType = ShopEngine.ParseCardType(ci.Template.Type);
                    string prefix = ResolveSuspendedCardPrefix(cardType);
                    string instId = _shop.NewId(prefix);
                    Guid wireGuid = ResolveSafeWireGuid(ci.Template.Id, cardType);
                    // D2-P1-02 & D3-P1-10：仅真自定义 Mod 卡赋 CustomCardId 并递增 VisualBindingsRevision，纯原版/原位 Patch 恒为 null
                    string? customCardId = RunState.ResolveCustomCardId(ci.Template.Id, wireGuid, _pool.Get(ci.Template.Id));
                    EEnchantmentType? dealtEnch = null;
                    if (!string.IsNullOrEmpty(ci.Enchantment) &&
                        Enum.TryParse<EEnchantmentType>(ci.Enchantment, true, out var parsedDealtEnch))
                    {
                        dealtEnch = parsedDealtEnch;
                    }
                    if (cardType == ECardType.Item)
                    {
                        EnsureMetadataOverridesInitialized();
                        _run.MetadataOverrides?.ApplyToCard(ci);
                    }
                    // S-P2：货架发卡为物品时按 ci.EffectiveSize 落盘真实尺寸（完整兼容 Tiny 缩格等动态尺寸），避免客户端与服务端尺寸错配
                    ECardSize dealtWireSize = cardType == ECardType.Item
                        ? ci.EffectiveSize switch
                        {
                            CardSize.Large => ECardSize.Large,
                            CardSize.Medium => ECardSize.Medium,
                            _ => ECardSize.Small,
                        }
                        : ShopEngine.ParseSize(ci.Template.Size);
                    var entry = new RunState.CardEntry
                    {
                        InstanceId = instId,
                        TemplateId = wireGuid,
                        CustomCardId = customCardId,
                        Type = cardType,
                        Size = dealtWireSize,
                        Tier = RunState.MapCoreTier(ci.Tier),
                        Enchantment = dealtEnch,
                        Owner = null,
                        IsFreeCandidate = _run.SelectionRules.SelectionIsFree,
                        State = ECardState.Alive,
                    };
                    // P1-4 + Layer 1B：完整绑定对齐后的 CoreCard、登记多附魔侧带状态并回填模板元数据与全部卡牌属性
                    entry.BindAlignedCoreCard(ci);
                    EnchantmentConvergenceHub.RegisterEntryEnchantmentState(_run, entry);
                    RunState.PopulateMetaFromTemplate(entry, _pool.Get(ci.Template.Id), ci.Template);
                    _run.SyncEntryFromCoreCardAndDiff(entry, _repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
                    if (!string.IsNullOrWhiteSpace(customCardId))
                        _run.VisualBindingsRevision++;
                    if (cardType == ECardType.Skill)
                    {
                        int skBuy = _run.SelectionRules.SelectionIsFree
                            ? 0
                            : _repo.GameMode.StandardPrices.GetSkillBuyPrice(ci.Tier);
                        entry.Attributes[ECardAttributeType.BuyPrice] = skBuy;
                        entry.Attributes[ECardAttributeType.SellPrice] = _repo.GameMode.StandardPrices.GetSkillSellPrice(ci.Tier);
                    }
                    else if (cardType == ECardType.Item)
                    {
                        entry.Attributes[ECardAttributeType.BuyPrice] = _run.SelectionRules.SelectionIsFree
                            ? 0
                            : RunState.ComputeCardBuyPrice(entry, ci, _repo.GameMode.StandardPrices);
                        entry.Attributes[ECardAttributeType.SellPrice] = _run.ResolveAuthoritativeSellPrice(entry, _repo.GameMode.StandardPrices);
                    }
                    _run.Cards[instId] = entry;
                    _run.SelectionSet.Add(instId);
                    events.Add(new GameSimEventCardDealt(instId, entry.TemplateId.ToString(), entry.Type));
                }
            }
        }

        if (batch.ExitSelectionRequested && !_runEnded && _run.State is ERunState.Encounter or ERunState.Pedestal or ERunState.Loot)
        {
            _run.ClearActiveReplacementSet();
            ResetBoardOverrideIfNeeded(events);
            events.AddRange(ClearShelfPreservingActiveEncounter(preserveActiveEncounter: false));
            var exitOutcome = new Outcome();
            AdvanceAfterSubStateToEvents(exitOutcome.Events);
            events.AddRange(exitOutcome.Events);
        }
    }

    private static void InsertEventBeforeFirstStateTransition(List<IGameSimEvent> events, IGameSimEvent ev)
    {
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is GameSimEventStateTransitioned)
            {
                events.Insert(i, ev);
                return;
            }
        }
        events.Add(ev);
    }

    /// <summary>
    /// P1-40：彻底离开 LevelUpState 切回 Choice/Encounter 等非升级态时，
    /// 若本轮升级期间发生了手牌槽位解锁，在 StateTransitioned 之前补发一次幂等 GameSimEventSocketsUnlocked 驱动 CarpetController 展开地毯。
    /// </summary>
    private void EmitPostLevelUpSocketsUnlockedIfNeeded(ERunState exitingState, List<IGameSimEvent> events)
    {
        if (exitingState != ERunState.LevelUp || _run.State == ERunState.LevelUp)
            return;

        if (_run.LevelUpEntryUnlockedSlots is ushort beforeMask && beforeMask != _run.UnlockedSlots)
        {
            ushort addedMask = (ushort)(_run.UnlockedSlots & ~beforeMask);
            var newlyUnlocked = new HashSet<EContainerSocketId>();
            for (int i = 0; i < BoardGrid.Capacity; i++)
            {
                if ((addedMask & (1 << i)) != 0)
                    newlyUnlocked.Add((EContainerSocketId)i);
            }
            if (newlyUnlocked.Count > 0)
            {
                InsertEventBeforeFirstStateTransition(
                    events,
                    new GameSimEventSocketsUnlocked(newlyUnlocked, _run.UnlockedSlots, EInventorySection.Hand));
            }
        }
        _run.LevelUpEntryUnlockedSlots = null;
    }

    private static string ResolveSuspendedCardPrefix(ECardType type) => type switch
    {
        ECardType.Skill => "skl",
        ECardType.EncounterStep => "stp",
        ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter => "enc",
        ECardType.PvpEncounter => "pvp",
        _ => "itm",
    };

    /// <summary>
    /// P1-32：为弹栈恢复的非 Hour 6 候选卡重签全新 InstanceId 并完整复制其属性与 CoreCard 修饰层，
    /// 彻底规避客户端 DisposedCards 拒收已销毁旧 ID。
    /// </summary>
    private RunState.CardEntry CloneCardEntryWithNewInstanceId(RunState.CardEntry src, string newInstanceId)
    {
        CardInstance? clonedCore = null;
        if (src.CoreCard != null)
        {
            // W1-B P0-04 & P0-07 接缝：统一收口至 CardInstance.CloneNonCombatState，完整保留三层附魔/属性与挂起光环层
            var srcCore = src.CoreCard;
            clonedCore = srcCore.CloneNonCombatState(newInstanceId);
            if (srcCore.Tier != srcCore.PermanentTier)
                clonedCore.SetTier(srcCore.Tier, isTemporary: true);
            foreach (var kv in srcCore.AuraAdd) clonedCore.AuraAdd[kv.Key] = kv.Value;
            foreach (var kv in srcCore.AuraMult) clonedCore.AuraMult[kv.Key] = kv.Value;
            foreach (var tag in srcCore.AuraTags) clonedCore.AuraTags.Add(tag);
        }

        var copy = new RunState.CardEntry
        {
            InstanceId = newInstanceId,
            TemplateId = src.TemplateId,
            CustomCardId = src.CustomCardId,
            Type = src.Type,
            Size = src.Size,
            Tier = src.Tier,
            Enchantment = src.Enchantment,
            Owner = src.Owner,
            Socket = src.Socket,
            Section = src.Section,
            State = src.State,
            IsFreeCandidate = src.IsFreeCandidate,
            CoreCard = clonedCore,
        };
        copy.Heroes.UnionWith(src.Heroes);
        copy.Tags.UnionWith(src.Tags);
        copy.HiddenTags.UnionWith(src.HiddenTags);
        foreach (var kv in src.Attributes)
            copy.Attributes[kv.Key] = kv.Value;
        return copy;
    }

    private void RestoreSuspendedShelfDiscounts(
        Dictionary<string, int> suspendedDiscounts,
        Dictionary<string, int>? suspendedOriginalPrices,
        Dictionary<string, string> idRemap)
    {
        _run.ActiveShelfDiscounts.Clear();
        _run.ActiveShelfOriginalPrices.Clear();
        if (suspendedDiscounts != null)
        {
            foreach (var kv in suspendedDiscounts)
            {
                string key = idRemap.TryGetValue(kv.Key, out string? remapped) ? remapped : kv.Key;
                if (!string.IsNullOrWhiteSpace(key))
                    _run.ActiveShelfDiscounts[key] = kv.Value;
            }
        }
        if (suspendedOriginalPrices != null)
        {
            foreach (var kv in suspendedOriginalPrices)
            {
                string key = idRemap.TryGetValue(kv.Key, out string? remapped) ? remapped : kv.Key;
                if (!string.IsNullOrWhiteSpace(key))
                    _run.ActiveShelfOriginalPrices[key] = kv.Value;
            }
        }
        _shop.RestoreActiveShelfDiscountsFromRun();
    }

    /// <summary>
    /// P1-13：统一构造终局 CompleteRunResult：
    /// 1) 依据胜场与天数计算账号通行证 XP（不再错传局内角色当前等级残留经验），并真实写入 SQLite season_progress；
    /// 2) 锦标赛完赛时基于大厅成员实时名次填充 TournamentEndRunPayload。
    /// </summary>
    private CompleteRunResult BuildCompleteRunResult(bool isVictory, bool isConceded, int? victoriesOverride = null)
    {
        int wins = victoriesOverride ?? (int)_run.Victories;
        bool skipMetaRewards = _run.IsSandboxRun || _run.CustomRules.ShouldSkipCareerAndLeaderboard;
        int chests = skipMetaRewards ? 0 : ComputeRunChestCount(_run.PlayMode, wins, isConceded);
        int passXp = skipMetaRewards ? 0 : ComputeAccountPassXpEarned(wins, (int)_run.Day, isVictory, isConceded);

        if (passXp > 0)
        {
            try
            {
                Guid accId = ResolveRunAccountGuid();
                if (accId != Guid.Empty)
                {
                    int seasonId = TempoNetEndpoints.ActiveSeasonId > 0 ? TempoNetEndpoints.ActiveSeasonId : 1;
                    LastAwardedPassSeasonId = seasonId;
                    _db?.AddSeasonTrackExperience(accId, seasonId, passXp);
                }
            }
            catch { }
        }

        // 本地段位升降星结算：放行标准/排位及爽玩增强/极限肉鸽/海克斯/词条等非沙盒无作弊常规玩法（按 RunId 幂等，官方公平榜仍严格受 ShouldSkipOfficialLeaderboard 隔离）
        if (_accounts != null && !string.IsNullOrWhiteSpace(_run.AccountId) && IsEligibleForLocalRank(_run, isConceded))
        {
            try
            {
                var acc = _accounts.FindByAccountId(_run.AccountId);
                if (acc != null)
                {
                    _accounts.ApplyLocalRankForCompletedRun(acc, _run.RunId, wins);
                }
            }
            catch { }
        }

        return new CompleteRunResult
        {
            XpEarned = passXp,
            ChestCount = chests,
            TournamentEndRun = TryBuildTournamentEndRunPayload(isVictory),
        };
    }

    /// <summary>
    /// 判定本局自然完赛后是否参与「本地娱乐段位」升降星结算：
    /// - 严格排除主动放弃（isConceded）、沙盒实验室（SandboxLab）、竞技场测试局（arena_*）、固定对手剧本、手选开局装备/技能/事件及自定义魔改数值作弊局；
    /// - 正常放行经典官方、爽玩增强（EnhancedFun）、极限肉鸽（ExtremeRoguelike）、海克斯、肉鸽词条、Boss车轮战、全员迷你等所有常规非沙盒玩法；
    /// - 严禁影响官方公平排行榜写入门槛（后者继续独立走 CustomRules.ShouldSkipOfficialLeaderboard + hasGameplayMod）。
    /// </summary>
    public static bool IsEligibleForLocalRank(RunState run, bool isConceded)
    {
        if (run == null || isConceded)
            return false;
        if (run.IsSandboxRun)
            return false;
        if (!string.IsNullOrWhiteSpace(run.RunId)
            && run.RunId.StartsWith("arena_", StringComparison.OrdinalIgnoreCase))
            return false;

        var rules = run.CustomRules ?? new CustomRunRuleSet();
        if (rules.ShouldSkipCareerAndLeaderboard || rules.IsSandboxRun)
            return false;

        if (rules.GhostOpponentMode == EGhostOpponentMode.FixedLineup
            || rules.StartingItems is { Count: > 0 }
            || rules.StartingSkills is { Count: > 0 })
        {
            return false;
        }

        if (rules.SpecialModeId != ESpecialModeId.DailyChallenge)
        {
            // BUG-N02：取消对 PresetId == Custom 及官方奇遇的一刀切拦截，改为严格依据反作弊数值上限校验：
            // - PureOfficial 严格校验标准官方默认数值；
            // - EnhancedFun / ExtremeRoguelike 校验各自预设基线；
            // - Custom 校验不超过爽玩增强（EnhancedFun）的合法数值上限且未开启沙盒免单/无限免费刷新。
            if (rules.PresetId == EGameModePreset.PureOfficial)
            {
                if (rules.HasNonDefaultNumericStats())
                    return false;
            }
            else
            {
                var baselinePreset = rules.PresetId == EGameModePreset.Custom
                    ? EGameModePreset.EnhancedFun
                    : rules.PresetId;
                var presetBaseline = PresetCatalog.Create(baselinePreset, rules.SpecialModeId);
                if (rules.StartingGold > presetBaseline.StartingGold
                    || rules.StartingIncome > presetBaseline.StartingIncome
                    || rules.StartingExperience > presetBaseline.StartingExperience
                    || rules.StartingPrestige > presetBaseline.StartingPrestige
                    || rules.StartingHealth > presetBaseline.StartingHealth
                    || rules.ShopPriceMultiplier < presetBaseline.ShopPriceMultiplier - 1e-6
                    || rules.EnemyStatMultiplier < presetBaseline.EnemyStatMultiplier - 1e-6)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static int ComputeAccountPassXpEarned(int victories, int day, bool isVictory, bool isConceded)
    {
        int safeWins = Math.Max(0, victories);
        int safeDay = Math.Max(1, day);
        if (isConceded && safeWins == 0 && safeDay <= 1)
            return 0;
        int xp = safeDay * 25 + safeWins * 50 + (isVictory ? 150 : 0);
        return Math.Max(25, xp);
    }

    private TournamentEndRunPayload? TryBuildTournamentEndRunPayload(bool isVictory)
    {
        if (_run.TournamentSessionId is not Guid tsid || tsid == Guid.Empty)
            return null;

        int totalPlayers = 1;
        int place = isVictory ? 1 : 2;
        bool isChampion = isVictory;

        var lobby = _lobbies?.FindLobbyForRun(tsid, _run.AccountId);
        if (lobby != null)
        {
            lock (lobby.Members)
            {
                totalPlayers = Math.Max(1, lobby.Members.Count);
                var ranked = lobby.Members
                    .OrderBy(m => m.FinalIsEliminated ? 1 : 0)
                    .ThenByDescending(m => m.FinalVictories)
                    .ThenByDescending(m => m.FinalPrestige)
                    .ThenByDescending(m => m.FinalDay)
                    .ToList();
                int idx = ranked.FindIndex(m =>
                    !string.IsNullOrWhiteSpace(_run.AccountId) &&
                    m.AccountId.Equals(_run.AccountId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    place = idx + 1;
                    isChampion = isVictory || (place == 1 && !ranked[idx].FinalIsEliminated);
                }
                else
                {
                    place = isVictory ? 1 : Math.Max(1, totalPlayers);
                }
            }
        }

        return new TournamentEndRunPayload
        {
            TournamentSessionId = tsid,
            Place = Math.Clamp(place, 1, totalPlayers),
            TotalPlayers = totalPlayers,
            IsChampion = isChampion,
        };
    }

    /// <summary>
    /// P1-14：统一构造携带完整段位（Rank）、称号（TitlePrefix/TitleSuffix）、
    /// 英雄装扮（PlayerLoadout）与收藏实例列表（PlayerCollection）的 SimPvpOpponent。
    /// </summary>
    private SimPvpOpponent BuildRichSimPvpOpponent(
        string displayName,
        string accountId,
        EHero hero,
        uint victories,
        int prestige,
        int level,
        int rating)
    {
        int clampedRating = Math.Max(800, rating);
        var acc = !string.IsNullOrWhiteSpace(accountId) ? _accounts?.FindByAccountId(accountId) : null;

        int rankScore = acc != null
            ? acc.Victories * 30 + acc.RunsCompleted * 10 + clampedRating
            : (int)victories * 60 + clampedRating;
        var (rank, division, titlePrefix, titleSuffix) = DeriveOpponentRankAndTitles(rankScore, victories, acc != null);

        BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout loadout;
        var collection = new List<CollectionItemInstanceResponse>();

        if (acc != null)
        {
            string heroKey = hero == EHero.Common ? "Vanessa" : hero.ToString();
            bool hasExactHeroLoadout = acc.HeroLoadouts.TryGetValue(heroKey, out var heroLoadout) && heroLoadout != null;
            var sharedLoadout = hasExactHeroLoadout ? heroLoadout : acc.HeroLoadouts.Values.FirstOrDefault();

            var foilPrefs = _accounts != null
                ? _accounts.GetFoilSkinPreferences(acc)
                : new AccountStore.FoilSkinPreferencesSnapshot(acc.UnlockAllFoilCardSkins, acc.AutoEquipAllFoilSkins);
            List<string> cardSkins;
            if (foilPrefs.AutoEquipAllFoilSkins && _accounts != null)
            {
                cardSkins = TempoNetEndpoints
                    .ResolveEffectiveHeroCardSkinIds(acc, _accounts, sharedLoadout?.CardSkinIds, _repo)
                    .ToList();
            }
            else
            {
                cardSkins = sharedLoadout?.CardSkinIds is { Count: > 0 }
                    ? new List<string>(sharedLoadout.CardSkinIds)
                    : acc.OpenedCardSkinIds.Take(12).ToList();
            }

            // 仅在当前英雄存在专属 Loadout 时才继承 HeroSkinId，严禁跨英雄回退时把其他英雄的皮肤错套给当前对手
            string? safeHeroSkinId = hasExactHeroLoadout
                ? SanitizeEquippableHeroSkinId(heroLoadout?.HeroSkinId)
                : null;

            loadout = new BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout
            {
                accountId = accountId,
                boardId = SanitizeLoadoutSlotIdOrNull(sharedLoadout?.BoardId),
                carpetId = SanitizeLoadoutSlotIdOrNull(sharedLoadout?.CarpetId),
                cardBackId = SanitizeLoadoutSlotIdOrNull(sharedLoadout?.CardBackId),
                toyId = SanitizeLoadoutSlotIdOrNull(sharedLoadout?.ToyId),
                stashId = SanitizeLoadoutSlotIdOrNull(sharedLoadout?.StashId),
                bankId = SanitizeLoadoutSlotIdOrNull(sharedLoadout?.BankId),
                albumId = SanitizeLoadoutSlotIdOrNull(sharedLoadout?.AlbumId),
                heroSkinIds = safeHeroSkinId != null
                    ? [safeHeroSkinId]
                    : null,
                cardSkinIds = cardSkins.Count > 0 ? cardSkins.ToArray() : null,
            };

            AddCollectionEntryIfValid(collection, loadout.boardId);
            AddCollectionEntryIfValid(collection, loadout.carpetId);
            AddCollectionEntryIfValid(collection, loadout.cardBackId);
            AddCollectionEntryIfValid(collection, loadout.toyId);
            AddCollectionEntryIfValid(collection, loadout.stashId);
            AddCollectionEntryIfValid(collection, loadout.bankId);
            AddCollectionEntryIfValid(collection, loadout.albumId);
            if (loadout.heroSkinIds != null)
                foreach (string hs in loadout.heroSkinIds) AddCollectionEntryIfValid(collection, hs);
            if (loadout.cardSkinIds != null)
                foreach (string cs in loadout.cardSkinIds) AddCollectionEntryIfValid(collection, cs);
        }
        else
        {
            string safeAccId = string.IsNullOrWhiteSpace(accountId) ? $"ghost_{hero}_d{_run.Day}_{Guid.NewGuid():N}" : accountId;
            // 无账号幽灵使用官方纯净空串默认，严禁写入 default_board_* / default_carpet_* / default_cardback_bazaar 等非法伪串或伪造收藏条目
            loadout = new BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout
            {
                accountId = safeAccId,
                boardId = string.Empty,
                carpetId = string.Empty,
                cardBackId = string.Empty,
            };
        }

        return new SimPvpOpponent(
            name: string.IsNullOrWhiteSpace(displayName) ? hero.ToString() : displayName,
            titlePrefix: titlePrefix,
            titleSuffix: titleSuffix,
            rank: rank,
            rating: clampedRating,
            division: division,
            victories: victories,
            prestige: Math.Max(1, prestige),
            level: Math.Max(1, level),
            hero: hero,
            playerLoadoutResponse: loadout,
            playerCollection: collection);
    }

    private static (BazaarGameShared.TempoNet.Enums.ERank Rank, int Division, string Prefix, string Suffix) DeriveOpponentRankAndTitles(
        int rankScore,
        uint victories,
        bool isRealPlayer)
    {
        if (rankScore >= 1700 || victories >= 9)
            return (BazaarGameShared.TempoNet.Enums.ERank.Legendary, 1, "Legendary", isRealPlayer ? "Champion" : "of the Bazaar");
        if (rankScore >= 1450 || victories >= 7)
            return (BazaarGameShared.TempoNet.Enums.ERank.Diamond, 2, "Diamond", "Grandmaster");
        if (rankScore >= 1250 || victories >= 4)
            return (BazaarGameShared.TempoNet.Enums.ERank.Gold, 3, "Gilded", "Merchant");
        if (rankScore >= 1100 || victories >= 2)
            return (BazaarGameShared.TempoNet.Enums.ERank.Silver, 4, "Seasoned", "Trader");
        return (BazaarGameShared.TempoNet.Enums.ERank.Bronze, 5, "Wandering", "Challenger");
    }

    private PvpGhostPool.GhostMatchFilter BuildGhostMatchFilter()
        => new(
            ExcludeAccountId: _run.AccountId,
            ExcludeRunId: _run.RunId,
            ExcludeBoardIds: _run.RecentPvpOpponentBoardIds.Count > 0 ? _run.RecentPvpOpponentBoardIds : null);

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// 判定英雄皮肤 ID 是否为仅供战斗内变身/特效使用的不可装备内部皮肤（如卡恩克狂暴野兽形态
    /// <c>Skin_KAR_01_Creature</c> = <c>a416f947-7a14-7134-cb12-74f1c402bcd6</c>）。
    /// 该类皮肤 Prefab 未做局外 UI 节点缩放调优，严禁下发至 PvP 对手 Loadout/Collection；
    /// 战斗内变身仍直读 <see cref="CombatSimConverter.KarnokBeastFormPortraitArtKey"/>，不受影响。
    /// </summary>
    public static bool IsNonEquippableHeroSkinId(string? rawSkinId)
    {
        if (string.IsNullOrWhiteSpace(rawSkinId)) return false;
        string trimmed = rawSkinId.Trim();
        string normalized = trimmed.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (string.Equals(normalized, CombatSimConverter.KarnokBeastFormPortraitArtKey, StringComparison.Ordinal))
            return true;
        if (trimmed.EndsWith("_Creature", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("_Creature_", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public static string? SanitizeEquippableHeroSkinId(string? rawSkinId)
    {
        string? trimmed = NullIfEmpty(rawSkinId);
        if (trimmed == null || IsNonEquippableHeroSkinId(trimmed) || IsLegacyDefaultPseudoLoadoutId(trimmed))
            return null;
        return trimmed;
    }

    /// <summary>识别历史版本服务端写入的非 GUID 伪默认槽位串（如 default_cardback_bazaar / default_board_* / default_carpet_*）。</summary>
    public static bool IsLegacyDefaultPseudoLoadoutId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return false;
        string trimmed = rawId.Trim();
        return trimmed.StartsWith("default_", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase);
    }

    private static string? SanitizeLoadoutSlotIdOrNull(string? rawId)
    {
        string? trimmed = NullIfEmpty(rawId);
        if (trimmed == null || IsLegacyDefaultPseudoLoadoutId(trimmed))
            return null;
        return trimmed;
    }

    private static void AddCollectionEntryIfValid(List<CollectionItemInstanceResponse> list, string? rawItemId)
    {
        if (string.IsNullOrWhiteSpace(rawItemId)) return;
        if (IsNonEquippableHeroSkinId(rawItemId)) return;
        string trimmed = rawItemId.Trim();
        if (!Guid.TryParse(trimmed, out var itemGuid) || itemGuid == Guid.Empty)
            return;
        if (list.Any(x => x.ItemId == itemGuid || x.Id == itemGuid)) return;
        // 统一令 Id = ItemId = itemGuid，确保原版 Data.UpdateOpponentCollectibles() 按 x.Id == loadoutId 100% 命中全槽位
        list.Add(new CollectionItemInstanceResponse
        {
            Id = itemGuid,
            ItemId = itemGuid,
            MintNumber = 1,
        });
    }

    private Guid ResolveRunAccountGuid()
    {
        if (!string.IsNullOrWhiteSpace(_run.AccountId))
        {
            var acc = _accounts?.FindByAccountId(_run.AccountId);
            if (acc != null && acc.AccountId != Guid.Empty)
                return acc.AccountId;
            if (Guid.TryParse(_run.AccountId, out var parsed) && parsed != Guid.Empty)
                return parsed;
        }
        return Guid.Empty;
    }

    /// <summary>P1-02：局内卡牌购买/出售/升阶空安全驱动 ChallengeService 进度（自动跳过沙盒）。</summary>
    private void RecordChallengeForCard(
        string triggerType,
        RunState.CardEntry card,
        int? buyPriceOverride = null,
        bool isFusion = false)
    {
        if (_challenges == null || _run.IsSandboxRun || _run.CustomRules.ShouldSkipCareerAndLeaderboard)
            return;
        try
        {
            Guid accId = ResolveRunAccountGuid();
            if (accId == Guid.Empty) return;
            var tpl = card.CoreCard?.Template ?? _repo.GetCard(RunState.ResolveCoreTemplateId(card));
            if (tpl == null) return;
            var ctx = ChallengeProgressContext.FromCard(
                tpl,
                tierOverride: ShopEngine.ToCoreTier(card.Tier),
                buyPriceOverride: buyPriceOverride,
                hasEnchantment: card.Enchantment.HasValue,
                isFusion: isFusion);
            _challenges.RecordChallengeProgress(accId, triggerType, delta: 1, context: ctx);
        }
        catch { }
    }

    private void RecordChallengeFightEnded(bool isPvp, string outcome)
    {
        if (_challenges == null || _run.IsSandboxRun || _run.CustomRules.ShouldSkipCareerAndLeaderboard)
            return;
        try
        {
            Guid accId = ResolveRunAccountGuid();
            if (accId == Guid.Empty) return;
            _challenges.RecordChallengeProgress(accId, "TTriggerOnFightEnded", delta: 1, context: new ChallengeProgressContext
            {
                CombatType = isPvp ? "PVP" : "PVE",
                CombatOutcome = outcome,
                Hero = _run.Hero.ToString(),
            });
        }
        catch { }
    }

    private void RecordChallengeLevelUp(int newLevel)
    {
        if (_challenges == null || _run.IsSandboxRun || _run.CustomRules.ShouldSkipCareerAndLeaderboard)
            return;
        try
        {
            Guid accId = ResolveRunAccountGuid();
            if (accId == Guid.Empty) return;
            _challenges.RecordChallengeProgress(accId, "TTriggerOnPlayerLeveledUp", delta: 1, context: new ChallengeProgressContext
            {
                NewLevel = newLevel,
                Hero = _run.Hero.ToString(),
            });
        }
        catch { }
    }

    private void RecordChallengeRunCompleted(bool isVictory, bool isConceded)
    {
        if (_challenges == null || _run.IsSandboxRun || _run.CustomRules.ShouldSkipCareerAndLeaderboard)
            return;
        try
        {
            Guid accId = ResolveRunAccountGuid();
            if (accId == Guid.Empty) return;
            _challenges.RecordChallengeProgress(accId, "TTriggerOnRunCompleted", delta: 1, context: new ChallengeProgressContext
            {
                RunOutcome = isVictory ? "Victory" : (isConceded ? "Conceded" : "Defeat"),
                Hero = _run.Hero.ToString(),
            });
        }
        catch { }
    }
}
