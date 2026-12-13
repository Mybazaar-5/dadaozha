using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using BazaarServer.Game;
using Microsoft.Extensions.DependencyInjection;

namespace BazaarServer.Arena;

/// <summary>
/// 竞技场单张物品规格（同时兼容 #6 极简契约字段 socket/size/attributes 与 GhostBoard 字段 slot/width/permanentAttributes）。
/// </summary>
public sealed class ArenaItemSpec
{
    public string TemplateId { get; set; } = string.Empty;
    public string? Name { get; set; }
    public int Socket { get; set; }
    public int? Slot { get; set; }
    public string? Size { get; set; }
    public int? Width { get; set; }
    public string Tier { get; set; } = "Bronze";
    public string? Enchantment { get; set; }
    public List<string>? ExtraEnchantments { get; set; }
    public Dictionary<string, int>? Attributes { get; set; }
    public Dictionary<string, int>? PermanentAttributes { get; set; }
    public Dictionary<string, double>? PermanentAdd { get; set; }
    public Dictionary<string, double>? PermanentMult { get; set; }
    public List<string>? CompletedQuests { get; set; }
    public Dictionary<string, double>? QuestProgress { get; set; }
    public List<string>? ExtraTags { get; set; }

    [JsonIgnore]
    public int EffectiveSocket => Slot ?? Socket;

    public ArenaItemSpec Clone() => new()
    {
        TemplateId = TemplateId,
        Name = Name,
        Socket = Socket,
        Slot = Slot,
        Size = Size,
        Width = Width,
        Tier = Tier,
        Enchantment = Enchantment,
        ExtraEnchantments = ExtraEnchantments != null ? new List<string>(ExtraEnchantments) : null,
        Attributes = Attributes != null ? new Dictionary<string, int>(Attributes, StringComparer.OrdinalIgnoreCase) : null,
        PermanentAttributes = PermanentAttributes != null ? new Dictionary<string, int>(PermanentAttributes, StringComparer.OrdinalIgnoreCase) : null,
        PermanentAdd = PermanentAdd != null ? new Dictionary<string, double>(PermanentAdd, StringComparer.OrdinalIgnoreCase) : null,
        PermanentMult = PermanentMult != null ? new Dictionary<string, double>(PermanentMult, StringComparer.OrdinalIgnoreCase) : null,
        CompletedQuests = CompletedQuests != null ? new List<string>(CompletedQuests) : null,
        QuestProgress = QuestProgress != null ? new Dictionary<string, double>(QuestProgress, StringComparer.OrdinalIgnoreCase) : null,
        ExtraTags = ExtraTags != null ? new List<string>(ExtraTags) : null,
    };
}

/// <summary>竞技场单个技能规格。</summary>
public sealed class ArenaSkillSpec
{
    public string TemplateId { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string Tier { get; set; } = "Bronze";
    public Dictionary<string, int>? Attributes { get; set; }
    public Dictionary<string, int>? PermanentAttributes { get; set; }
    public Dictionary<string, double>? PermanentAdd { get; set; }
    public Dictionary<string, double>? PermanentMult { get; set; }
    public List<string>? ExtraTags { get; set; }

    public ArenaSkillSpec Clone() => new()
    {
        TemplateId = TemplateId,
        Name = Name,
        Tier = Tier,
        Attributes = Attributes != null ? new Dictionary<string, int>(Attributes, StringComparer.OrdinalIgnoreCase) : null,
        PermanentAttributes = PermanentAttributes != null ? new Dictionary<string, int>(PermanentAttributes, StringComparer.OrdinalIgnoreCase) : null,
        PermanentAdd = PermanentAdd != null ? new Dictionary<string, double>(PermanentAdd, StringComparer.OrdinalIgnoreCase) : null,
        PermanentMult = PermanentMult != null ? new Dictionary<string, double>(PermanentMult, StringComparer.OrdinalIgnoreCase) : null,
        ExtraTags = ExtraTags != null ? new List<string>(ExtraTags) : null,
    };
}

/// <summary>竞技场单个插槽特效规格（支持 effectType="Stove"/"Cooler" 或直接传模板 GUID）。</summary>
public sealed class ArenaSocketEffectSpec
{
    public int Socket { get; set; }
    public int? Slot { get; set; }
    public string EffectType { get; set; } = string.Empty;
    public string? TemplateId { get; set; }
    public string? Tier { get; set; }
    public string? Enchantment { get; set; }
    public Dictionary<string, int>? Attributes { get; set; }

