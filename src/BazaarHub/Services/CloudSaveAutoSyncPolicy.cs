using System.Globalization;
using System.Text.RegularExpressions;

namespace BazaarHub.Services;

/// <summary>
/// 本地与云端存档进度的严格偏序比较结果（绝不在存在分歧时猜测覆盖）。
/// </summary>
public enum CloudSaveProgressRelation
{
    Unknown = 0,
    Equal = 1,
    CloudStrictlyAhead = 2,
    LocalStrictlyAhead = 3,
    Diverged = 4
}

/// <summary>
/// 启动游戏前「自动同步云存档」拉取判定结果。
/// </summary>
public enum AutoSyncPullAction
{
    SkipDisabled = 0,
    SkipNoCloudSave = 1,
    SkipUpToDate = 2,
    AutoDownload = 3,
    AskUserConflict = 4
}

/// <summary>
/// 游戏退出后「自动同步云存档」上传判定结果。
/// </summary>
public enum AutoSyncUploadAction
{
    SkipDisabled = 0,
    SkipNoLocalSave = 1,
    SkipNoLocalChanges = 2,
    AutoUpload = 3,
    AskUserConflict = 4
}

/// <summary>
/// 本机存档元数据快照（用于自动同步前与云端元数据严格比对，杜绝旧档覆盖新档）。
/// </summary>
public sealed class LocalSaveMetadataSnapshot
{
    public bool HasLocalSave { get; init; }
    public DateTimeOffset? LocalModifiedAtUtc { get; init; }
    public CloudSaveSummary Summary { get; init; } = new();
}

/// <summary>
/// 自动同步安全判定结论（纯值对象，便于界面展示人话提示与单元测试断言）。
/// </summary>
public sealed class AutoSyncDecision<TAction> where TAction : struct, Enum
{
    public TAction Action { get; init; }
    public string ReasonCode { get; init; } = string.Empty;
    public string FriendlyMessage { get; init; } = string.Empty;
    public CloudSaveProgressRelation ProgressRelation { get; init; }
    public bool LocalDirty { get; init; }
}

/// <summary>
/// 双端一致（PC BazaarHub ↔ Android）的「自动同步云存档」防覆盖安全决策引擎（纯函数、零 I/O）。
/// 安全红线：
/// 1. 自动下载与自动上传前必须同时核验版本号、修改时间戳（30 秒时钟容差）与进度摘要（场次/胜场/排位/进行中对局）；
/// 2. 凡检测本机与云端均有新变动、云端更旧、或任一方进度出现倒退/分歧，绝不静默覆盖，一律升级为玩家明确确认。
/// </summary>
public static class CloudSaveAutoSyncPolicy
{
    public static readonly TimeSpan DefaultTimestampTolerance = TimeSpan.FromSeconds(30);

    private static readonly Regex RankTierDivisionRegex = new(
        @"(青铜|白银|黄金|钻石|传奇)\s*(?:([IVX]+))?(?:\s*\((?:(\d+)\s*/\s*5★|MMR\s*(\d+))\))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ActiveRunDayRegex = new(
        @"第\s*(\d+)\s*天",
        RegexOptions.Compiled);

    private static readonly Regex ActiveRunWinsRegex = new(
        @"(\d+)\s*胜",
        RegexOptions.Compiled);

    /// <summary>
    /// 解析排位显示文本为可比较的单调数值分（青铜 &lt; 白银 &lt; 黄金 &lt; 钻石 &lt; 传奇）。
    /// 无法识别格式时返回 false，避免误判排位高低。
    /// </summary>
    public static bool TryParseRankScore(string? rankLabel, out long score)
    {
        score = 0;
        if (string.IsNullOrWhiteSpace(rankLabel))
            return false;

        Match m = RankTierDivisionRegex.Match(rankLabel.Trim());
        if (!m.Success)
            return false;

        string tierStr = m.Groups[1].Value;
        int tierIdx = tierStr switch
        {
            "青铜" => 0,
            "白银" => 1,
            "黄金" => 2,
            "钻石" => 3,
            "传奇" => 4,
            _ => -1
        };
        if (tierIdx < 0)
            return false;

        if (tierIdx == 4)
        {
            int mmr = 0;
            if (m.Groups[4].Success && int.TryParse(m.Groups[4].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMmr))
            {
                mmr = Math.Max(0, parsedMmr);
            }
            score = 4_000_000L + mmr;
            return true;
        }

        // V(最低)=0 < IV=1 < III=2 < II=3 < I(最高)=4
        int divRank = m.Groups[2].Success
            ? m.Groups[2].Value.ToUpperInvariant() switch
            {
                "V" => 0,
                "IV" => 1,
                "III" => 2,
                "II" => 3,
                "I" => 4,
                _ => 0
            }
            : 0;

        int stars = 0;
        if (m.Groups[3].Success && int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStars))
        {
            stars = Math.Clamp(parsedStars, 0, 5);
        }

