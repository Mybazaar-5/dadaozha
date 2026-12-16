using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Mods;
using BazaarServer.Storage;

namespace BazaarServer.Game;

/// <summary>
/// 沙盒构筑实验室引擎桥接实现（实现 <see cref="ISandboxEngineBridge"/>）：
/// - 直发任意原版或已加载 Mod 自定义卡牌/技能至指定槽位；
/// - 实时修改卡牌品阶、附魔、永久属性或移除卡牌；
/// - 实时调整金币、收入、生命上限、声望、等级、经验、天数与小时；
/// - 零副作用即时测试战斗（支持自镜像、指定野怪、指定天数幽灵），输出完整 DPS 与单卡统计；
/// - 一键加载内置流派或自定义预设盘面；
/// - 严格执行沙盒三禁隔离：仅允许 SandboxLab 对局调用，绝不入标准幽灵池、不计生涯胜负、不上标准榜单。
/// </summary>
public sealed class SandboxEngineService : ISandboxEngineBridge
{
    private readonly SessionStore _sessions;
    private readonly CardPool _pool;
    private readonly PvpGhostPool _ghosts;
    private readonly Persistence _persistence;
    private readonly ISocialAndReplaySink _socialSink;
    private readonly ServerModHost _modHost;
    private readonly BazaarServer.Advisor.AdvisorService? _advisorService;

    public SandboxEngineService(
        SessionStore sessions,
        CardPool pool,
        PvpGhostPool ghosts,
        Persistence persistence,
        ISocialAndReplaySink socialSink,
        ServerModHost modHost,
        BazaarServer.Advisor.AdvisorService? advisorService = null)
    {
        _sessions = sessions;
        _pool = pool;
        _ghosts = ghosts;
        _persistence = persistence;
        _socialSink = socialSink;
        _modHost = modHost;
        _advisorService = advisorService;
    }