    [JsonIgnore]
    public int EffectiveSocket => Slot ?? Socket;

    public ArenaSocketEffectSpec Clone() => new()
    {
        Socket = Socket,
        Slot = Slot,
        EffectType = EffectType,
        TemplateId = TemplateId,
        Tier = Tier,
        Enchantment = Enchantment,
        Attributes = Attributes != null ? new Dictionary<string, int>(Attributes, StringComparer.OrdinalIgnoreCase) : null,
    };
}

/// <summary>
/// 竞技场统一盘面规格（#6 冻结契约）：
/// 服务端同时接受明文 items/skills/socketEffects 与 shareCode（BZR1: 离线码 / BZ-XXXX-XXXX 短码）。
/// </summary>
public sealed class ArenaBoardSpec
{
    public string Name { get; set; } = string.Empty;
    public string Hero { get; set; } = "Vanessa";
    public int Day { get; set; } = 1;
    public int Level { get; set; } = 1;
    public int HealthMax { get; set; } = 300;
    public int HealthRegen { get; set; }
    public int Shield { get; set; }
    public int Gold { get; set; }
    public int? Income { get; set; }
    public int CritChance { get; set; }
    public int PercentDamageReduction { get; set; }
    public int Burn { get; set; }
    public int Poison { get; set; }
    public int? Prestige { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int? UnlockedSlotsMask { get; set; }
    public string? ShareCode { get; set; }
    public List<ArenaItemSpec>? Items { get; set; }
    public List<ArenaSkillSpec>? Skills { get; set; }
    public List<ArenaSocketEffectSpec>? SocketEffects { get; set; }

    public ArenaBoardSpec Clone() => new()
    {
        Name = Name,
        Hero = Hero,
        Day = Day,
        Level = Level,
        HealthMax = HealthMax,
        HealthRegen = HealthRegen,
        Shield = Shield,
        Gold = Gold,
        Income = Income,
        CritChance = CritChance,
        PercentDamageReduction = PercentDamageReduction,
        Burn = Burn,
        Poison = Poison,
        Prestige = Prestige,
        Wins = Wins,
        Losses = Losses,
        UnlockedSlotsMask = UnlockedSlotsMask,
        ShareCode = ShareCode,
        Items = Items?.Select(i => i.Clone()).ToList(),
        Skills = Skills?.Select(s => s.Clone()).ToList(),
        SocketEffects = SocketEffects?.Select(se => se.Clone()).ToList(),
    };
}

/// <summary>
/// 独立驻留内存的 3D 竞技场会话（1v1 / 1vN 车轮连播）：
/// 严格与 SessionStore、SessionRegistry 与 SQLite runs/pvp_ghosts/accounts/mode_leaderboards/replays 物理隔离。
/// </summary>
public sealed class ArenaDuelSession
{
    public required string Sid { get; init; }
    /// <summary>归一化后的小写无横杠账号键（兼容 Guid("D") 与 Guid("N")）。</summary>
    public required string AccountId { get; init; }
    public required string Username { get; init; }
    public required ArenaBoardSpec SideA { get; init; }
    public required List<ArenaBoardSpec> Opponents { get; init; }
    public List<string> ModIds { get; init; } = new();
    /// <summary>发起竞技场时玩家已存在的普通/排位活跃局 RunId（仅用于向玩家展示“已保留”，绝不修改或删除）。</summary>
    public string? PreservedActiveRunId { get; init; }

