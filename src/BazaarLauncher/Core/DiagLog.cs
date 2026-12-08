using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEngine;

namespace BazaarLauncher.Core;

/// <summary>
/// D4-P2-6：零 Unity 依赖的日志节流纯 .NET 内核（按 tag 与时间窗口限制重复异常日志刷屏，同时精确累计吞吐次数）。
/// 可由纯 .NET 8 单元测试通过反射精准加载直测。
/// </summary>
public sealed class DiagLogThrottleCore
{
    private readonly long _windowMs;
    private readonly object _sync = new();
    private readonly Dictionary<string, long> _lastEmitByTag = new(StringComparer.Ordinal);
    private long _totalSwallowedCount;

    public DiagLogThrottleCore(long throttleWindowMs = 60_000L)
    {
        _windowMs = throttleWindowMs > 0 ? throttleWindowMs : 60_000L;
    }

    public long TotalSwallowedCount => Interlocked.Read(ref _totalSwallowedCount);

    public bool ShouldEmit(string tag, long nowMs)
    {
        Interlocked.Increment(ref _totalSwallowedCount);
        string key = string.IsNullOrEmpty(tag) ? "<default>" : tag;
        lock (_sync)
        {
            if (!_lastEmitByTag.TryGetValue(key, out long lastMs) || nowMs - lastMs >= _windowMs)
            {
                if (_lastEmitByTag.Count >= 1024 && !_lastEmitByTag.ContainsKey(key))
                    _lastEmitByTag.Clear();
                _lastEmitByTag[key] = nowMs;
                return true;
            }
            return false;
        }
    }
}

/// <summary>
/// 轻量级 Unity Error / Exception / Assert 内存环形缓冲（最多保留 80 条去重聚合记录，平时零刷盘零弹窗）。
/// 普通 Log/Warning 在回调入口 1 ns 短路返回，零锁零分配。
/// </summary>
internal sealed class UnityErrorRingEntry
{
    public string Level;
    public string Fingerprint;
    public string Message;
    public string StackHead;
    public int Count;
    public DateTime FirstUtc;
    public DateTime LastUtc;
}

/// <summary>
/// D4-P2-6 + 轻量 PC 诊断环：客户端关键路径节流告警器 + 零常态开销 Unity 异常环形缓冲。
/// </summary>
internal static class DiagLog
{
    private const int MaxUnityErrorEntries = 80;
    private const int MaxSwallowedEntries = 24;

    private static readonly DiagLogThrottleCore Throttle = new(60_000L);
    private static readonly object UnityRingLock = new();
    private static readonly List<UnityErrorRingEntry> UnityErrorRing = new(MaxUnityErrorEntries);
    private static readonly Dictionary<string, UnityErrorRingEntry> UnityErrorByFp = new(StringComparer.Ordinal);
    private static long _totalUnityErrorsCaptured;
    private static int _unityCaptureInstalled;

    private static readonly object SwallowedRingLock = new();
    private static readonly List<string> RecentSwallowedRing = new(MaxSwallowedEntries);

    internal static long TotalSwallowedCount => Throttle.TotalSwallowedCount;
    internal static long TotalUnityErrorsCaptured => Interlocked.Read(ref _totalUnityErrorsCaptured);

    internal static void InstallUnityErrorCapture()
    {
        if (Interlocked.Exchange(ref _unityCaptureInstalled, 1) != 0) return;
        try
        {
            Application.logMessageReceivedThreaded += OnUnityLogMessageReceivedThreaded;
        }
        catch
        {
            Interlocked.Exchange(ref _unityCaptureInstalled, 0);
        }
    }

    internal static void UninstallUnityErrorCapture()
    {
        if (Interlocked.Exchange(ref _unityCaptureInstalled, 0) == 0) return;
        try
        {
            Application.logMessageReceivedThreaded -= OnUnityLogMessageReceivedThreaded;
        }
        catch { }
    }

