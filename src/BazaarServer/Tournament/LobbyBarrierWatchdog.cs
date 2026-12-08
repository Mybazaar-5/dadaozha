using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Storage;

namespace BazaarServer.Tournament;

/// <summary>
/// 锦标赛 1 秒后台屏障看门狗、掉线 AI 托管调度器与存储空间定期治理服务：
/// - 每 1 秒：驱动掉线状态机（online -> disconnected -> ai_takeover）、自动解锁超时 Hour 6 屏障并推送房间级 SSE；
/// - 每 60 秒：归档并驱逐过期/终局超 30 分钟的旧房间，释放内存与对称裁决缓存；
/// - 每 30 分钟：执行无阻塞 PRAGMA wal_checkpoint(PASSIVE)，防止多小时连续游玩导致 -wal 膨胀拖慢同步存盘；
/// - 每 6 小时：触发完整 SQLite 存储空间治理（过期令牌、旧回放二进制、超限聊天、归档大厅、旧终结局大快照、旧复盘归档与 WAL checkpoint）。
/// </summary>
public sealed class LobbyBarrierWatchdog : BackgroundService
{
    private readonly LobbyStore _lobbies;
    private readonly SessionStore _sessions;
    private readonly Persistence _db;
    private readonly ITournamentPvpCoordinator _pvpCoordinator;
    private readonly ILogger<LobbyBarrierWatchdog> _log;

    private DateTime _lastEvictUtc = DateTime.UtcNow;
    private DateTime _lastWalCheckpointUtc = DateTime.UtcNow;
    private DateTime _lastMaintenanceUtc = DateTime.UtcNow;

    public LobbyBarrierWatchdog(
        LobbyStore lobbies,
        SessionStore sessions,
        Persistence db,
        ITournamentPvpCoordinator pvpCoordinator,
        ILogger<LobbyBarrierWatchdog> log)
    {
        _lobbies = lobbies;
        _sessions = sessions;
        _db = db;
        _pvpCoordinator = pvpCoordinator;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    _lobbies.RunWatchdogTick(_sessions, _pvpCoordinator);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "锦标赛屏障看门狗巡检异常");
                }

                DateTime now = DateTime.UtcNow;
                if (now - _lastEvictUtc >= TimeSpan.FromSeconds(60))
                {
                    _lastEvictUtc = now;
                    try
                    {
                        int evicted = _lobbies.EvictExpiredAndFinishedLobbies(_pvpCoordinator as TournamentPvpCoordinator);
                        if (evicted > 0)
                            _log.LogInformation("已归档并释放 {Count} 个过期或已结束的锦标赛房间", evicted);
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "过期锦标赛房间清理异常");
                    }
                }

                if (now - _lastMaintenanceUtc >= TimeSpan.FromHours(6))
                {
                    _lastMaintenanceUtc = now;
                    _lastWalCheckpointUtc = now;
                    try
                    {
                        var report = _db.RunStorageMaintenance(now);
                        if (report.DeletedExpiredTokens
                            + report.TrimmedReplayBlobs
                            + report.DeletedOldChatMessages
                            + report.PurgedArchivedLobbies
                            + report.DeletedRunGhosts
                            + report.TrimmedEndedRunSnapshots
                            + report.DeletedOldDailyReports > 0)
                        {
                            _log.LogInformation(
                                "SQLite 存储空间治理完成：过期令牌 {Tokens}、旧回放二进制 {Blobs}、旧聊天 {Chat}、归档大厅 {Lobbies}、旧幽灵 {Ghosts}、终结局旧快照 {Snapshots}、旧复盘 {Reports}，WAL checkpoint={Ck}({CkPages}/{LogPages})",
                                report.DeletedExpiredTokens,
                                report.TrimmedReplayBlobs,
                                report.DeletedOldChatMessages,
                                report.PurgedArchivedLobbies,
                                report.DeletedRunGhosts,
                                report.TrimmedEndedRunSnapshots,
                                report.DeletedOldDailyReports,
                                report.WalCheckpointExecuted,
                                report.WalCheckpointCheckpointedPages,
                                report.WalCheckpointLogPages);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "SQLite 存储空间治理执行异常");
                    }
                }
                else if (now - _lastWalCheckpointUtc >= TimeSpan.FromMinutes(30))
                {
                    _lastWalCheckpointUtc = now;
                    try
                    {
                        var ck = _db.TryPassiveWalCheckpoint();
                        if (ck.Executed && ck.LogPages >= 512)
                        {
                            _log.LogInformation(
                                "SQLite 周期无阻塞 WAL checkpoint(PASSIVE) 完成：busy={Busy}, checkpointed={CkPages}/{LogPages} pages",
                                ck.Busy, ck.CheckpointedPages, ck.LogPages);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "SQLite 周期 WAL checkpoint(PASSIVE) 异常");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机退出
        }
    }
}