    public int RoundIndex { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int Draws { get; set; }
    public bool IsActivated { get; set; }
    public bool IsCompleted { get; set; }
    public long RequestId;

    /// <summary>当前轮临时内存 RunState（绝不写入 SQLite runs 表）。</summary>
    public RunState? CurrentRun { get; set; }
    /// <summary>当前轮桌面 PvpEncounter 卡的实例 ID。</summary>
    public string? CurrentEncounterInstanceId { get; set; }
    /// <summary>当前轮 SideA 物品实例 ID -> SideA.Items 索引映射（拖拽换位后同步保留布局）。</summary>
    public Dictionary<string, int> PlayerItemIndexByInstanceId { get; } = new(StringComparer.Ordinal);

    public DateTime CreatedAtUtc { get; init; }
    public DateTime LastActivityAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>单会话独立命令串行锁，绝不与普通局 Session.Gate 交叉。</summary>
    public readonly SemaphoreSlim Gate = new(1, 1);

    public int TotalRounds => Opponents.Count;

    public ArenaBoardSpec? CurrentOpponent =>
        RoundIndex >= 0 && RoundIndex < Opponents.Count ? Opponents[RoundIndex] : null;

    public void Touch(DateTime nowUtc, TimeSpan ttl)
    {
        LastActivityAtUtc = nowUtc;
        ExpiresAtUtc = nowUtc.Add(ttl);
    }
}

/// <summary>
/// 纯内存 3D 竞技场会话注册表：
/// - 独立于常规 SessionStore / SessionRegistry，Sid 恒以 "arena_" 为前缀；
/// - 默认 15 分钟无活动自动过期清理；
/// - 100% 绝不写 SQLite 任何表，保障普通/排位活跃存档绝对零顶档。
/// </summary>
public sealed class ArenaSessionStore
{
    public const string SidPrefix = "arena_";
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, ArenaDuelSession> _bySid = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sidByAccount = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _ttl;

    [ActivatorUtilitiesConstructor]
    public ArenaSessionStore()
        : this(utcNowProvider: null, ttl: null)
    {
    }

    public ArenaSessionStore(Func<DateTime>? utcNowProvider, TimeSpan? ttl = null)
    {
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _ttl = ttl is { Ticks: > 0 } customTtl ? customTtl : DefaultTtl;
    }

    public int ActiveCount => _bySid.Count;

    public static bool IsArenaSid(string? sid)
        => !string.IsNullOrEmpty(sid) && sid.StartsWith(SidPrefix, StringComparison.Ordinal);

    /// <summary>统一归一化账号键为小写无横杠格式（兼容 PlannerSessionStore 的 Guid("D") 与 GameServerEndpoints 的 Guid("N")）。</summary>
    public static string NormalizeAccountKey(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return string.Empty;
        string trimmed = accountId.Trim();
        return Guid.TryParse(trimmed, out var guid)
            ? guid.ToString("N")
            : trimmed.Replace("-", string.Empty).ToLowerInvariant();
    }

    /// <summary>
    /// 装载/武装一条新的 3D 竞技场对战队列（若同账号已有旧竞技场队列则原子替换，绝不触碰普通局）。
    /// </summary>
    public ArenaDuelSession Arm(
        string accountId,
        string username,
        ArenaBoardSpec sideA,
        IReadOnlyList<ArenaBoardSpec> opponents,
        IReadOnlyList<string>? modIds = null,
        string? preservedActiveRunId = null)
    {
        string accountKey = NormalizeAccountKey(accountId);
        if (string.IsNullOrEmpty(accountKey))
            throw new ArgumentException("AccountId cannot be empty.", nameof(accountId));
        ArgumentNullException.ThrowIfNull(sideA);
        ArgumentNullException.ThrowIfNull(opponents);
        if (opponents.Count == 0)
            throw new ArgumentException("Opponents cannot be empty.", nameof(opponents));

        DateTime now = _utcNow();
        var session = new ArenaDuelSession
        {
            Sid = SidPrefix + Guid.NewGuid().ToString("N"),
            AccountId = accountKey,
            Username = string.IsNullOrWhiteSpace(username) ? "Player" : username.Trim(),
            SideA = sideA.Clone(),
            Opponents = opponents.Select(o => o.Clone()).ToList(),
            ModIds = modIds != null
                ? modIds.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>(),
            PreservedActiveRunId = string.IsNullOrWhiteSpace(preservedActiveRunId) ? null : preservedActiveRunId.Trim(),
            RoundIndex = 0,
            IsActivated = false,
            IsCompleted = false,
            CreatedAtUtc = now,
            LastActivityAtUtc = now,
            ExpiresAtUtc = now.Add(_ttl),
        };

        _bySid[session.Sid] = session;

        string? previousSid = null;
        _sidByAccount.AddOrUpdate(
            accountKey,
            _ => session.Sid,
            (_, oldSid) =>
            {
                previousSid = oldSid;
                return session.Sid;
            });

        if (!string.IsNullOrEmpty(previousSid) && !string.Equals(previousSid, session.Sid, StringComparison.Ordinal))
        {
            _bySid.TryRemove(previousSid, out _);
        }

        return session;
    }