    private static void OnUnityLogMessageReceivedThreaded(string condition, string stackTrace, LogType type)
    {
        // 普通 Log / Warning 直接 1 ns 短路：零锁、零字符串分配、零磁盘 I/O
        if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert)
        {
            return;
        }

        try
        {
            Interlocked.Increment(ref _totalUnityErrorsCaptured);
            string msg = TrimAndTruncate(condition, 320);
            string fp = BuildFingerprint(type, msg);
            DateTime nowUtc = DateTime.UtcNow;

            lock (UnityRingLock)
            {
                if (UnityErrorByFp.TryGetValue(fp, out UnityErrorRingEntry existing))
                {
                    existing.Count++;
                    existing.LastUtc = nowUtc;
                    return;
                }

                if (UnityErrorRing.Count >= MaxUnityErrorEntries)
                {
                    UnityErrorRingEntry oldest = UnityErrorRing[0];
                    UnityErrorRing.RemoveAt(0);
                    UnityErrorByFp.Remove(oldest.Fingerprint);
                }

                var entry = new UnityErrorRingEntry
                {
                    Level = type.ToString(),
                    Fingerprint = fp,
                    Message = msg,
                    StackHead = TrimAndTruncate(stackTrace, 420),
                    Count = 1,
                    FirstUtc = nowUtc,
                    LastUtc = nowUtc,
                };
                UnityErrorRing.Add(entry);
                UnityErrorByFp[fp] = entry;
            }
        }
        catch
        {
            // 诊断采集绝不反向抛异常干扰游戏主流程
        }
    }

    internal static UnityErrorRingEntry[] GetUnityErrorSnapshot()
    {
        lock (UnityRingLock)
        {
            var copy = new UnityErrorRingEntry[UnityErrorRing.Count];
            for (int i = 0; i < UnityErrorRing.Count; i++)
            {
                var e = UnityErrorRing[i];
                copy[i] = new UnityErrorRingEntry
                {
                    Level = e.Level,
                    Fingerprint = e.Fingerprint,
                    Message = e.Message,
                    StackHead = e.StackHead,
                    Count = e.Count,
                    FirstUtc = e.FirstUtc,
                    LastUtc = e.LastUtc,
                };
            }
            return copy;
        }
    }

    internal static string[] GetRecentSwallowedSnapshot()
    {
        lock (SwallowedRingLock)
        {
            return RecentSwallowedRing.ToArray();
        }
    }

    internal static void SwallowOnce(string tag, Exception ex)
    {
        if (ex == null) return;
        long freq = Stopwatch.Frequency;
        long nowMs = freq > 0 ? (Stopwatch.GetTimestamp() * 1000L / freq) : Environment.TickCount;
        if (Throttle.ShouldEmit(tag, nowMs))
        {
            string line = $"[Diag:{tag}] {ex.GetType().Name}: {ex.Message}";
            BazaarLauncherPlugin.Log?.LogWarning(line);
            lock (SwallowedRingLock)
            {
                if (RecentSwallowedRing.Count >= MaxSwallowedEntries)
                {
                    RecentSwallowedRing.RemoveAt(0);
                }
                RecentSwallowedRing.Add($"{DateTime.UtcNow:HH:mm:ss} {TrimAndTruncate(line, 240)}");
            }
        }
    }

    private static string BuildFingerprint(LogType type, string msg)
    {
        if (string.IsNullOrEmpty(msg)) return type.ToString();
        int nl = msg.IndexOfAny(new[] { '\r', '\n' });
        string firstLine = nl >= 0 ? msg.Substring(0, nl) : msg;
        if (firstLine.Length > 140) firstLine = firstLine.Substring(0, 140);
        return ((int)type).ToString() + ":" + firstLine;
    }

    private static string TrimAndTruncate(string raw, int maxLen)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        string s = raw.Trim();
        return s.Length <= maxLen ? s : s.Substring(0, maxLen) + "...";
    }
}