        score = tierIdx * 1_000_000L + divRank * 10_000L + stars * 100L;
        return true;
    }

    /// <summary>
    /// 解析进行中对局摘要中的天数与胜场（例如「第 7 天（4 胜）」或「进行中：第 7 天 · 4 胜」）。
    /// </summary>
    public static bool TryParseActiveRunProgress(string? activeRunSummary, out int day, out int wins)
    {
        day = 0;
        wins = 0;
        if (string.IsNullOrWhiteSpace(activeRunSummary))
            return false;

        Match dayMatch = ActiveRunDayRegex.Match(activeRunSummary);
        if (!dayMatch.Success || !int.TryParse(dayMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out day))
            return false;

        Match winsMatch = ActiveRunWinsRegex.Match(activeRunSummary);
        if (winsMatch.Success && int.TryParse(winsMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w))
        {
            wins = Math.Max(0, w);
        }
        return day > 0;
    }

    /// <summary>
    /// 对本机与云端的进度摘要做严格偏序比对（任一维度出现相反方向则判为 Diverged，绝不臆测覆盖）。
    /// </summary>
    public static CloudSaveProgressRelation CompareProgress(CloudSaveSummary? local, CloudSaveSummary? cloud)
    {
        if (local == null || cloud == null || !local.HasKnownStats || !cloud.HasKnownStats)
            return CloudSaveProgressRelation.Unknown;

        bool localAhead = false;
        bool cloudAhead = false;

        if (local.RunsCompleted > cloud.RunsCompleted) localAhead = true;
        else if (cloud.RunsCompleted > local.RunsCompleted) cloudAhead = true;

        if (local.Victories > cloud.Victories) localAhead = true;
        else if (cloud.Victories > local.Victories) cloudAhead = true;

        bool hasLocalRank = TryParseRankScore(local.RankLabel, out long localRank);
        bool hasCloudRank = TryParseRankScore(cloud.RankLabel, out long cloudRank);
        if (hasLocalRank && hasCloudRank)
        {
            if (localRank > cloudRank) localAhead = true;
            else if (cloudRank > localRank) cloudAhead = true;
        }
        else if (!string.Equals(NormalizeText(local.RankLabel), NormalizeText(cloud.RankLabel), StringComparison.OrdinalIgnoreCase))
        {
            if (hasLocalRank && !hasCloudRank) localAhead = true;
            else if (hasCloudRank && !hasLocalRank) cloudAhead = true;
        }

        string localActive = NormalizeText(local.ActiveRunSummary);
        string cloudActive = NormalizeText(cloud.ActiveRunSummary);
        if (!string.Equals(localActive, cloudActive, StringComparison.OrdinalIgnoreCase))
        {
            bool localHasActive = !string.IsNullOrEmpty(localActive);
            bool cloudHasActive = !string.IsNullOrEmpty(cloudActive);

            if (localHasActive && !cloudHasActive)
            {
                // 若云端已完成场次更多，说明云端可能刚打完那一局，不把本机旧进行中对局算作领先
                if (cloud.RunsCompleted <= local.RunsCompleted)
                {
                    localAhead = true;
                }
            }
            else if (cloudHasActive && !localHasActive)
            {
                if (local.RunsCompleted <= cloud.RunsCompleted)
                {
                    cloudAhead = true;
                }
            }
            else if (localHasActive && cloudHasActive)
            {
                bool lp = TryParseActiveRunProgress(localActive, out int lDay, out int lWins);
                bool cp = TryParseActiveRunProgress(cloudActive, out int cDay, out int cWins);
                if (lp && cp)
                {
                    if (lDay > cDay || (lDay == cDay && lWins > cWins)) localAhead = true;
                    else if (cDay > lDay || (cDay == lDay && cWins > lWins)) cloudAhead = true;
                    else
                    {
                        localAhead = true;
                        cloudAhead = true;
                    }
                }
                else
                {
                    // 双方都有进行中对局但文本不同，保守按分歧处理
                    localAhead = true;
                    cloudAhead = true;
                }
            }
        }

        if (localAhead && cloudAhead) return CloudSaveProgressRelation.Diverged;
        if (cloudAhead) return CloudSaveProgressRelation.CloudStrictlyAhead;
        if (localAhead) return CloudSaveProgressRelation.LocalStrictlyAhead;
        return CloudSaveProgressRelation.Equal;
    }

    /// <summary>
    /// 判定本机存档自上次与云端对齐后是否发生了新变动。
    /// </summary>
    public static bool HasLocalChangedSinceLastSync(
        LocalSaveMetadataSnapshot local,
        CloudSaveSession session,
        TimeSpan? timestampTolerance = null)
    {
        if (!local.HasLocalSave)
            return false;

        TimeSpan tolerance = timestampTolerance ?? DefaultTimestampTolerance;

        // 尚未建立同步基线（首次开启自动同步或从未通过本机同步过）：只要本机已有进度或本地存档，即按存在本机数据保守对待
        if (session.LastSyncedRevision <= 0)
        {
            return local.Summary.HasAnyProgress || !local.Summary.HasKnownStats;
        }

        // 1. 进度摘要对比上次同步基线发生变化
        CloudSaveSummary? baseline = session.GetLastSyncedSummary();
        if (baseline != null && local.Summary.HasKnownStats)
        {
            if (!SummariesEquivalent(local.Summary, baseline))
            {
                return true;
            }
        }

        // 2. 本地存档写入时间晚于上次同步时间（超出时钟漂移容差）
        if (local.LocalModifiedAtUtc.HasValue && session.TryGetLastSyncedAtUtc(out DateTimeOffset lastSyncUtc))
        {
            if (local.LocalModifiedAtUtc.Value > lastSyncUtc + tolerance)
            {
                return true;
            }
        }
        else if (!session.HasLastSyncedSummary && !session.TryGetLastSyncedAtUtc(out _))
        {
            // 旧版会话尚未记录基线时间/摘要，若有本地存档保守视为可能已改动，防止误覆盖
            return true;
        }

        return false;
    }

    /// <summary>
    /// 评估启动游戏前是否可以安全自动拉取云端最新存档。
    /// </summary>
    public static AutoSyncDecision<AutoSyncPullAction> EvaluatePreLaunchPull(
        bool autoSyncEnabled,
        CloudSaveSession? session,
        CloudSaveSlotInfo? cloudLatest,
        LocalSaveMetadataSnapshot local,
        TimeSpan? timestampTolerance = null)
    {
        if (!autoSyncEnabled || session == null)
        {
            return new AutoSyncDecision<AutoSyncPullAction>
            {
                Action = AutoSyncPullAction.SkipDisabled,
                ReasonCode = "DISABLED_OR_LOGGED_OUT",
                FriendlyMessage = "未开启自动同步或尚未登录云存档。"
            };
        }

        if (cloudLatest == null || cloudLatest.Revision <= 0)
        {
            return new AutoSyncDecision<AutoSyncPullAction>
            {
                Action = AutoSyncPullAction.SkipNoCloudSave,
                ReasonCode = "NO_CLOUD_SAVE",
                FriendlyMessage = "云端暂无存档，直接启动游戏。"
            };
        }

        TimeSpan tolerance = timestampTolerance ?? DefaultTimestampTolerance;
        CloudSaveProgressRelation relation = CompareProgress(local.Summary, cloudLatest.Summary);
        bool localDirty = HasLocalChangedSinceLastSync(local, session, tolerance);

        // 云端版本号未高于本机已同步基线
        if (cloudLatest.Revision <= session.LastSyncedRevision)
        {
            // 若本机压根没有存档文件（如清空本地目录后重装），则询问是否恢复云端，不静默跳过也不静默覆盖
            if (!local.HasLocalSave && cloudLatest.Summary.HasAnyProgress)
            {
                return new AutoSyncDecision<AutoSyncPullAction>
                {
                    Action = AutoSyncPullAction.AutoDownload,
                    ReasonCode = "LOCAL_EMPTY_RESTORE_CLOUD",
                    FriendlyMessage = "本机暂无存档，将自动从云端同步最新进度。",
                    ProgressRelation = relation,
                    LocalDirty = false
                };
            }

            return new AutoSyncDecision<AutoSyncPullAction>
            {
                Action = AutoSyncPullAction.SkipUpToDate,
                ReasonCode = "CLOUD_NOT_NEWER",
                FriendlyMessage = "本机存档已是最新，无需下载。",
                ProgressRelation = relation,
                LocalDirty = localDirty
            };
        }

        // 以下均为 cloudLatest.Revision > session.LastSyncedRevision（云端有新版本）

        // 场景 A：本机无存档，或明确是 0 场空档且未脏 -> 可安全自动拉取
        bool localIsConfirmedBlank = !local.HasLocalSave ||
                                     (local.Summary.HasKnownStats && !local.Summary.HasAnyProgress && !localDirty);
        if (localIsConfirmedBlank)
        {
            return new AutoSyncDecision<AutoSyncPullAction>
            {
                Action = AutoSyncPullAction.AutoDownload,
                ReasonCode = "SAFE_PULL_EMPTY_LOCAL",
                FriendlyMessage = "检测到云端有新存档，本机为初始状态，正在自动同步。",
                ProgressRelation = relation,
                LocalDirty = false
            };
        }

        // 场景 B：本机自上次同步后也有改动（双端并发游玩，或首次启用自动同步但两端都有进度）-> 绝不静默覆盖！
        if (localDirty)
        {
            return new AutoSyncDecision<AutoSyncPullAction>
            {
                Action = AutoSyncPullAction.AskUserConflict,
                ReasonCode = "CONFLICT_LOCAL_AND_CLOUD_BOTH_MODIFIED",
                FriendlyMessage = "本机和云端都有新进度，请确认要保留哪一份存档。",
                ProgressRelation = relation,
                LocalDirty = true
            };
        }

        // 场景 C：即使本机未标脏，仍做防倒退硬核验——若云端进度反而落后于本机，绝不静默降级！
        if (relation == CloudSaveProgressRelation.LocalStrictlyAhead || relation == CloudSaveProgressRelation.Diverged)
        {
            return new AutoSyncDecision<AutoSyncPullAction>
            {
                Action = AutoSyncPullAction.AskUserConflict,
                ReasonCode = "CONFLICT_CLOUD_REGRESSION_OR_DIVERGED",
                FriendlyMessage = "云端存档进度与本机存在差异，为防止丢失进度，请确认后再决定是否覆盖。",
                ProgressRelation = relation,
                LocalDirty = false
            };
        }

        // 场景 D：时间戳核验——若云端上传时间明显早于本机文件修改时间且云端进度未严格领先，绝不静默覆盖！
        if (local.LocalModifiedAtUtc.HasValue &&
            cloudLatest.TryParseUploadedAtUtc(out DateTimeOffset cloudUtc) &&
            cloudUtc + tolerance < local.LocalModifiedAtUtc.Value &&
            relation != CloudSaveProgressRelation.CloudStrictlyAhead)
        {
            return new AutoSyncDecision<AutoSyncPullAction>
            {
                Action = AutoSyncPullAction.AskUserConflict,
                ReasonCode = "CONFLICT_CLOUD_TIMESTAMP_OLDER",
                FriendlyMessage = "云端存档的时间比本机更早，为避免旧档覆盖新档，请确认后再操作。",
                ProgressRelation = relation,
                LocalDirty = false
            };
        }

        return new AutoSyncDecision<AutoSyncPullAction>
        {
            Action = AutoSyncPullAction.AutoDownload,
            ReasonCode = "SAFE_PULL_CLEAN_LOCAL",
            FriendlyMessage = "检测到云端有更新的存档，正在自动备份本机并同步最新进度。",
            ProgressRelation = relation,
            LocalDirty = false
        };
    }

    /// <summary>
    /// 评估游戏退出后是否可以安全自动上传本机最新存档。
    /// </summary>
    public static AutoSyncDecision<AutoSyncUploadAction> EvaluatePostExitUpload(
        bool autoSyncEnabled,
        CloudSaveSession? session,
        CloudSaveSlotInfo? cloudLatest,
        LocalSaveMetadataSnapshot local,
        TimeSpan? timestampTolerance = null)
    {
        if (!autoSyncEnabled || session == null)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.SkipDisabled,
                ReasonCode = "DISABLED_OR_LOGGED_OUT",
                FriendlyMessage = "未开启自动同步或尚未登录云存档。"
            };
        }

        if (!local.HasLocalSave)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.SkipNoLocalSave,
                ReasonCode = "NO_LOCAL_SAVE",
                FriendlyMessage = "本机暂无可上传的存档。"
            };
        }

        TimeSpan tolerance = timestampTolerance ?? DefaultTimestampTolerance;
        CloudSaveProgressRelation relation = cloudLatest != null
            ? CompareProgress(local.Summary, cloudLatest.Summary)
            : CloudSaveProgressRelation.LocalStrictlyAhead;
        bool localDirty = HasLocalChangedSinceLastSync(local, session, tolerance);

        // 防空档覆盖云端进度
        if (cloudLatest != null &&
            cloudLatest.Summary.HasAnyProgress &&
            local.Summary.HasKnownStats &&
            !local.Summary.HasAnyProgress)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.AskUserConflict,
                ReasonCode = "CONFLICT_BLANK_LOCAL_OVER_CLOUD",
                FriendlyMessage = "云端已有游玩进度，但当前电脑看起来是 0 场新档，已停止自动上传以防覆盖。",
                ProgressRelation = relation,
                LocalDirty = localDirty
            };
        }

        // 云端尚未有任何存档 -> 可安全首次上传
        if (cloudLatest == null || cloudLatest.Revision <= 0)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.AutoUpload,
                ReasonCode = "SAFE_UPLOAD_FIRST_CLOUD_SAVE",
                FriendlyMessage = "云端暂无存档，将自动备份并上传本机进度。",
                ProgressRelation = relation,
                LocalDirty = true
            };
        }

        // 另一台设备期间上传了更新版本 -> 绝不静默强覆！
        if (cloudLatest.Revision > session.LastSyncedRevision)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.AskUserConflict,
                ReasonCode = "CONFLICT_CLOUD_REVISION_ADVANCED",
                FriendlyMessage = "检测到另一台设备上传了新存档，请确认是否用本机进度覆盖云端。",
                ProgressRelation = relation,
                LocalDirty = localDirty
            };
        }

        // 云端版本与本机基线一致，但本机并无任何新改动 -> 跳过无效重复上传
        if (cloudLatest.Revision == session.LastSyncedRevision && !localDirty)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.SkipNoLocalChanges,
                ReasonCode = "NO_LOCAL_CHANGES",
                FriendlyMessage = "本次游戏未产生新变动，云端存档已是最新。",
                ProgressRelation = relation,
                LocalDirty = false
            };
        }

        // 防倒退核验：本机进度反而严格落后于云端（例如切错目录或本机被回档）-> 绝不静默覆云！
        if (relation == CloudSaveProgressRelation.CloudStrictlyAhead || relation == CloudSaveProgressRelation.Diverged)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.AskUserConflict,
                ReasonCode = "CONFLICT_LOCAL_REGRESSION_OR_DIVERGED",
                FriendlyMessage = "云端存档的进度高于本机或与本机存在差异，已暂停自动上传，请确认后再覆盖。",
                ProgressRelation = relation,
                LocalDirty = localDirty
            };
        }

        // 时间戳防旧覆新：本机修改时间明显早于云端上传时间且本机进度未严格领先
        if (local.LocalModifiedAtUtc.HasValue &&
            cloudLatest.TryParseUploadedAtUtc(out DateTimeOffset cloudUtc) &&
            local.LocalModifiedAtUtc.Value + tolerance < cloudUtc &&
            relation != CloudSaveProgressRelation.LocalStrictlyAhead)
        {
            return new AutoSyncDecision<AutoSyncUploadAction>
            {
                Action = AutoSyncUploadAction.AskUserConflict,
                ReasonCode = "CONFLICT_LOCAL_TIMESTAMP_OLDER",
                FriendlyMessage = "本机存档时间早于云端最新存档，为防止旧档覆盖新档，请确认后再上传。",
                ProgressRelation = relation,
                LocalDirty = localDirty
            };
        }

        return new AutoSyncDecision<AutoSyncUploadAction>
        {
            Action = AutoSyncUploadAction.AutoUpload,
            ReasonCode = "SAFE_UPLOAD_LOCAL_AHEAD",
            FriendlyMessage = "正在自动备份并上传本机最新存档到云端。",
            ProgressRelation = relation,
            LocalDirty = localDirty
        };
    }

    private static bool SummariesEquivalent(CloudSaveSummary a, CloudSaveSummary b)
    {
        return a.RunsCompleted == b.RunsCompleted &&
               a.Victories == b.Victories &&
               string.Equals(NormalizeText(a.RankLabel), NormalizeText(b.RankLabel), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(NormalizeText(a.ActiveRunSummary), NormalizeText(b.ActiveRunSummary), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeText(string? s)
        => string.IsNullOrWhiteSpace(s) ? string.Empty : s.Trim();
}