    /// <summary>
    /// 供 POST /sessions 路由检查：若该账号存在未过期、未完结的竞技场队列，则激活或续接该会话并刷新 TTL。
    /// </summary>
    public bool TryActivateOrResume(string? accountId, out ArenaDuelSession? session)
    {
        session = null;
        string accountKey = NormalizeAccountKey(accountId);
        if (string.IsNullOrEmpty(accountKey))
            return false;

        if (!_sidByAccount.TryGetValue(accountKey, out string? sid) || string.IsNullOrEmpty(sid))
            return false;

        if (!_bySid.TryGetValue(sid, out var candidate) || candidate == null)
        {
            _sidByAccount.TryRemove(new KeyValuePair<string, string>(accountKey, sid));
            return false;
        }

        DateTime now = _utcNow();
        if (candidate.IsCompleted || candidate.ExpiresAtUtc <= now)
        {
            RemoveInternal(candidate);
            return false;
        }

        candidate.IsActivated = true;
        candidate.Touch(now, _ttl);
        session = candidate;
        return true;
    }

    /// <summary>按 arena_ 前缀 sid 查询活跃竞技场会话（过期或已终结时自动清理并返回 null）。</summary>
    public ArenaDuelSession? GetBySid(string? sid)
    {
        if (!IsArenaSid(sid))
            return null;

        if (!_bySid.TryGetValue(sid!, out var session) || session == null)
            return null;

        DateTime now = _utcNow();
        if (session.IsCompleted || session.ExpiresAtUtc <= now)
        {
            RemoveInternal(session);
            return null;
        }

        session.Touch(now, _ttl);
        return session;
    }

    /// <summary>按账号查询当前未过期、未完结的竞技场会话（只读查看，不改变 IsActivated）。</summary>
    public ArenaDuelSession? GetByAccount(string? accountId)
    {
        string accountKey = NormalizeAccountKey(accountId);
        if (string.IsNullOrEmpty(accountKey))
            return null;

        if (!_sidByAccount.TryGetValue(accountKey, out string? sid) || string.IsNullOrEmpty(sid))
            return null;

        if (!_bySid.TryGetValue(sid, out var session) || session == null)
        {
            _sidByAccount.TryRemove(new KeyValuePair<string, string>(accountKey, sid));
            return null;
        }

        DateTime now = _utcNow();
        if (session.IsCompleted || session.ExpiresAtUtc <= now)
        {
            RemoveInternal(session);
            return null;
        }

        return session;
    }

    /// <summary>按 sid 安全移除竞技场会话（不触碰任何普通局）。</summary>
    public bool RemoveBySid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
            return false;

        if (!_bySid.TryRemove(sid, out var removed) || removed == null)
            return false;

        _sidByAccount.TryRemove(new KeyValuePair<string, string>(removed.AccountId, removed.Sid));
        return true;
    }

    /// <summary>按账号安全移除当前竞技场队列（不触碰任何普通局）。</summary>
    public bool RemoveByAccount(string? accountId)
    {
        string accountKey = NormalizeAccountKey(accountId);
        if (string.IsNullOrEmpty(accountKey))
            return false;

        if (!_sidByAccount.TryRemove(accountKey, out string? sid) || string.IsNullOrEmpty(sid))
            return false;

        _bySid.TryRemove(sid, out _);
        return true;
    }

    /// <summary>清理全部已过期或已完结的竞技场会话（供 Program.cs 定时清理协程调用）。</summary>
    public int PruneExpired()
    {
        DateTime now = _utcNow();
        int removed = 0;

        foreach (var kv in _bySid)
        {
            var s = kv.Value;
            if (s == null || s.IsCompleted || s.ExpiresAtUtc <= now)
            {
                if (RemoveInternal(s, kv.Key))
                    removed++;
            }
        }

        foreach (var kv in _sidByAccount)
        {
            if (!_bySid.ContainsKey(kv.Value))
                _sidByAccount.TryRemove(kv);
        }

        return removed;
    }

    private bool RemoveInternal(ArenaDuelSession? session, string? sidFallback = null)
    {
        string? sid = session?.Sid ?? sidFallback;
        bool removed = false;
        if (!string.IsNullOrEmpty(sid))
            removed = _bySid.TryRemove(sid, out _);
        if (session != null && !string.IsNullOrEmpty(session.AccountId))
            _sidByAccount.TryRemove(new KeyValuePair<string, string>(session.AccountId, session.Sid));
        return removed;
    }
}