    public async Task<SandboxOpResult> GrantCardAsync(string accountId, SandboxGrantCardRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.TemplateId))
            return new SandboxOpResult(false, "卡牌模板 ID 不能为空");

        var (ok, err, session, handle) = await TryEnterSandboxSessionAsync(accountId, ct);
        if (!ok || session == null || handle == null)
            return new SandboxOpResult(false, err ?? "未找到活跃的沙盒对局");

        bool mutated = false;
        try
        {
            var run = handle.Run;
            var (repo, pool) = ResolveSandboxContext(handle);
            var coreTpl = ResolveCardTemplate(repo, req.TemplateId);
            if (coreTpl == null)
                return new SandboxOpResult(false, BuildTemplateNotFoundMessage(req.TemplateId));

            if (!string.Equals(coreTpl.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(coreTpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
            {
                return new SandboxOpResult(false, $"沙盒直发仅支持 Item 或 Skill 类型，当前模板类型为 {coreTpl.Type}");
            }

            ushort slotsBefore = run.UnlockedSlots;
            var (granted, grantErr, entry, displacedOthers) = GrantCoreCardIntoRun(run, repo, pool, coreTpl, req);
            if (!granted || entry == null)
                return new SandboxOpResult(false, grantErr ?? "发放卡牌失败");

            if (run.UnlockedSlots != slotsBefore)
            {
                run.PendingExternalSyncEvents.Add(new GameSimEventSocketsUnlocked(
                    new HashSet<EContainerSocketId>(Enum.GetValues<EContainerSocketId>()),
                    run.UnlockedSlots,
                    EInventorySection.Hand));
                // S-P1-1：客户端 GameSimHandler.ProcessEvents 先处理 CardSpawned 后处理 SocketsUnlocked；
                // 同包扩展槽位并发卡时强制置 PendingExternalForceStateSync=true，根治客户端按旧掩码静默拒放（看得见、拖不动、卖不掉）。
                run.PendingExternalForceStateSync = true;
            }
            AppendSpawnEvents(run.PendingExternalSyncEvents, entry);
            if (displacedOthers)
                run.PendingExternalForceStateSync = true;

            handle.Engine.SyncAfterExternalMutation(run.PendingExternalSyncEvents);
            PersistSandboxRun(run, accountId);
            mutated = true;

            return new SandboxOpResult(
                true,
                $"已发放 {ResolveDisplayName(repo, coreTpl)}（{entry.Tier}）",
                BuildBoardSnapshotDto(run, repo, entry.InstanceId));
        }
        finally
        {
            session.Gate.Release();
            if (mutated) NotifyAdvisorAfterRelease(accountId);
        }
    }

    public async Task<SandboxOpResult> ModifyCardAsync(string accountId, SandboxModifyCardRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.InstanceId))
            return new SandboxOpResult(false, "卡牌实例 ID 不能为空");

        var (ok, err, session, handle) = await TryEnterSandboxSessionAsync(accountId, ct);
        if (!ok || session == null || handle == null)
            return new SandboxOpResult(false, err ?? "未找到活跃的沙盒对局");

        bool mutated = false;
        try
        {
            var run = handle.Run;
            var (repo, _) = ResolveSandboxContext(handle);
            if (!run.Cards.TryGetValue(req.InstanceId.Trim(), out var entry) || entry.Owner != ECombatantId.Player)
                return new SandboxOpResult(false, $"未找到玩家持有的卡牌实例：{req.InstanceId}");

            if (req.RemoveCard)
            {
                RemoveOwnedCardFromRun(run, entry);
                run.PendingExternalSyncEvents.Add(new GameSimEventCardDisposed(entry.InstanceId, ECardDisposalReason.Cleared));
                handle.Engine.SyncAfterExternalMutation(run.PendingExternalSyncEvents);
                PersistSandboxRun(run, accountId);
                mutated = true;
                return new SandboxOpResult(true, $"已移除卡牌 {entry.InstanceId}", BuildBoardSnapshotDto(run, repo));
            }

            var coreCard = EnsureSandboxCoreCard(entry, repo);

            // 1. 修改品阶（支持升降阶）
            if (!string.IsNullOrWhiteSpace(req.Tier))
            {
                var targetCoreTier = SpawnQueryEngine.ClampToSupportedTier(coreCard.Template, TierHelper.ParseTier(req.Tier));
                coreCard.SetTier(targetCoreTier, isTemporary: false);
                entry.Tier = ShopEngine.ParseTier(coreCard.Tier.ToString());
            }

            // 2. 修改或清除附魔（Layer 1B 统一收口至 EnchantmentConvergenceHub：Tiny 正交不清空原附魔且拦原版 Small，清附魔走 ClearOnEntry）
            if (req.Enchantment != null)
            {
                string trimmedEnch = req.Enchantment.Trim();
                if (string.IsNullOrEmpty(trimmedEnch) ||
                    trimmedEnch.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                    trimmedEnch.Equals("Clear", StringComparison.OrdinalIgnoreCase))
                {
                    EnchantmentConvergenceHub.ClearOnEntry(run, entry, DurationTarget.Permanent);
                }
                else if (Enum.TryParse<EEnchantmentType>(trimmedEnch, true, out _))
                {
                    var enchMut = EnchantmentConvergenceHub.ApplyToEntry(
                        run,
                        entry,
                        trimmedEnch,
                        DurationTarget.Permanent);
                    if (!enchMut.Applied)
                    {
                        string reasonMsg = enchMut.RejectedReason switch
                        {
                            "tiny_rejected_small_item" => "原版小型（Small）物品不支持附加 Tiny 缩格状态",
                            "tiny_non_item" => "仅物品支持附加 Tiny 缩格状态",
                            "unsupported_enchantment" => $"该卡牌不支持附魔：{req.Enchantment}",
                            "unsupported_card_type" => "该类型卡牌不支持附魔",
                            _ => $"无法施加附魔：{req.Enchantment}",
                        };
                        return new SandboxOpResult(false, reasonMsg);
                    }
                }
                else
                {
                    return new SandboxOpResult(false, $"未知的附魔类型：{req.Enchantment}");
                }
            }

            // 3. 叠加永久属性增量
            if (req.AttributeDeltas is { Count: > 0 })
            {
                foreach (var (attrKey, delta) in req.AttributeDeltas)
                {
                    if (string.IsNullOrWhiteSpace(attrKey) || delta == 0) continue;
                    string cleanKey = attrKey.Trim();
                    coreCard.PermanentAdd[cleanKey] = coreCard.PermanentAdd.GetValueOrDefault(cleanKey, 0.0) + delta;
                }
                coreCard.RefillAmmoToMax();
            }

            SyncEntrySizeFromCore(entry, coreCard);
            run.SyncEntryFromCoreCardAndDiff(entry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
            run.PendingExternalForceStateSync = true;
            handle.Engine.SyncAfterExternalMutation(run.PendingExternalSyncEvents);
            PersistSandboxRun(run, accountId);
            mutated = true;

            return new SandboxOpResult(
                true,
                $"已更新卡牌 {entry.InstanceId}（品阶={entry.Tier}，附魔={entry.Enchantment?.ToString() ?? "无"}）",
                BuildBoardSnapshotDto(run, repo, entry.InstanceId));
        }
        finally
        {
            session.Gate.Release();
            if (mutated) NotifyAdvisorAfterRelease(accountId);
        }
    }

    public async Task<SandboxOpResult> SetStatsAsync(string accountId, SandboxSetStatsRequest req, CancellationToken ct)
    {
        var (ok, err, session, handle) = await TryEnterSandboxSessionAsync(accountId, ct);
        if (!ok || session == null || handle == null)
            return new SandboxOpResult(false, err ?? "未找到活跃的沙盒对局");

        try
        {
            var run = handle.Run;
            var (repo, _) = ResolveSandboxContext(handle);
            ushort slotsBefore = run.UnlockedSlots;
            ApplyStatsToRun(run, req);
            if (run.UnlockedSlots != slotsBefore)
            {
                run.PendingExternalSyncEvents.Add(new GameSimEventSocketsUnlocked(
                    new HashSet<EContainerSocketId>(Enum.GetValues<EContainerSocketId>()),
                    run.UnlockedSlots,
                    EInventorySection.Hand));
            }
            run.PendingExternalForceStateSync = true;
            handle.Engine.SyncAfterExternalMutation(run.PendingExternalSyncEvents);
            PersistSandboxRun(run, accountId);

            return new SandboxOpResult(true, "已更新沙盒玩家数值状态", BuildBoardSnapshotDto(run, repo));
        }
        finally
        {
            session.Gate.Release();
            NotifyAdvisorAfterRelease(accountId);
        }
    }

    public async Task<SandboxCombatTestResult> RunTestCombatAsync(string accountId, SandboxTestCombatRequest req, CancellationToken ct)
    {
        var (ok, err, session, handle) = await TryEnterSandboxSessionAsync(accountId, ct);
        if (!ok || session == null || handle == null)
            return new SandboxCombatTestResult(false, err ?? "未找到活跃的沙盒对局");

        try
        {
            var run = handle.Run;
            var (repo, _, runtimeCtx) = ResolveSandboxContextWithRuntime(handle);
            int seed = req.Seed is int s && s != 0 ? s : Random.Shared.Next(1, int.MaxValue);
            string source = string.IsNullOrWhiteSpace(req.OpponentSource)
                ? "self_mirror"
                : req.OpponentSource.Trim().ToLowerInvariant();

            var p1Core = BuildPlayerStateSnapshotForSandbox(run, repo, "player", string.IsNullOrWhiteSpace(run.Username) ? "沙盒玩家" : run.Username);
            if (p1Core.Hand.Cards.Count == 0)
                return new SandboxCombatTestResult(false, "当前手牌区为空，请先摆放至少 1 件物品后再开始沙盒测试战斗");

            PlayerState p2Core;
            string oppLabel;
            bool isPve = false;

            if (source is "monster" or "pve" or "boss")
            {
                isPve = true;
                BazaarCore.Models.MonsterTemplate? monsterTpl = null;
                if (!string.IsNullOrWhiteSpace(req.MonsterTemplateId))
                {
                    string key = req.MonsterTemplateId.Trim();
                    repo.MonstersById.TryGetValue(key, out monsterTpl);
                    monsterTpl ??= repo.MonstersById.Values.FirstOrDefault(m =>
                        m.InternalName.Contains(key, StringComparison.OrdinalIgnoreCase));
                }
                monsterTpl ??= repo.MonstersById.Values
                    .Where(m => m.Player.Hand.Items.Count > 0 && !m.InternalName.Contains("TEST", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(m => Math.Abs(m.Player.Attributes.GetValueOrDefault("HealthMax", 250) - (100 + (int)run.Day * 150)))
                    .FirstOrDefault();

                if (monsterTpl == null)
                    return new SandboxCombatTestResult(false, $"未找到指定的测试野怪模板：{req.MonsterTemplateId}");

                p2Core = CombatSimulator.BuildMonsterPlayerState(repo, monsterTpl);
                oppLabel = string.IsNullOrWhiteSpace(monsterTpl.InternalName) ? monsterTpl.Id : monsterTpl.InternalName;
            }
            else if (source is "ghost" or "pvp")
            {
                // 放开 15 天上限，支持沙盒直接测试 Day 16+ 聚合 Day >= 13 终局匹配池
                int targetDay = Math.Max(1, req.GhostDay ?? (int)run.Day);
                var ghost = _ghosts.PickOpponent(
                    targetDay,
                    (int)run.Victories,
                    (int)run.Defeats,
                    new Random(seed),
                    repo,
                    includeCustomRuleGhosts: false,
                    poolPartition: "standard");
                p2Core = PvpGhostPool.ToPlayerState(ghost, repo);
                oppLabel = $"{ghost.Hero}（Day {ghost.Day} · {ghost.PowerBucket}）";
            }
            else
            {
                // 默认：自镜像对战（克隆玩家自身盘面作为对手，校验对称强度与爆发曲线）
                p2Core = BuildPlayerStateSnapshotForSandbox(run, repo, "opponent", "自镜像对手", idPrefix: "mirror_");
                oppLabel = "自镜像对手";
            }

            IReadOnlyCollection<string>? p2HextechIds = isPve
                ? null
                : (source is "ghost" or "pvp"
                    ? HextechAugmentCatalog.ExtractActiveIdsFromSkills(p2Core.Skills)
                    : run.ActiveHextechIds);
            var modifiers = CombatModifiers.FromRulesAndDay(
                run.CustomRules,
                (int)run.Day,
                isBossRush: false,
                isPve: isPve,
                bossRushWave: 0,
                isSymmetricHumanPvp: false,
                endlessGhostSourceDay: null,
                customMutators: runtimeCtx.EffectiveCustomMutatorsById,
                activeHextechIds: run.ActiveHextechIds,
                p2HextechIds: p2HextechIds);
            // P0-17：显式透传局级不可变机制与管线拦截器快照（非 null），杜绝沙盒回退偷读全局静态 ModRuntimeHooks
            var simResult = CombatSimulator.Simulate(
                repo,
                p1Core,
                p2Core,
                seed: seed,
                combatType: "SANDBOX",
                recordTimeline: false,
                recordEvents: true,
                syncPermanentChanges: false,
                modifiers: modifiers,
                sandstormEnabled: modifiers.SandstormEnabled,
                mechanicDefinitionsOverride: runtimeCtx.MechanicsById,
                pipelineInterceptorsOverride: runtimeCtx.PipelineInterceptors);

            bool playerWon = string.Equals(simResult.WinnerPlayerId, "player", StringComparison.OrdinalIgnoreCase);
            double seconds = Math.Max(0.1, simResult.DurationMs / 1000.0);
            double p1TotalDamage = simResult.Player1TotalDamageDealt > 0
                ? simResult.Player1TotalDamageDealt
                : Math.Max(0, p2Core.HealthMax - simResult.Player2RemainingHp);
            double p2TotalDamage = simResult.Player2TotalDamageDealt > 0
                ? simResult.Player2TotalDamageDealt
                : Math.Max(0, p1Core.HealthMax - simResult.Player1RemainingHp);

            var cardStats = AggregateCardStatsFromEvents(simResult.Events, p1Core, p2Core);

            var summary = new
            {
                opponentSource = source,
                opponentName = oppLabel,
                seed,
                durationMs = simResult.DurationMs,
                playerMaxHp = p1Core.HealthMax,
                playerRemainingHp = simResult.Player1RemainingHp,
                opponentMaxHp = p2Core.HealthMax,
                opponentRemainingHp = simResult.Player2RemainingHp,
                playerTotalDamage = Math.Round(p1TotalDamage, 1),
                playerTotalShield = Math.Round(simResult.Player1TotalShieldGained, 1),
                playerEffectiveDps = Math.Round(p1TotalDamage / seconds, 1),
                opponentEffectiveDps = Math.Round(p2TotalDamage / seconds, 1),
                cardStats,
            };

            string replayId = $"sandbox_{run.RunId}_{Guid.NewGuid():N}"[..Math.Min(48, 22 + run.RunId.Length)];
            try
            {
                // 仅保存沙盒测试战报用于回看数值，绝不入榜单、不播报、不污染幽灵池
                _socialSink.SaveCombatReplay(new CombatReplayRecord(
                    ReplayId: replayId,
                    RunId: run.RunId,
                    LobbyId: null,
                    CombatType: "SANDBOX",
                    Day: run.Day,
                    PlayerAccountId: run.AccountId,
                    PlayerUsername: string.IsNullOrWhiteSpace(run.Username) ? run.AccountId : run.Username,
                    PlayerHero: run.Hero.ToString(),
                    OpponentName: oppLabel,
                    OpponentHero: p2Core.Hero,
                    PlayerWon: playerWon,
                    DurationMs: simResult.DurationMs,
                    Seed: seed,
                    SummaryJson: JsonSerializer.Serialize(summary),
                    CombatSimMsgPack: null));
            }
            catch
            {
                replayId = "";
            }

            string outcomeText = playerWon ? "胜利" : "落败";
            return new SandboxCombatTestResult(
                Ok: true,
                MessageZh: $"沙盒测试战斗结束：{outcomeText}（对手：{oppLabel}，耗时 {seconds:0.0} 秒，剩余血量 {simResult.Player1RemainingHp}/{p1Core.HealthMax}）",
                PlayerWon: playerWon,
                DurationMs: simResult.DurationMs,
                PlayerRemainingHp: simResult.Player1RemainingHp,
                OpponentRemainingHp: simResult.Player2RemainingHp,
                ReplayId: string.IsNullOrEmpty(replayId) ? null : replayId,
                Summary: summary);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<SandboxOpResult> ApplyPresetBoardAsync(string accountId, SandboxPresetBoardRequest req, CancellationToken ct)
    {
        var (ok, err, session, handle) = await TryEnterSandboxSessionAsync(accountId, ct);
        if (!ok || session == null || handle == null)
            return new SandboxOpResult(false, err ?? "未找到活跃的沙盒对局");

        try
        {
            var run = handle.Run;
            var (repo, pool) = ResolveSandboxContext(handle);
            ushort slotsBefore = run.UnlockedSlots;

            // 清空现有玩家卡牌与网格，强制开放全部 10 格手牌位
            var ownedIds = run.Cards.Values
                .Where(c => c.Owner == ECombatantId.Player)
                .Select(c => c.InstanceId)
                .ToList();
            foreach (string oid in ownedIds)
            {
                run.Cards.Remove(oid);
                run.PendingExternalSyncEvents.Add(new GameSimEventCardDisposed(oid, ECardDisposalReason.Cleared));
            }
            run.HandGrid.Cards.Clear();
            run.StashGrid.Cards.Clear();
            run.UnlockedSlots = 0b11_1111_1111;
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            run.StashGrid.UnlockedMask = 0b11_1111_1111;
            if (run.UnlockedSlots != slotsBefore)
            {
                run.PendingExternalSyncEvents.Add(new GameSimEventSocketsUnlocked(
                    new HashSet<EContainerSocketId>(Enum.GetValues<EContainerSocketId>()),
                    run.UnlockedSlots,
                    EInventorySection.Hand));
            }

            if (req.Stats != null)
                ApplyStatsToRun(run, req.Stats);

            int grantedCount = 0;
            if (req.Cards is { Count: > 0 })
            {
                foreach (var cardReq in req.Cards)
                {
                    var tpl = ResolveCardTemplate(repo, cardReq.TemplateId);
                    if (tpl == null) continue;
                    var (gOk, _, gEntry, _) = GrantCoreCardIntoRun(run, repo, pool, tpl, cardReq);
                    if (gOk && gEntry != null)
                    {
                        AppendSpawnEvents(run.PendingExternalSyncEvents, gEntry);
                        grantedCount++;
                    }
                }
            }
            else
            {
                grantedCount = PopulateBuiltInPresetBoard(run, repo, pool, req.PresetName, run.PendingExternalSyncEvents);
            }

            run.PendingExternalForceStateSync = true;
            handle.Engine.SyncAfterExternalMutation(run.PendingExternalSyncEvents);
            PersistSandboxRun(run, accountId);

            return new SandboxOpResult(
                true,
                $"已载入预设盘面「{req.PresetName}」，共布置 {grantedCount} 张卡牌",
                BuildBoardSnapshotDto(run, repo));
        }
        finally
        {
            session.Gate.Release();
            NotifyAdvisorAfterRelease(accountId);
        }
    }

    /// <summary>
    /// 沙盒实验室专属热切换：在 session.Gate 锁内原子更新本局历史版本卡覆写、重建隔离 RunModContext、
    /// 就地重绑已有实例 CoreCard（保留 InstanceId/Slot/附魔/永久数值/标签，处理跨尺寸如 Eagle Sigil 重排或退背包，
    /// 清空无任务历史版的幽灵任务）并强制触发 VisualBindingsRevision++ + PendingExternalForceStateSync + SyncAfterExternalMutation。
    /// </summary>
    public async Task<SandboxOpResult> ApplyHistoricalOverridesAsync(
        string accountId,
        IReadOnlyDictionary<string, string>? overrides,
        string? presetId,
        CancellationToken ct)
    {
        var (ok, err, session, handle) = await TryEnterSandboxSessionAsync(accountId, ct);
        if (!ok || session == null || handle == null)
            return new SandboxOpResult(false, err ?? "当前未处于沙盒实验室对局中");

        bool mutated = false;
        try
        {
            var run = handle.Run;
            run.CustomRules ??= new CustomRunRuleSet();

            Dictionary<string, string>? normalizedOverrides = null;
            if (overrides is { Count: > 0 })
            {
                normalizedOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in overrides)
                {
                    string k = kv.Key?.Trim() ?? string.Empty;
                    string v = kv.Value?.Trim() ?? string.Empty;
                    if (k.Length > 0 && v.Length > 0)
                        normalizedOverrides[k] = v;
                }
                if (normalizedOverrides.Count == 0)
                    normalizedOverrides = null;
            }

            run.CustomRules.HistoricalCardOverrides = normalizedOverrides;
            run.CustomRules.HistoricalPresetId = normalizedOverrides != null && !string.IsNullOrWhiteSpace(presetId)
                ? presetId.Trim()
                : null;

            var selection = RunContentSelection.FromRules(run.CustomRules);
            var newCtx = _modHost.ResolveRunModContext(
                selection,
                _pool,
                handle.Engine.ActiveMonsters,
                handle.Engine.ActiveArchetypeIndex ?? CardArchetypeIndex.Build(_pool, _modHost.ActiveRepository));

            handle.Engine.ApplySandboxContentContext(newCtx);

            int reboundCount = RebindExistingCardsInSandboxRun(run, newCtx.Repository);
            run.VisualBindingsRevision++;
            run.PendingExternalForceStateSync = true;
            handle.Engine.SyncAfterExternalMutation(run.PendingExternalSyncEvents);
            string sessionAccountId = !string.IsNullOrWhiteSpace(session.AccountId) ? session.AccountId : accountId;
            PersistSandboxRun(run, sessionAccountId);
            mutated = true;

            int enabledCount = normalizedOverrides?.Count ?? 0;
            string msg = enabledCount == 0
                ? $"已恢复当前版本并刷新沙盒对局（重绑 {reboundCount} 张卡牌）"
                : $"已即时生效 {enabledCount} 张历史版本卡（重绑 {reboundCount} 张卡牌）";

            return new SandboxOpResult(
                true,
                msg,
                BuildBoardSnapshotDto(run, newCtx.Repository));
        }
        finally
        {
            session.Gate.Release();
            if (mutated)
            {
                string notifyAccountId = !string.IsNullOrWhiteSpace(session.AccountId) ? session.AccountId : accountId;
                NotifyAdvisorAfterRelease(notifyAccountId);
            }
        }
    }

    private static int RebindExistingCardsInSandboxRun(RunState run, GameDataRepository newRepo)
    {
        int maxSlots = run.GetMaxEnchantmentSlots();
        int reboundCount = 0;

        // 暂存需要按新尺寸重放的物品，先统一移除旧网格占位再按原槽位/同区/背包依次重放
        var resizedHandItems = new List<(RunState.CardEntry Entry, int PreferredSlot)>();
        var resizedStashItems = new List<(RunState.CardEntry Entry, int PreferredSlot)>();

        foreach (var entry in run.Cards.Values)
        {
            if (entry.CoreCard == null)
                continue;
            if (entry.Type != ECardType.Item && entry.Type != ECardType.Skill)
                continue;

            string coreTplId = RunState.ResolveCoreTemplateId(entry);
            var newTpl = newRepo.GetCard(coreTplId);
            if (newTpl == null)
                continue;

            var oldCore = entry.CoreCard;
            var oldSize = entry.Size;
            var clampedTier = SpawnQueryEngine.ClampToSupportedTier(newTpl, oldCore.Tier);

            var rebound = new CardInstance(newTpl, clampedTier, enchantment: null, instanceId: entry.InstanceId);

            // 严守 Rule I：全部附魔恢复均走 CardInstance.TryApplyEnchantmentUnified
            if (entry.Type == ECardType.Item)
            {
                for (int i = oldCore.PermanentExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    string extraEnch = oldCore.PermanentExtraEnchantments[i];
                    if (!string.IsNullOrWhiteSpace(extraEnch))
                        rebound.TryApplyEnchantmentUnified(extraEnch, DurationTarget.Permanent, maxSlots, preventOverride: false);
                }
                if (!string.IsNullOrWhiteSpace(oldCore.PermanentEnchantment))
                    rebound.TryApplyEnchantmentUnified(oldCore.PermanentEnchantment, DurationTarget.Permanent, maxSlots, preventOverride: false);

                for (int i = oldCore.DayExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    string dayEnch = oldCore.DayExtraEnchantments[i];
                    if (!string.IsNullOrWhiteSpace(dayEnch))
                        rebound.TryApplyEnchantmentUnified(dayEnch, DurationTarget.Day, maxSlots, preventOverride: false);
                }
                if (!string.IsNullOrWhiteSpace(oldCore.DayEnchantment))
                    rebound.TryApplyEnchantmentUnified(oldCore.DayEnchantment, DurationTarget.Day, maxSlots, preventOverride: false);

                for (int i = oldCore.HourExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    string hourEnch = oldCore.HourExtraEnchantments[i];
                    if (!string.IsNullOrWhiteSpace(hourEnch))
                        rebound.TryApplyEnchantmentUnified(hourEnch, DurationTarget.Hour, maxSlots, preventOverride: false);
                }
                if (!string.IsNullOrWhiteSpace(oldCore.HourEnchantment))
                    rebound.TryApplyEnchantmentUnified(oldCore.HourEnchantment, DurationTarget.Hour, maxSlots, preventOverride: false);
            }

            // 恢复永久/日/小时属性修正（防原版 Small 历史态残留 Tiny 属性）
            foreach (var kv in oldCore.PermanentAdd)
            {
                if (string.Equals(kv.Key, "Tiny", StringComparison.OrdinalIgnoreCase) && newTpl.CardSize == CardSize.Small)
                    continue;
                rebound.PermanentAdd[kv.Key] = kv.Value;
            }
            foreach (var kv in oldCore.PermanentMult) rebound.PermanentMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.PermanentAdditiveMult) rebound.PermanentAdditiveMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.DayAdd)
            {
                if (string.Equals(kv.Key, "Tiny", StringComparison.OrdinalIgnoreCase) && newTpl.CardSize == CardSize.Small)
                    continue;
                rebound.DayAdd[kv.Key] = kv.Value;
            }
            foreach (var kv in oldCore.DayMult) rebound.DayMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.DayAdditiveMult) rebound.DayAdditiveMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.HourAdd)
            {
                if (string.Equals(kv.Key, "Tiny", StringComparison.OrdinalIgnoreCase) && newTpl.CardSize == CardSize.Small)
                    continue;
                rebound.HourAdd[kv.Key] = kv.Value;
            }
            foreach (var kv in oldCore.HourMult) rebound.HourMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.HourAdditiveMult) rebound.HourAdditiveMult[kv.Key] = kv.Value;

            // 严守 Layer 1 标签防火墙：仅保留合法可见标签，禁写 Tiny
            foreach (string tag in oldCore.ExtraTags)
            {
                if (CardTagContract.TryAcceptVisibleTag(tag))
                    rebound.ExtraTags.Add(tag.Trim());
            }
            foreach (string tag in oldCore.PermanentRemovedTags) rebound.PermanentRemovedTags.Add(tag);
            foreach (string tag in oldCore.DayTags)
            {
                if (CardTagContract.TryAcceptVisibleTag(tag))
                    rebound.DayTags.Add(tag.Trim());
            }
            foreach (string tag in oldCore.DayRemovedTags) rebound.DayRemovedTags.Add(tag);
            foreach (string tag in oldCore.HourTags)
            {
                if (CardTagContract.TryAcceptVisibleTag(tag))
                    rebound.HourTags.Add(tag.Trim());
            }
            foreach (string tag in oldCore.HourRemovedTags) rebound.HourRemovedTags.Add(tag);

            rebound.IsDirectionReversed = oldCore.IsDirectionReversed;

            // 仅当新模板仍具备 Quests 定义时才保留已完成的同名任务，无任务历史版彻底清除幽灵任务
            if (newTpl.Quests is { Count: > 0 })
            {
                var validQuestKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int qi = 0; qi < newTpl.Quests.Count; qi++)
                {
                    var q = newTpl.Quests[qi];
                    if (q?.Entries == null) continue;
                    for (int ei = 0; ei < q.Entries.Count; ei++)
                    {
                        string attrType = q.Entries[ei]?.AttributeType?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(attrType))
                            validQuestKeys.Add(attrType);
                    }
                }
                bool anyCompleted = false;
                foreach (string qid in oldCore.CompletedQuests)
                {
                    if (validQuestKeys.Contains(qid))
                    {
                        rebound.CompletedQuests.Add(qid);
                        anyCompleted = true;
                    }
                }
                foreach (var kv in oldCore.QuestProgress)
                {
                    if (validQuestKeys.Contains(kv.Key))
                        rebound.QuestProgress[kv.Key] = kv.Value;
                }
                if (anyCompleted)
                    rebound.RebuildTierAndEnchantmentData();
            }
            else
            {
                entry.SyncedCompletedQuests.Clear();
            }

            rebound.MarkAttributeDirty();
            rebound.StartSlot = oldCore.StartSlot;

            var newSize = entry.Type == ECardType.Skill
                ? ShopEngine.ParseSize(newTpl.Size)
                : ToEntryCardSize(rebound.EffectiveSize);
            entry.Tier = ShopEngine.ParseTier(rebound.Tier.ToString());
            entry.Size = newSize;
            entry.BindAlignedCoreCard(rebound);
            EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry, bumpRevisionIfMultiEnchant: false);

            if (entry.Type == ECardType.Item && entry.Owner == ECombatantId.Player)
            {
                int prefSlot = entry.Socket.HasValue ? Math.Clamp((int)entry.Socket.Value, 0, 9) : Math.Clamp(oldCore.StartSlot, 0, 9);
                if (entry.Section == EInventorySection.Hand)
                {
                    run.HandGrid.Remove(oldCore);
                    if (newSize == oldSize && run.HandGrid.TryPlaceOrShift(rebound, prefSlot))
                    {
                        entry.Socket = (EContainerSocketId)Math.Clamp(rebound.StartSlot, 0, 9);
                    }
                    else
                    {
                        resizedHandItems.Add((entry, prefSlot));
                    }
                }
                else if (entry.Section == EInventorySection.Stash)
                {
                    run.StashGrid.Remove(oldCore);
                    if (newSize == oldSize && run.StashGrid.TryPlaceOrShift(rebound, prefSlot))
                    {
                        entry.Socket = (EContainerSocketId)Math.Clamp(rebound.StartSlot, 0, 9);
                    }
                    else
                    {
                        resizedStashItems.Add((entry, prefSlot));
                    }
                }
            }

            reboundCount++;
        }

        // 处理跨尺寸变动（如 Eagle Sigil Small <-> Medium）：优先原位/挤位重排，放不下则退储藏箱
        foreach (var (entry, prefSlot) in resizedHandItems)
        {
            var card = entry.CoreCard!;
            if (run.HandGrid.TryPlaceOrShift(card, prefSlot)
                || run.HandGrid.TryPlaceWithDisplaceOrSwap(card, prefSlot)
                || run.HandGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Hand;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
            else if (run.StashGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Stash;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
        }

        foreach (var (entry, prefSlot) in resizedStashItems)
        {
            var card = entry.CoreCard!;
            if (run.StashGrid.TryPlaceOrShift(card, prefSlot)
                || run.StashGrid.TryPlaceWithDisplaceOrSwap(card, prefSlot)
                || run.StashGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Stash;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
            else if (run.HandGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Hand;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
        }

        // 同步因挤位发生槽位偏移的网格内所有条目
        foreach (var c in run.HandGrid.Cards)
        {
            if (run.Cards.TryGetValue(c.InstanceId, out var ce))
            {
                ce.Section = EInventorySection.Hand;
                ce.Socket = (EContainerSocketId)Math.Clamp(c.StartSlot, 0, 9);
            }
        }
        foreach (var c in run.StashGrid.Cards)
        {
            if (run.Cards.TryGetValue(c.InstanceId, out var ce))
            {
                ce.Section = EInventorySection.Stash;
                ce.Socket = (EContainerSocketId)Math.Clamp(c.StartSlot, 0, 9);
            }
        }

        return reboundCount;
    }

    // ── 内部辅助实现 ────────────────────────────────────────────────────────

    private async Task<(bool Ok, string? Error, Session? Session, SessionRegistry.Handle? Handle)> TryEnterSandboxSessionAsync(
        string accountId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return (false, "玩家账号未认证", null, null);

        string cleanAccountId = accountId.Trim();
        var session = _sessions.GetByAccount(cleanAccountId);
        if (session == null && Guid.TryParse(cleanAccountId, out var parsedAccountGuid))
        {
            // 兼容调用方传入 "D"（带连字符）或 "N"（无连字符）两种 GUID 账号键，避免会话索引查空
            session = _sessions.GetByAccount(parsedAccountGuid.ToString("N"))
                      ?? _sessions.GetByAccount(parsedAccountGuid.ToString("D"));
        }
        if (session == null)
            return (false, "当前账号尚未进入游戏对局，请先以沙盒实验室模式开局", null, null);

        await session.Gate.WaitAsync(ct);
        var handle = SessionRegistry.Get(session.Sid);
        if (handle == null)
        {
            session.Gate.Release();
            return (false, "未找到活跃对局实例，请重新进入游戏", null, null);
        }

        if (!handle.Run.IsSandboxRun)
        {
            session.Gate.Release();
            return (false, "当前对局并非沙盒实验室模式，严禁调用沙盒调试接口", null, null);
        }

        return (true, null, session, handle);
    }

    private (GameDataRepository Repo, CardPool Pool) ResolveSandboxContext(SessionRegistry.Handle handle)
    {
        var (repo, pool, _) = ResolveSandboxContextWithRuntime(handle);
        return (repo, pool);
    }

    private (GameDataRepository Repo, CardPool Pool, ModRuntimeContext RuntimeContext) ResolveSandboxContextWithRuntime(SessionRegistry.Handle handle)
    {
        var run = handle.Run;
        var selection = RunContentSelection.FromRules(run.CustomRules);
        if (selection.HasHistoricalOverrides || selection.SelectedModIds is { Count: > 0 })
        {
            var ctx = _modHost.ResolveRunModContext(
                selection,
                _pool,
                handle.Engine.ActiveMonsters,
                handle.Engine.ActiveArchetypeIndex ?? CardArchetypeIndex.Build(_pool, _modHost.ActiveRepository));
            return (ctx.Repository, ctx.Pool, ctx.RuntimeContext ?? _modHost.Registry.RuntimeContext);
        }

        // 未勾选额外 Mod 时优先复用当前热重载后的全局上下文，同时兼容引擎自身注入的隔离仓库
        var activeRepo = _modHost.ActiveRepository;
        var engineRepo = handle.Engine.ActiveRepository;
        var runtimeCtx = _modHost.Registry.RuntimeContext;
        if (engineRepo != null && engineRepo.CardsById.Count > activeRepo.CardsById.Count)
            return (engineRepo, handle.Engine.ActivePool, runtimeCtx);
        return (activeRepo, _pool, runtimeCtx);
    }

    private static void AppendSpawnEvents(List<IGameSimEvent> events, RunState.CardEntry entry)
    {
        events.Add(new GameSimEventCardSpawned(
            entry.InstanceId,
            entry.TemplateId.ToString(),
            entry.Type,
            ECombatantId.Player,
            entry.Section,
            entry.Socket));

        if (entry.Type == ECardType.Skill)
        {
            events.Add(new GameSimEventPlayerSkillEquipped(entry.InstanceId, ECombatantId.Player));
        }
    }

    private static BazaarCore.Models.CardTemplate? ResolveCardTemplate(GameDataRepository repo, string idOrName)
    {
        string key = idOrName.Trim();
        if (string.IsNullOrEmpty(key)) return null;

        // 1. 完整 ID 精确匹配（包含原版 GUID 与 modId:itemId）
        var exact = repo.GetCard(key);
        if (exact != null) return exact;

        var candidates = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // 2. 去掉命名空间前缀后的短 ID 精确匹配（如 starport_compass_blade / z_sword_custom_d83alo）
        string suffix = ":" + key;
        var byShortId = candidates.FirstOrDefault(c =>
            c.Id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (byShortId != null) return byShortId;

        // 3. 本地化中文名精确匹配，其次包含匹配
        BazaarCore.Models.CardTemplate? byLocalizedContains = null;
        foreach (var c in candidates)
        {
            string? title = repo.Localization.GetLocalizedText(c.Localization?.Title)?.Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;
            if (string.Equals(title, key, StringComparison.OrdinalIgnoreCase))
                return c;
            if (byLocalizedContains == null && title.Contains(key, StringComparison.OrdinalIgnoreCase))
                byLocalizedContains = c;
        }
        if (byLocalizedContains != null) return byLocalizedContains;

        // 4. InternalName 精确匹配，其次包含匹配
        return candidates.FirstOrDefault(c => string.Equals(c.InternalName, key, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.InternalName) && c.InternalName.Contains(key, StringComparison.OrdinalIgnoreCase));
    }

    private string BuildTemplateNotFoundMessage(string idOrName)
    {
        string key = idOrName.Trim();
        string suffix = ":" + key;

        // 检查已发现但未启用的服务器 Mod 包与社区库 Mod 包，给出直接可操作的中文提示
        var candidatePackages = new List<ModPackage>();
        var seenPkgIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in _modHost.DiscoveredPackages)
        {
            if (seenPkgIds.Add(pkg.Manifest.Id))
                candidatePackages.Add(pkg);
        }
        if (_modHost.CommunityStore != null)
        {
            foreach (var item in _modHost.CommunityStore.ListCatalog(null, isAdmin: false))
            {
                if (!seenPkgIds.Add(item.ModId)) continue;
                var pkg = _modHost.CommunityStore.ResolvePackage(item.ModId);
                if (pkg != null) candidatePackages.Add(pkg);
            }
        }

        foreach (var pkg in candidatePackages)
        {
            foreach (var card in pkg.Cards)
            {
                string cid = card.CustomId?.Trim() ?? string.Empty;
                string titleZh = card.TitleZh?.Trim() ?? string.Empty;
                bool matched = string.Equals(cid, key, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(cid) && cid.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(titleZh) && (string.Equals(titleZh, key, StringComparison.OrdinalIgnoreCase) || titleZh.Contains(key, StringComparison.OrdinalIgnoreCase)));
                if (matched)
                {
                    string modName = string.IsNullOrWhiteSpace(pkg.Manifest.Name) ? pkg.Manifest.Id : pkg.Manifest.Name;
                    string cardLabel = !string.IsNullOrWhiteSpace(titleZh) ? titleZh : cid;
                    return $"未找到卡牌「{key}」：该卡「{cardLabel}」属于未在本局启用的 Mod「{modName}（{pkg.Manifest.Id}）」，请先在工坊/Mod 中心启用该 Mod 或在开局勾选后再发卡。";
                }
            }
        }

        return $"未找到卡牌模板：{idOrName}";
    }

    private static (bool Ok, string? Error, RunState.CardEntry? Entry, bool DisplacedOthers) GrantCoreCardIntoRun(
        RunState run,
        GameDataRepository repo,
        CardPool pool,
        BazaarCore.Models.CardTemplate coreTpl,
        SandboxGrantCardRequest req)
    {
        bool isSkill = string.Equals(coreTpl.Type, "Skill", StringComparison.OrdinalIgnoreCase);
        var clampedTier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, TierHelper.ParseTier(req.Tier));
        string? enchName = null;
        EEnchantmentType? enchEnum = null;
        bool applyPermanentTiny = false;
        if (!isSkill && !string.IsNullOrWhiteSpace(req.Enchantment) &&
            Enum.TryParse<EEnchantmentType>(req.Enchantment.Trim(), true, out var parsedEnch))
        {
            if (parsedEnch == EEnchantmentType.Tiny)
            {
                // S-P1-3：对齐 RunEngine.TryCreatePresetCoreCard 口径——官方 Tiny 写入 PermanentAdd["Tiny"]=1 且不占普通附魔槽，
                // 避免客户端渲染重复「微型 · 微型」，同时缩减 EffectiveSize/SlotWidth 与排布占格保持一致。
                applyPermanentTiny = true;
            }
            else
            {
                enchEnum = parsedEnch;
                enchName = parsedEnch.ToString();
            }
        }

        string safeWireId = pool.ResolveSafeWireTemplateId(coreTpl.Id);
        if (!Guid.TryParse(safeWireId, out var wireGuid) || wireGuid == Guid.Empty)
            wireGuid = StandaloneCardIdentity.ResolveWireGuid(coreTpl.Id);
        if (wireGuid == Guid.Empty)
            return (false, "无法为该卡牌解析合法的协议模板 GUID", null, false);

        string? customCardId = RunState.ResolveCustomCardId(coreTpl.Id, wireGuid, pool.Get(coreTpl.Id));
        if (customCardId != null)
            run.VisualBindingsRevision++;

        string instId = $"{(isSkill ? "sbskl" : "sbitm")}_{Guid.NewGuid():N}"[..16];
        var coreCard = new CardInstance(coreTpl, clampedTier, enchName, instId);
        if (applyPermanentTiny)
        {
            var tinyMut = coreCard.TryApplyEnchantmentUnified("Tiny", DurationTarget.Permanent, run.GetMaxEnchantmentSlots());
            if (!tinyMut.Applied)
                return (false, "原版小型（Small）物品不支持附加 Tiny 缩格状态", null, false);
        }

        EInventorySection? section = null;
        EContainerSocketId? socket = null;
        bool displacedOthers = false;

        if (!isSkill)
        {
            run.UnlockedSlots = 0b11_1111_1111;
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            run.StashGrid.UnlockedMask = 0b11_1111_1111;

            bool preferStash = string.Equals(req.Section, "Stash", StringComparison.OrdinalIgnoreCase);
            var primary = preferStash ? run.StashGrid : run.HandGrid;
            var secondary = preferStash ? run.HandGrid : run.StashGrid;
            EInventorySection primarySec = preferStash ? EInventorySection.Stash : EInventorySection.Hand;
            EInventorySection secondarySec = preferStash ? EInventorySection.Hand : EInventorySection.Stash;

            var beforeSlots = primary.Cards.ToDictionary(c => c.InstanceId, c => c.StartSlot, StringComparer.Ordinal);

            bool placed = false;
            if (req.PreferredSlot is int slot && slot is >= 0 and <= 9 && primary.CountFreeUnlockedSlots() >= coreCard.SlotWidth)
            {
                placed = primary.TryPlaceWithDisplaceOrSwap(coreCard, slot);
            }
            if (!placed && primary.CountFreeUnlockedSlots() >= coreCard.SlotWidth)
            {
                placed = primary.TryAddAuto(coreCard);
            }
            if (placed)
            {
                section = primarySec;
                socket = (EContainerSocketId)Math.Clamp(coreCard.StartSlot, 0, 9);
                // 同步因挤位/换位发生槽位变化的已有卡牌，避免 RunState 与 Grid 失配
                foreach (var moved in primary.Cards)
                {
                    if (moved.InstanceId == instId) continue;
                    if (beforeSlots.TryGetValue(moved.InstanceId, out int oldSlot) && oldSlot != moved.StartSlot)
                    {
                        displacedOthers = true;
                        if (run.Cards.TryGetValue(moved.InstanceId, out var movedEntry))
                            movedEntry.Socket = (EContainerSocketId)Math.Clamp(moved.StartSlot, 0, 9);
                    }
                }
            }
            else if (secondary.CountFreeUnlockedSlots() >= coreCard.SlotWidth && secondary.TryAddAuto(coreCard))
            {
                section = secondarySec;
                socket = (EContainerSocketId)Math.Clamp(coreCard.StartSlot, 0, 9);
            }
            else
            {
                return (false, "手牌区与储藏箱均无足够空间，请先移除或调整已有物品", null, false);
            }
        }

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = isSkill ? ECardType.Skill : ECardType.Item,
            Size = isSkill ? ShopEngine.ParseSize(coreTpl.Size) : ToEntryCardSize(coreCard.EffectiveSize),
            Tier = ShopEngine.ParseTier(coreCard.Tier.ToString()),
            Enchantment = enchEnum,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = socket,
            CoreCard = coreCard,
        };
        entry.BindAlignedCoreCard(coreCard);
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry);
        RunState.PopulateMetaFromTemplate(entry, pool.Get(coreTpl.Id), coreTpl);
        SyncEntrySizeFromCore(entry, coreCard);
        run.SyncEntryFromCoreCardAndDiff(entry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instId] = entry;
        return (true, null, entry, displacedOthers);
    }

    private static ECardSize ToEntryCardSize(CardSize size) => size switch
    {
        CardSize.Large => ECardSize.Large,
        CardSize.Medium => ECardSize.Medium,
        _ => ECardSize.Small,
    };

    /// <summary>
    /// S-P1-3：对齐 RunEngine.SyncEntrySizeFromCore 口径，按 coreCard.EffectiveSize（含 Tiny 缩格）同步刷新 entry.Size。
    /// </summary>
    private static void SyncEntrySizeFromCore(RunState.CardEntry entry, CardInstance coreCard)
    {
        if (entry.Type != ECardType.Item) return;
        entry.Size = ToEntryCardSize(coreCard.EffectiveSize);
    }

    private static CardInstance EnsureSandboxCoreCard(RunState.CardEntry entry, GameDataRepository repo)
    {
        if (entry.CoreCard != null) return entry.CoreCard;
        string tplId = RunState.ResolveCoreTemplateId(entry);
        var coreTpl = repo.GetCard(tplId) ?? new BazaarCore.Models.CardTemplate
        {
            Id = tplId,
            Type = entry.Type == ECardType.Skill ? "Skill" : "Item",
            Size = entry.Size.ToString(),
            StartingTier = entry.Tier.ToString(),
        };
        var ci = new CardInstance(coreTpl, ShopEngine.ToCoreTier(entry.Tier), entry.Enchantment?.ToString(), entry.InstanceId);
        EnchantmentConvergenceHub.RestoreCoreEnchantmentsFromEntry(ci, entry);
        if (entry.Socket.HasValue) ci.StartSlot = (int)entry.Socket.Value;
        entry.BindAlignedCoreCard(ci);
        return ci;
    }

    private static void RemoveOwnedCardFromRun(RunState run, RunState.CardEntry entry)
    {
        if (entry.CoreCard != null)
        {
            run.HandGrid.Remove(entry.CoreCard);
            run.StashGrid.Remove(entry.CoreCard);
        }
        else
        {
            var inHand = run.HandGrid.Cards.FirstOrDefault(c => c.InstanceId == entry.InstanceId);
            if (inHand != null) run.HandGrid.Remove(inHand);
            var inStash = run.StashGrid.Cards.FirstOrDefault(c => c.InstanceId == entry.InstanceId);
            if (inStash != null) run.StashGrid.Remove(inStash);
        }
        run.Cards.Remove(entry.InstanceId);
    }

    private static void ApplyStatsToRun(RunState run, SandboxSetStatsRequest req)
    {
        // SA-01：统一收敛至 SetBasePlayerAttribute，严格先设 HealthMax 再设 Health，防止存在光环时基础层脱节或新血量被旧上限截断
        if (req.Gold is int g)
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, Math.Clamp(g, 0, 99999));
        if (req.Income is int inc)
            run.SetBasePlayerAttribute(EPlayerAttributeType.Income, Math.Clamp(inc, 0, 9999));
        if (req.HealthMax is int hp)
        {
            int clampedHp = Math.Clamp(hp, 50, 999999);
            run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, clampedHp);
            int effectiveMaxHp = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, clampedHp);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Health, effectiveMaxHp);
        }
        if (req.Prestige is int p)
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, Math.Clamp(p, 1, 999));
        if (req.Level is int lvl)
            run.SetBasePlayerAttribute(EPlayerAttributeType.Level, Math.Clamp(lvl, 1, 99));
        if (req.Experience is int exp)
            run.SetBasePlayerAttribute(EPlayerAttributeType.Experience, Math.Clamp(exp, 0, 99999));
        if (req.Day is int d)
        {
            run.Day = (uint)Math.Clamp(d, 1, 99);
            run.PendingPvpGhost = null;
        }
        if (req.Hour is int h)
        {
            run.Hour = (uint)Math.Clamp(h, 1, 6);
        }
        if (req.UnlockAllSlots == true)
        {
            run.UnlockedSlots = 0b11_1111_1111;
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            run.StashGrid.UnlockedMask = 0b11_1111_1111;
        }
    }

    private static int PopulateBuiltInPresetBoard(
        RunState run,
        GameDataRepository repo,
        CardPool pool,
        string? presetName,
        List<IGameSimEvent> syncEvents)
    {
        string key = (presetName ?? "default").Trim().ToLowerInvariant();
        string targetHero = key switch
        {
            var s when s.Contains("pyg") || s.Contains("shield") => HeroNames.Pygmalien,
            var s when s.Contains("dooley") || s.Contains("tech") => HeroNames.Dooley,
            var s when s.Contains("mak") || s.Contains("poison") => HeroNames.Mak,
            var s when s.Contains("stelle") => HeroNames.Stelle,
            var s when s.Contains("jules") => HeroNames.Jules,
            var s when s.Contains("karnok") || s.Contains("rage") => HeroNames.Karnok,
            var s when s.Contains("hero8") || s.Contains("tempo") || s.Contains("music") => HeroNames.Hero8,
            _ => run.Hero == EHero.Common ? HeroNames.Vanessa : run.Hero.ToString(),
        };
        string? keywordTag = key switch
        {
            var s when s.Contains("burn") => "Burn",
            var s when s.Contains("shield") => "Shield",
            var s when s.Contains("poison") => "Poison",
            var s when s.Contains("tech") => "Tech",
            var s when s.Contains("weapon") => "Weapon",
            var s when s.Contains("rage") => "Rage",
            var s when s.Contains("tempo") || s.Contains("music") => "Tempo",
            _ => null,
        };

        var itemCandidates = pool.AllItems
            .Where(c => pool.IsPlayerSpawnable(c) &&
                        (c.Heroes.Length == 0 || c.Heroes.Contains(targetHero, StringComparer.OrdinalIgnoreCase)) &&
                        (keywordTag == null || c.Tags.Contains(keywordTag, StringComparer.OrdinalIgnoreCase) || c.HiddenTags.Contains(keywordTag, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        if (itemCandidates.Count < 4)
        {
            itemCandidates = pool.AllItems
                .Where(c => pool.IsPlayerSpawnable(c) &&
                            (c.Heroes.Length == 0 || c.Heroes.Contains(targetHero, StringComparer.OrdinalIgnoreCase)))
                .ToList();
        }

        int count = 0;
        var usedSlots = 0;
        var rng = new Random(StringComparer.OrdinalIgnoreCase.GetHashCode(key) ^ 0x4F2A19);
        var shuffled = itemCandidates.OrderBy(_ => rng.Next()).ToList();
        foreach (var item in shuffled)
        {
            int width = item.Size switch { "Large" => 3, "Medium" => 2, _ => 1 };
            if (usedSlots + width > 10) continue;
            var coreTpl = repo.GetCard(item.Id);
            if (coreTpl == null) continue;
            var (ok, _, gEntry, _) = GrantCoreCardIntoRun(
                run,
                repo,
                pool,
                coreTpl,
                new SandboxGrantCardRequest(item.Id, Section: "Hand", Tier: "Diamond"));
            if (ok && gEntry != null)
            {
                AppendSpawnEvents(syncEvents, gEntry);
                usedSlots += width;
                count++;
                if (usedSlots >= 9 || count >= 6) break;
            }
        }

        // 猎人（Karnok）预设盘面同步保留开局固有钻石技能「卡诺克之怒」，避免清盘重建后丢失怒气运转能力
        var grantedPresetSkillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.Equals(targetHero, HeroNames.Karnok, StringComparison.OrdinalIgnoreCase))
        {
            var rageTpl = repo.GetCard(RunEngine.KarnokInherentStartingSkillId);
            if (rageTpl != null && grantedPresetSkillIds.Add(rageTpl.Id))
            {
                var (ok, _, gEntry, _) = GrantCoreCardIntoRun(
                    run,
                    repo,
                    pool,
                    rageTpl,
                    new SandboxGrantCardRequest(rageTpl.Id, Section: "Hand", Tier: rageTpl.DefaultTier.ToString()));
                if (ok && gEntry != null)
                {
                    AppendSpawnEvents(syncEvents, gEntry);
                    count++;
                }
            }
        }

        // 附加 2 个同英雄 Gold 技能
        var skills = pool.AllSkills
            .Where(s => pool.IsPlayerSpawnable(s) &&
                        !grantedPresetSkillIds.Contains(s.Id) &&
                        (s.Heroes.Length == 0 || s.Heroes.Contains(targetHero, StringComparer.OrdinalIgnoreCase)))
            .OrderBy(_ => rng.Next())
            .Take(2);
        foreach (var sk in skills)
        {
            var coreTpl = repo.GetCard(sk.Id);
            if (coreTpl == null) continue;
            var (ok, _, gEntry, _) = GrantCoreCardIntoRun(
                run,
                repo,
                pool,
                coreTpl,
                new SandboxGrantCardRequest(sk.Id, Section: "Hand", Tier: "Gold"));
            if (ok && gEntry != null)
            {
                AppendSpawnEvents(syncEvents, gEntry);
                count++;
            }
        }

        return count;
    }

    private static PlayerState BuildPlayerStateSnapshotForSandbox(
        RunState run,
        GameDataRepository repo,
        string playerId,
        string displayName,
        string idPrefix = "")
    {
        int hpMax = Math.Max(50, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 1000));
        int prestige = Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 99));
        int gold = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 999));
        int income = Math.Max(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, 100));
        string hero = (run.Hero == EHero.Common ? EHero.Vanessa : run.Hero).ToString();

        // D2-P2-05 & Layer 1 唯一工厂收口：统一灌注 MaxEnchantmentSlots、全分层属性与 ExclusionSet
        var ps = PlayerStateFactory.CreateFromRun(
            run: run,
            playerId: playerId,
            displayName: displayName,
            heroOverride: hero,
            initialHealthMax: hpMax,
            initialPrestige: prestige,
            initialGold: gold,
            initialIncome: income,
            dayOverride: (int)Math.Max(1, run.Day),
            hourOverride: (int)Math.Max(1, run.Hour),
            levelOverride: Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1)),
            copyExclusionSet: false,
            applyLayeredPlayerState: true,
            unlockedSlotsMask: (ushort)(run.UnlockedSlots > 0 ? run.UnlockedSlots : 1023),
            stashUnlockedMask: 1023);

        foreach (var entry in run.Cards.Values
                     .Where(c => c.Owner == ECombatantId.Player)
                     .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99))
        {
            var src = EnsureSandboxCoreCard(entry, repo);
            string cloneId = string.IsNullOrEmpty(idPrefix) ? entry.InstanceId : idPrefix + entry.InstanceId;
            // D2-P2-05：使用 CloneNonCombatState 完整保留 Permanent/Day/Hour 三层属性、AdditiveMult、附魔层、标签增删集与任务状态，并同步纳入 Stash
            var clone = src.CloneNonCombatState(cloneId);
            clone.StartSlot = entry.Socket.HasValue ? (int)entry.Socket.Value : src.StartSlot;
            clone.RefillAmmoToMax();

            if (entry.Type == ECardType.Skill)
            {
                ps.Skills.Add(clone);
            }
            else if (entry.Type == ECardType.SocketEffect)
            {
                ps.SocketEffects.Add(clone);
            }
            else if (entry.Section == EInventorySection.Stash)
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : 0;
                if (!ps.Stash.TryPlaceOrShift(clone, slot))
                    ps.Stash.TryAddAuto(clone);
            }
            else
            {
                int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : 0;
                if (!ps.Hand.TryPlaceOrShift(clone, slot))
                    ps.Hand.TryAddAuto(clone);
            }
        }

        ps.PrepareForCombat();
        return ps;
    }

    private void PersistSandboxRun(RunState run, string accountId)
    {
        run.PublishPublicSummary();
        run.BumpStateVersion();
        try
        {
            string snap = RunSnapshotSerializer.Serialize(run);
            _persistence.SaveRunSnapshot(run, accountId, snap, isCustomRule: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SandboxEngineService] 持久化沙盒对局快照失败（已忽略）: {ex.Message}");
        }
    }

    private void NotifyAdvisorAfterRelease(string accountId)
    {
        try { _advisorService?.NotifyAccountUpdated(accountId); } catch { }
    }

    private sealed class MutableSandboxCardStat
    {
        public required string InstanceId { get; init; }
        public required string TemplateId { get; init; }
        public required string Owner { get; init; }
        public int Triggers { get; set; }
        public double Damage { get; set; }
        public double Shield { get; set; }
        public double Heal { get; set; }
        public double Burn { get; set; }
        public double Poison { get; set; }
        public int CritCount { get; set; }
    }

    private static List<object> AggregateCardStatsFromEvents(
        IReadOnlyList<CombatEvent> events,
        PlayerState p1,
        PlayerState p2)
    {
        var metaById = new Dictionary<string, (string TemplateId, string Owner)>(StringComparer.Ordinal);
        foreach (var c in p1.Hand.Cards) metaById[c.InstanceId] = (c.Template.Id, "player");
        foreach (var s in p1.Skills) metaById[s.InstanceId] = (s.Template.Id, "player");
        foreach (var c in p2.Hand.Cards) metaById[c.InstanceId] = (c.Template.Id, "opponent");
        foreach (var s in p2.Skills) metaById[s.InstanceId] = (s.Template.Id, "opponent");

        var stats = new Dictionary<string, MutableSandboxCardStat>(StringComparer.Ordinal);
        foreach (var ev in events)
        {
            if (string.IsNullOrWhiteSpace(ev.SourceCardInstanceId)) continue;
            string cid = ev.SourceCardInstanceId;
            if (!stats.TryGetValue(cid, out var st))
            {
                var (tplId, owner) = metaById.TryGetValue(cid, out var m)
                    ? m
                    : (cid, ev.SourcePlayerId ?? "unknown");
                st = new MutableSandboxCardStat { InstanceId = cid, TemplateId = tplId, Owner = owner };
                stats[cid] = st;
            }

            switch (ev.Type)
            {
                case CombatEventType.CardFired:
                    st.Triggers++;
                    if (ev.IsCrit) st.CritCount++;
                    break;
                case CombatEventType.DamageApplied:
                    st.Damage += Math.Max(0, ev.Value);
                    if (ev.IsCrit) st.CritCount++;
                    break;
                case CombatEventType.ShieldApplied:
                    st.Shield += Math.Max(0, ev.Value);
                    break;
                case CombatEventType.HealApplied:
                    st.Heal += Math.Max(0, ev.Value);
                    break;
                case CombatEventType.BurnApplied:
                    st.Burn += Math.Max(0, ev.Value);
                    break;
                case CombatEventType.PoisonApplied:
                    st.Poison += Math.Max(0, ev.Value);
                    break;
            }
        }

        return stats.Values
            .OrderByDescending(cs => cs.Damage + cs.Burn + cs.Poison + cs.Shield)
            .Select(cs => (object)new
            {
                instanceId = cs.InstanceId,
                templateId = cs.TemplateId,
                owner = cs.Owner,
                triggers = cs.Triggers,
                damage = Math.Round(cs.Damage, 1),
                shield = Math.Round(cs.Shield, 1),
                heal = Math.Round(cs.Heal, 1),
                burn = Math.Round(cs.Burn, 1),
                poison = Math.Round(cs.Poison, 1),
                critCount = cs.CritCount,
            })
            .ToList();
    }

    private static string ResolveDisplayName(GameDataRepository repo, BazaarCore.Models.CardTemplate tpl)
    {
        var zh = repo.Localization.GetLocalizedText(tpl.Localization?.Title);
        return !string.IsNullOrWhiteSpace(zh) ? zh : tpl.InternalName;
    }

    private static object BuildBoardSnapshotDto(RunState run, GameDataRepository repo, string? highlightInstanceId = null)
    {
        var hand = new List<object>();
        var stash = new List<object>();
        var skills = new List<object>();

        foreach (var c in run.Cards.Values.Where(x => x.Owner == ECombatantId.Player).OrderBy(x => x.Socket.HasValue ? (int)x.Socket.Value : 99))
        {
            string coreId = RunState.ResolveCoreTemplateId(c);
            var tpl = repo.GetCard(coreId);
            var dto = new
            {
                instanceId = c.InstanceId,
                templateId = coreId,
                wireTemplateId = c.TemplateId.ToString(),
                name = tpl != null ? ResolveDisplayName(repo, tpl) : coreId,
                type = c.Type.ToString(),
                size = c.Size.ToString(),
                tier = c.Tier.ToString(),
                enchantment = c.Enchantment?.ToString(),
                section = c.Section?.ToString(),
                socket = c.Socket.HasValue ? (int)c.Socket.Value : (int?)null,
                attributes = c.Attributes.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            };
            if (c.Type == ECardType.Skill) skills.Add(dto);
            else if (c.Section == EInventorySection.Stash) stash.Add(dto);
            else hand.Add(dto);
        }

        return new
        {
            runId = run.RunId,
            day = run.Day,
            hour = run.Hour,
            hero = run.Hero.ToString(),
            highlightInstanceId,
            visualBindingsRevision = run.VisualBindingsRevision,
            stats = run.PlayerAttributes.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            hand,
            stash,
            skills,
        };
    }
}
