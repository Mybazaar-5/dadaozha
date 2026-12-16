using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using BazaarHub.Models;

namespace BazaarHub.Services;

/// <summary>
/// Windows Job Object 托管句柄（D7-P1-03）：
/// 绑定 JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE，确保即便 BazaarHub 异常崩溃或被强杀，
/// 托管的本地 BazaarServer.exe 子进程树也会由操作系统内核自动清理，彻底杜绝孤儿残留。
/// </summary>
internal sealed class ManagedJobObject : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private IntPtr _handle;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInfoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public bool IsValid => !_disposed && _handle != IntPtr.Zero;

    public ManagedJobObject()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        IntPtr hJob = CreateJobObjectW(IntPtr.Zero, null);
        if (hJob == IntPtr.Zero)
        {
            return;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };

        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
            if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ptr, (uint)size))
            {
                CloseHandle(hJob);
                return;
            }
            _handle = hJob;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public bool TryAssignProcess(Process proc)
    {
        if (!IsValid || proc == null)
        {
            return false;
        }

        try
        {
            return AssignProcessToJobObject(_handle, proc.Handle);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }
}

/// <summary>
/// 本地单机服务端进程托管器（D7-P1-03 强化版）：
///   1. 强制回环监听 BAZAAR_BIND=127.0.0.1，防止单机服暴露局域网/公网；
///   2. 启动前执行 TCP 端口预检 + /healthz 专属 JSON 指纹校验，精准区分自有 BazaarServer 与外部占端口进程；
///   3. 通过 Windows Job Object (KILL_ON_JOB_CLOSE) 防 Hub 崩溃遗留孤儿进程；
///   4. 停服时拉起独立短命子进程 BazaarHub.exe --send-ctrl-c &lt;pid&gt; 安全发送 CTRL_C_EVENT 触发
///      Kestrel ApplicationStopping 刷盘落库，零切断自身/测试宿主控制台，超时才降级强杀。
/// </summary>
public sealed class StandaloneServerHost : IDisposable
{
    public const int DefaultStandalonePort = 8080;

    /// <summary>
    /// 当首选 8080 端口被第三方程序占用时的自动避让候选池（若全满则退回由操作系统分配随机空闲端口）。
    /// </summary>
    public static readonly int[] FallbackCandidatePorts =
    {
        18080, 28080,
        18081, 18082, 18083, 18084, 18085, 18086, 18087, 18088, 18089,
        18090, 18091, 18092, 18093, 18094, 18095, 18096, 18097, 18098, 18099
    };

    private static readonly string[] BazaarHealthzFingerprintKeys =
    {
        "loadedCards",
        "totalTemplates",
        "ghostBoards",
        "activeSessions",
        "modSetHash",
        "enabledMods"
    };

    private static readonly string[] BazaarPingFingerprintKeys =
    {
        "serverVersion",
        "service",
        "activeRuns",
        "activeLobbies",
        "onlinePlayers",
        "protocolVersion",
        "uptimeSec",
        "serverTs"
    };

    private static int s_currentActiveStandalonePort = DefaultStandalonePort;

    private readonly object _gate = new();
    private Process? _serverProcess;
    private ManagedJobObject? _jobObject;
    private bool _startedByUs;
    private Process? _monitoredGameProcess;
    private bool _disposed;
    private int _activePort = DefaultStandalonePort;
    private bool _isPortFallbackActive;

    /// <summary>进程级当前生效的单机托管端口（供 InferServerMode / IsLocalStandaloneEndpoint 精准识别避让端口）。</summary>
    public static int CurrentActiveStandalonePort => Volatile.Read(ref s_currentActiveStandalonePort);

    /// <summary>当前托管实例生效的监听端口（默认 8080，冲突避让后为实际选中的空闲端口）。</summary>
    public int ActivePort => Volatile.Read(ref _activePort);

    /// <summary>当前托管实例生效的本地单机基址（如 http://127.0.0.1:8080 或避让后的 http://127.0.0.1:18080）。</summary>
    public string ActiveBaseUrl => $"http://127.0.0.1:{ActivePort}";

    /// <summary>当前是否正处于 8080 冲突自动避让状态。</summary>
    public bool IsPortFallbackActive => Volatile.Read(ref _isPortFallbackActive);

    public bool IsManagedServerRunning
    {
        get
        {
            lock (_gate)
            {
                return _startedByUs && _serverProcess != null && !_serverProcess.HasExited;
            }
        }
    }

    public string? ActiveServerExePath { get; private set; }
    public string? ActiveStateDirectory { get; private set; }

    /// <summary>
    /// 端口预检与冲突自动避让结果。
    /// </summary>
    public sealed record LocalPortResolution(
        bool Success,
        int SelectedPort,
        bool ReusedExistingBazaar,
        bool FellBackFromPreferred,
        string Message);

    /// <summary>
    /// 判断端口是否属于默认单机端口（8080）或自动避让候选池（18080 / 28080 / 18081..18099）。
    /// 注意：不包含 9090 等玩家常见自定义端口，避免误抢占用户自定义本机服务。
    /// </summary>
    public static bool IsStandaloneCandidatePort(int port)
    {
        if (port == DefaultStandalonePort || port == 18080 || port == 28080)
        {
            return true;
        }
        return port >= 18081 && port <= 18099;
    }

    private void SetActivePort(int port, bool fellBack)
    {
        Volatile.Write(ref _activePort, port);
        Volatile.Write(ref _isPortFallbackActive, fellBack && port != DefaultStandalonePort);
        Volatile.Write(ref s_currentActiveStandalonePort, port);
    }

    /// <summary>
    /// 当托管的游戏进程退出且单机服务端完成清理后触发。
    /// </summary>
    public event Action<string>? LifecycleMessage;

    /// <summary>
    /// 校验 /healthz 返回体是否确为 BazaarServer 专属健康响应（D7-P1-03）：
    /// 要求 JSON 根节点 ok == true 且至少包含 2 个 BazaarServer 专属运行态指纹字段，防止误复用占端口的第三方服务。
    /// </summary>
    public static bool IsBazaarHealthzPayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool ok = false;
            int fingerprintHits = 0;
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, "ok", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.True)
                {
                    ok = true;
                }
                else
                {
                    foreach (string key in BazaarHealthzFingerprintKeys)
                    {
                        if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                        {
                            fingerprintHits++;
                            break;
                        }
                    }
                }
            }

            return ok && fingerprintHits >= 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 自检辅助：验证当前系统 Windows Job Object 可正常创建并安全释放（供 SelfTestRunner Case 11 使用）。
    /// </summary>
    public static bool VerifyJobObjectLifecycle()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        using var job = new ManagedJobObject();
        return job.IsValid;
    }

    /// <summary>
    /// 探测本机回环指定端口是否已被 TCP 监听占用。
    /// </summary>
    public static async Task<bool> IsLocalTcpPortListeningAsync(int port, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));
            await client.ConnectAsync("127.0.0.1", port, timeoutCts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static readonly HttpClient HealthzHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(2)
    };

    /// <summary>
    /// 校验 /api/ping 返回体是否确为大巴扎 BazaarServer 响应：
    /// 要求 JSON 根节点 ok == true 且至少命中 2 个大巴扎 /api/ping 专属字段（如 serverVersion / service / activeRuns / uptimeSec 等），
    /// 严防 Nginx / Clash / 通用 Web 服务的 200 OK 被误认。
    /// </summary>
    public static bool IsBazaarPingPayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool okTrue = false;
            bool okFalse = false;
            int fingerprintHits = 0;
            bool strongIdentityHit = false;

            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.True) okTrue = true;
                    else if (prop.Value.ValueKind == JsonValueKind.False) okFalse = true;
                    continue;
                }

                foreach (string key in BazaarPingFingerprintKeys)
                {
                    if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                    {
                        fingerprintHits++;
                        if ((string.Equals(key, "serverVersion", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(key, "service", StringComparison.OrdinalIgnoreCase)) &&
                            prop.Value.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        {
                            strongIdentityHit = true;
                        }
                        break;
                    }
                }
            }

            return okTrue && !okFalse && (fingerprintHits >= 2 || strongIdentityHit);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 通过实际短绑定 TcpListener(IPAddress.Loopback, port) 校验本机回环端口是否真正空闲可用。
    /// </summary>
    public static bool CanBindLoopbackPort(int port)
    {
        if (port <= 0 || port > 65535) return false;
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.ExclusiveAddressUse = true;
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 向操作系统申请一个当前空闲的本机回环临时端口（兜底方案：当候选池全部被占用时启用）。
    /// </summary>
    public static int PickOsFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int freePort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return freePort;
    }

    /// <summary>
    /// 请求 http://127.0.0.1:{port}/api/ping 与 /healthz，精准验证该端口是否运行着健康的 BazaarServer。
    /// 对本机回环采用短超时；若 /api/ping 超时或连接失败（典型非 HTTP 代理/隧道/数据库占端口），直接短路不重复等待 /healthz。
    /// </summary>
    public static async Task<bool> VerifyLocalBazaarServerAsync(
        int port,
        CancellationToken cancellationToken = default,
        int probeTimeoutMs = 500)
    {
        try
        {
            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            pingCts.CancelAfter(TimeSpan.FromMilliseconds(probeTimeoutMs));
            using var pingResp = await HealthzHttpClient.GetAsync($"http://127.0.0.1:{port}/api/ping", pingCts.Token);
            if (pingResp.IsSuccessStatusCode)
            {
                string pingBody = await pingResp.Content.ReadAsStringAsync(pingCts.Token);
                if (IsBazaarPingPayload(pingBody))
                {
                    return true;
                }
            }
            // 对端确为 HTTP 服务但 /api/ping 返回 404/非预期内容（兼容旧版 BazaarServer），再回退校验 /healthz
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 本机回环超时：说明该端口大概率是无 HTTP 响应的非 Bazaar 进程（如代理/隧道/数据库），直接短路
            return false;
        }
        catch (HttpRequestException)
        {
            // 非法 HTTP 报文或连接直接断开，不重复请求 /healthz
            return false;
        }
        catch
        {
            return false;
        }

        using var healthzCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        healthzCts.CancelAfter(TimeSpan.FromMilliseconds(probeTimeoutMs));
        return await VerifyLocalBazaarHealthzAsync(port, healthzCts.Token);
    }

    /// <summary>
    /// 探测首选端口（默认 8080）并在遇到第三方占用时自动从候选池 [18080, 28080, 18081..18099] 及 OS 随机空闲端口选出可用端口。
    /// </summary>
    public static async Task<LocalPortResolution> ResolveAvailablePortAsync(
        int preferredPort = DefaultStandalonePort,
        IReadOnlyList<int>? fallbackCandidates = null,
        bool allowAutoFallback = true,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        // 1. 优先探测首选端口是否已有健康的 BazaarServer（复用零额外开销）
        bool preferredListening = await IsLocalTcpPortListeningAsync(preferredPort, cancellationToken);
        if (preferredListening)
        {
            if (await VerifyLocalBazaarServerAsync(preferredPort, cancellationToken))
            {
                return new LocalPortResolution(
                    Success: true,
                    SelectedPort: preferredPort,
                    ReusedExistingBazaar: true,
                    FellBackFromPreferred: false,
                    Message: $"检测到本机单机服务端（BazaarServer）已在 http://127.0.0.1:{preferredPort} 健康运行，直接复用。");
            }
        }
        else if (CanBindLoopbackPort(preferredPort))
        {
            return new LocalPortResolution(
                Success: true,
                SelectedPort: preferredPort,
                ReusedExistingBazaar: false,
                FellBackFromPreferred: false,
                Message: $"本地端口 127.0.0.1:{preferredPort} 空闲可用。");
        }

        // 2. 首选端口已被第三方非 BazaarServer 程序占用
        if (!allowAutoFallback)
        {
            string conflictMsg = $"本地端口 127.0.0.1:{preferredPort} 已被其他非 BazaarServer 程序占用（/api/ping 与 /healthz 校验未通过），请先关闭占用该端口的程序后重试。";
            return new LocalPortResolution(
                Success: false,
                SelectedPort: preferredPort,
                ReusedExistingBazaar: false,
                FellBackFromPreferred: false,
                Message: conflictMsg);
        }

        log?.Invoke($"[单机服] 检测到本地端口 127.0.0.1:{preferredPort} 已被其他程序占用，正在自动避让至空闲端口...");

        IReadOnlyList<int> pool = fallbackCandidates ?? FallbackCandidatePorts;
        foreach (int candidate in pool)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate == preferredPort || candidate <= 0 || candidate > 65535) continue;

            if (await IsLocalTcpPortListeningAsync(candidate, cancellationToken))
            {
                if (await VerifyLocalBazaarServerAsync(candidate, cancellationToken))
                {
                    string reuseFallbackMsg = $"已自动避让 {preferredPort} 占用 → 复用已在 http://127.0.0.1:{candidate} 健康运行的本地 BazaarServer。";
                    return new LocalPortResolution(
                        Success: true,
                        SelectedPort: candidate,
                        ReusedExistingBazaar: true,
                        FellBackFromPreferred: true,
                        Message: reuseFallbackMsg);
                }
                continue;
            }

            if (CanBindLoopbackPort(candidate))
            {
                return new LocalPortResolution(
                    Success: true,
                    SelectedPort: candidate,
                    ReusedExistingBazaar: false,
                    FellBackFromPreferred: true,
                    Message: $"已自动避让 {preferredPort} 占用 → 127.0.0.1:{candidate}");
            }
        }

        // 3. 候选池全满：兜底向操作系统申请随机空闲回环端口
        int osPort = PickOsFreeLoopbackPort();
        return new LocalPortResolution(
            Success: true,
            SelectedPort: osPort,
            ReusedExistingBazaar: false,
            FellBackFromPreferred: true,
            Message: $"已自动避让 {preferredPort} 占用（候选池已满，使用系统空闲端口）→ 127.0.0.1:{osPort}");
    }

    /// <summary>
    /// 请求 http://127.0.0.1:{port}/healthz 并校验其 JSON 指纹是否确为 BazaarServer。
    /// </summary>
    public static async Task<bool> VerifyLocalBazaarHealthzAsync(int port, CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await HealthzHttpClient.GetAsync($"http://127.0.0.1:{port}/healthz", cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            return IsBazaarHealthzPayload(body);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 定位本地 BazaarServer.exe（兼容发布包同级 server\、仓库 dist\server\ 与编译输出目录）。
    /// </summary>
    public static string? LocateServerExecutable(string? extraBaseDir = null)
    {
        var roots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddAncestors(string? start)
        {
            if (string.IsNullOrWhiteSpace(start)) return;
            string cur = Path.GetFullPath(start);
            for (int depth = 0; depth < 7; depth++)
            {
                if (seenRoots.Add(cur))
                {
                    roots.Add(cur);
                }

                string? parent = Directory.GetParent(cur)?.FullName;
                if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                cur = parent;
            }
        }

        AddAncestors(AppContext.BaseDirectory);
        AddAncestors(Environment.CurrentDirectory);
        AddAncestors(extraBaseDir);

        string[] relativeCandidates =
        {
            @"server\BazaarServer.exe",
            @"dist\server\BazaarServer.exe",
            @"BazaarServer.exe",
            @"src\BazaarServer\bin\Release\net8.0\BazaarServer.exe",
            @"src\BazaarServer\bin\Debug\net8.0\BazaarServer.exe"
        };

        foreach (string root in roots)
        {
            foreach (string rel in relativeCandidates)
            {
                string full = Path.Combine(root, rel);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 根据服务端位置定位权威数据目录（含 GameData.db）。
    /// </summary>
    public static string? LocateDataDirectory(string serverExePath)
    {
        string serverDir = Path.GetDirectoryName(serverExePath) ?? AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(serverDir, "data"),
            Path.GetFullPath(Path.Combine(serverDir, "..", "data")),
            Path.GetFullPath(Path.Combine(serverDir, "..", "..", "data")),
            Path.GetFullPath(Path.Combine(serverDir, "..", "..", "dist", "data"))
        };

        string cur = serverDir;
        for (int i = 0; i < 6; i++)
        {
            candidates.Add(Path.Combine(cur, "dist", "data"));
            string? parent = Directory.GetParent(cur)?.FullName;
            if (string.IsNullOrWhiteSpace(parent)) break;
            cur = parent;
        }

        foreach (string dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(dir) &&
                (File.Exists(Path.Combine(dir, "GameData.db"))
                 || File.Exists(Path.Combine(dir, OssOnlineUpdateService.GhostPoolJsonlFileName))
                 || File.Exists(Path.Combine(dir, OssOnlineUpdateService.GhostPoolGzipFileName))))
            {
                return dir;
            }
        }

        return null;
    }

    /// <summary>
    /// 单机服启动前自检对手镜像库：若 data\ghost_pool_balanced.jsonl 缺失、为空或旧于
    /// data\ghost_pool_balanced.jsonl.gz 或包根目录 ghost_pool_balanced.jsonl.gz，自动原子流式解压（保留原 .gz 供在线增量校验）。
    /// </summary>
    public static string? EnsureGhostPoolJsonlReady(string dataDir, string? serverDir = null, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
            return null;

        string targetJsonl = Path.Combine(dataDir, OssOnlineUpdateService.GhostPoolJsonlFileName);
        var gzCandidates = new List<string>(4)
        {
            Path.Combine(dataDir, OssOnlineUpdateService.GhostPoolGzipFileName),
        };

        try
        {
            string normData = Path.GetFullPath(dataDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? dataParent = Directory.GetParent(normData)?.FullName;
            if (!string.IsNullOrWhiteSpace(dataParent))
                gzCandidates.Add(Path.Combine(dataParent, OssOnlineUpdateService.GhostPoolGzipFileName));
        }
        catch
        {
            // 忽略异常路径
        }

        if (!string.IsNullOrWhiteSpace(serverDir))
        {
            try
            {
                string normServer = Path.GetFullPath(serverDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                gzCandidates.Add(Path.Combine(normServer, OssOnlineUpdateService.GhostPoolGzipFileName));
                string? serverParent = Directory.GetParent(normServer)?.FullName;
                if (!string.IsNullOrWhiteSpace(serverParent))
                    gzCandidates.Add(Path.Combine(serverParent, OssOnlineUpdateService.GhostPoolGzipFileName));
            }
            catch
            {
                // 忽略异常路径
            }
        }

        string? bestGz = null;
        DateTime bestWriteUtc = DateTime.MinValue;
        foreach (string cand in gzCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(cand)) continue;
                var info = new FileInfo(cand);
                if (info.Length <= 0) continue;
                if (bestGz == null || info.LastWriteTimeUtc > bestWriteUtc)
                {
                    bestGz = cand;
                    bestWriteUtc = info.LastWriteTimeUtc;
                }
            }
            catch
            {
                // 忽略异常路径
            }
        }

        if (bestGz != null)
        {
            OssOnlineUpdateService.TryDecompressGzipFileAtomic(bestGz, targetJsonl, log, force: false);
        }

        try
        {
            return File.Exists(targetJsonl) && new FileInfo(targetJsonl).Length > 0 ? targetJsonl : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 开源发布包因版权合规剥离的 4 个原版商业共享程序集（启动本地单机服前自动从玩家本机 Steam PTR 客户端提取）。
    /// </summary>
    public static readonly string[] RequiredVanillaServerDlls =
    {
        "BazaarGameShared.dll",
        "BazaarBattleService.dll",
        "BazaarGameClient.dll",
        "BazaarUnityTools.dll"
    };

    /// <summary>
    /// 发布包内置健康 zh-CN.bytes 最小体积阈值（完整官库约 800KB+；低于 256KB 视为残缺/占位文件，可由本机缓存补齐）。
    /// </summary>
    public const long HealthyBundledZhCnMinBytes = 256 * 1024;

    /// <summary>
    /// 本机新版 Steam 官方中文词库旁路增量文件名：
    /// 当发布包已内置健康体积 zh-CN.bytes 时不覆写底库，而是将本机更高版本的合法 SQLite zh-CN.bytes 落盘至此文件，
    /// 供 BazaarServer 启动与对外分发 /translations/zh-CN.bytes 时按 INSERT OR IGNORE 非破坏性吸收新增官译。
    /// </summary>
    public const string LocalOfficialZhSupplementFileName = "zh-CN.local_official.bytes";

    private static readonly byte[] Sqlite3FileHeader = "SQLite format 3\0"u8.ToArray();

    private static bool HasValidSqliteHeader(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < Sqlite3FileHeader.Length) return false;
            Span<byte> buf = stackalloc byte[16];
            int read = fs.Read(buf);
            return read == Sqlite3FileHeader.Length && buf.SequenceEqual(Sqlite3FileHeader);
        }
        catch
        {
            return false;
        }
    }

    private static string? SelectNewerLocalZhSupplementSource(string localLowRoot, string? streamingDir, string bundledZhPath, long bundledZhLen)
    {
        var candidates = new List<string>(3)
        {
            Path.Combine(localLowRoot, "prod", "cache", "translations", "zh-CN.bytes"),
            Path.Combine(localLowRoot, "ptr", "cache", "translations", "zh-CN.bytes"),
        };
        if (!string.IsNullOrWhiteSpace(streamingDir))
        {
            string streamingZh = Path.Combine(streamingDir, "translations", "zh-CN.bytes");
            if (File.Exists(streamingZh))
            {
                candidates.Insert(1, streamingZh);
            }
        }

        string? bestPath = null;
        long bestLen = bundledZhLen;
        DateTime bestUtc = File.Exists(bundledZhPath) ? File.GetLastWriteTimeUtc(bundledZhPath) : DateTime.MinValue;

        foreach (string cand in candidates)
        {
            if (!TryGetFileLength(cand, out long candLen) || candLen < HealthyBundledZhCnMinBytes)
            {
                continue;
            }
            if (!HasValidSqliteHeader(cand))
            {
                continue;
            }
            DateTime candUtc;
            try { candUtc = File.GetLastWriteTimeUtc(cand); }
            catch { candUtc = DateTime.MinValue; }

            // 仅当本机官方词库体积更大或更新时间更晚时才作为增量补齐源，避免与内置同源或旧版重复拷贝
            bool isDistinctAndNewer = candLen > bestLen
                || (candLen == bundledZhLen && candUtc > bestUtc.AddSeconds(2) && !FilesHaveIdenticalLengthAndTimestamp(cand, bundledZhPath));
            if (isDistinctAndNewer)
            {
                bestPath = cand;
                bestLen = candLen;
                bestUtc = candUtc;
            }
        }

        return bestPath;
    }

    private static bool FilesHaveIdenticalLengthAndTimestamp(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a);
            var fb = new FileInfo(b);
            return fa.Exists && fb.Exists
                && fa.Length == fb.Length
                && Math.Abs((fa.LastWriteTimeUtc - fb.LastWriteTimeUtc).TotalSeconds) <= 2.0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 本机原版运行资产自动补齐结果。
    /// </summary>
    public sealed record VanillaAssetProvisionResult(
        bool Ready,
        int CopiedDllCount,
        bool ExtractedGameDataDb,
        bool CopiedGameDataZip,
        int CopiedTranslationCount,
        string Message,
        bool HasZhCnTranslation = true,
        bool UsingNonPtrGameDataFallback = false,
        string? DiagnosticWarning = null);

    /// <summary>
    /// 在拉起本地单机服务端前，自动检测 server\ 与 data\ 是否缺少原版受版权运行资产；
    /// 若缺失，则自动从玩家本机已安装的 Steam 测试服（PTR）客户端目录与 LocalLow 缓存安全复制/解压补齐：
    ///   1. 4 个共享 DLL（BazaarGameShared.dll / BazaarBattleService.dll / BazaarGameClient.dll / BazaarUnityTools.dll）→ server\（及同级 server-linux\）；
    ///   2. GameData.db 与 GameData.db.zip → data\（优先读取 ptr\cache → prod\cache → StreamingAssets，遇 GameData.db.zip 自动解压）；
    ///   3. translations\*.bytes 多语包 → data\translations\。
    /// </summary>
    public static VanillaAssetProvisionResult EnsureVanillaRuntimeAssets(
        string serverDir,
        string dataDir,
        string? gameDir,
        string? localLowBazaarRoot = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(serverDir))
        {
            return new VanillaAssetProvisionResult(false, 0, false, false, 0, "无效的本地服务端目录。");
        }

        string fullServerDir = Path.GetFullPath(serverDir);
        string fullDataDir = string.IsNullOrWhiteSpace(dataDir)
            ? Path.GetFullPath(Path.Combine(fullServerDir, "..", "data"))
            : Path.GetFullPath(dataDir);
        Directory.CreateDirectory(fullDataDir);

        string? resolvedGameDir = ResolveValidGameDirForAssets(gameDir);
        string? managedDir = string.IsNullOrWhiteSpace(resolvedGameDir)
            ? null
            : Path.Combine(resolvedGameDir, "TheBazaar_Data", "Managed");
        string? streamingDir = string.IsNullOrWhiteSpace(resolvedGameDir)
            ? null
            : Path.Combine(resolvedGameDir, "TheBazaar_Data", "StreamingAssets");

        string localLowRoot = !string.IsNullOrWhiteSpace(localLowBazaarRoot)
            ? Path.GetFullPath(localLowBazaarRoot)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "Tempo Storm", "The Bazaar");

        // 1. 补齐与增量更新 4 个原版共享 DLL 到 server\（并顺便同步同级 server-linux\）
        int copiedDlls = 0;
        var missingDlls = RequiredVanillaServerDlls
            .Where(dll => !IsNonEmptyFile(Path.Combine(fullServerDir, dll)))
            .ToList();

        if (missingDlls.Count > 0 && (string.IsNullOrWhiteSpace(managedDir) || !Directory.Exists(managedDir)))
        {
            string err =
                $"本地单机服务端缺少原版游戏共享库（{string.Join(" / ", missingDlls)}），" +
                "且未能自动定位《The Bazaar》Steam 游戏目录（需包含 TheBazaar_Data\\Managed）。\n" +
                "请先在启动器下方选择正确的 Steam 官方测试服（PTR）安装目录后重试。";
            log?.Invoke($"[错误] {err}");
            return new VanillaAssetProvisionResult(false, 0, false, false, 0, err);
        }

        if (!string.IsNullOrWhiteSpace(managedDir) && Directory.Exists(managedDir))
        {
            foreach (string dll in RequiredVanillaServerDlls)
            {
                string src = Path.Combine(managedDir, dll);
                string dst = Path.Combine(fullServerDir, dll);
                bool dstExists = IsNonEmptyFile(dst);

                if (!IsNonEmptyFile(src))
                {
                    if (!dstExists)
                    {
                        string err =
                            $"游戏目录中缺少原版共享库 {dll}（已检查：{managedDir}）。\n" +
                            "请先在 Steam 库中确认《The Bazaar》已切换至官方测试服（PTR）并完成游戏文件完整性验证。";
                        log?.Invoke($"[错误] {err}");
                        return new VanillaAssetProvisionResult(false, copiedDlls, false, false, 0, err);
                    }
                    continue;
                }

                if (NeedsFileSync(src, dst))
                {
                    CopyFileAtomically(src, dst);
                    copiedDlls++;
                }
            }

            if (copiedDlls > 0)
            {
                log?.Invoke($"[自动提取] 已从本机游戏目录同步 {copiedDlls} 个原版服务端共享库至 {fullServerDir}。");
            }
        }

        // 若同级存在 server-linux\ 目录，也顺便同步缺失或已更新的 4 个共享 DLL，方便用户后续部署 Linux 服
        try
        {
            string? pkgRoot = Directory.GetParent(fullServerDir)?.FullName;
            if (!string.IsNullOrWhiteSpace(pkgRoot) && !string.IsNullOrWhiteSpace(managedDir) && Directory.Exists(managedDir))
            {
                string linuxDir = Path.Combine(pkgRoot, "server-linux");
                if (Directory.Exists(linuxDir) && !string.Equals(linuxDir, fullServerDir, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string dll in RequiredVanillaServerDlls)
                    {
                        string dst = Path.Combine(linuxDir, dll);
                        string src = Path.Combine(managedDir, dll);
                        if (NeedsFileSync(src, dst))
                        {
                            CopyFileAtomically(src, dst);
                        }
                    }
                }
            }
        }
        catch
        {
            // 顺带同步 server-linux 失败不影响 Windows 单机服启动
        }

        // 2. 补齐与增量更新 data\GameData.db 与 data\GameData.db.zip
        string targetDbPath = Path.Combine(fullDataDir, "GameData.db");
        string targetZipPath = Path.Combine(fullDataDir, "GameData.db.zip");
        bool extractedDb = false;
        bool copiedZip = false;

        string ptrCacheDbPath = Path.Combine(localLowRoot, "ptr", "cache", "GameData.db");
        string prodCacheDbPath = Path.Combine(localLowRoot, "prod", "cache", "GameData.db");
        string ptrCacheZipPath = Path.Combine(localLowRoot, "ptr", "cache", "GameData.db.zip");
        string prodCacheZipPath = Path.Combine(localLowRoot, "prod", "cache", "GameData.db.zip");

        var dbCandidates = new List<string>
        {
            ptrCacheDbPath,
            prodCacheDbPath
        };
        var zipCandidates = new List<string>
        {
            ptrCacheZipPath,
            prodCacheZipPath
        };
        if (!string.IsNullOrWhiteSpace(streamingDir))
        {
            dbCandidates.Add(Path.Combine(streamingDir, "GameData.db"));
            zipCandidates.Add(Path.Combine(streamingDir, "GameData.db.zip"));
        }

        string? foundDb = dbCandidates.FirstOrDefault(IsNonEmptyFile);
        string? foundZip = zipCandidates.FirstOrDefault(IsNonEmptyFile);
        bool usingNonPtrGameDataFallback = false;
        string? selectedGameDataSource = null;

        const long HealthyBundledGameDataMinBytes = 30L * 1024L * 1024L;
        bool hasHealthyBundledDb = TryGetFileLength(targetDbPath, out long existingBundledDbLen)
            && existingBundledDbLen >= HealthyBundledGameDataMinBytes;
        bool preservedBundledDbOverOlderCache = false;

        if (!string.IsNullOrWhiteSpace(foundDb))
        {
            selectedGameDataSource = foundDb;
            usingNonPtrGameDataFallback = !string.Equals(foundDb, ptrCacheDbPath, StringComparison.OrdinalIgnoreCase);
            if (hasHealthyBundledDb
                && TryGetFileLength(foundDb, out long candidateDbLen)
                && candidateDbLen < existingBundledDbLen)
            {
                // B047：发布包已内置更新版 GameData.db（如 1.0.13269 ~45.17MB），严禁被玩家本机 LocalLow 旧版 Steam 缓存（如 1.0.13122-ptr）反向降级覆写
                preservedBundledDbOverOlderCache = true;
                selectedGameDataSource = targetDbPath;
                usingNonPtrGameDataFallback = false;
                log?.Invoke($"[内置数据] 检测到内置 GameData.db（{existingBundledDbLen:N0} 字节）新于本机缓存 {foundDb}（{candidateDbLen:N0} 字节），已优先保全内置版本并准备同步至客户端缓存包。");
            }
            else if (NeedsFileSync(foundDb, targetDbPath))
            {
                CopyFileAtomically(foundDb, targetDbPath);
                extractedDb = true;
                log?.Invoke($"[自动提取] 已从本机缓存同步 GameData.db（来源：{foundDb}）。");
            }
        }
        else if (!string.IsNullOrWhiteSpace(foundZip))
        {
            selectedGameDataSource = foundZip;
            usingNonPtrGameDataFallback = !string.Equals(foundZip, ptrCacheZipPath, StringComparison.OrdinalIgnoreCase);
            long zipEntryDbLen = TryGetZipEntryLength(foundZip, "GameData.db");
            if (hasHealthyBundledDb && zipEntryDbLen > 0 && zipEntryDbLen < existingBundledDbLen)
            {
                preservedBundledDbOverOlderCache = true;
                selectedGameDataSource = targetDbPath;
                usingNonPtrGameDataFallback = false;
                log?.Invoke($"[内置数据] 检测到内置 GameData.db（{existingBundledDbLen:N0} 字节）新于本机压缩缓存 {foundZip}（{zipEntryDbLen:N0} 字节），已优先保全内置版本。");
            }
            else if (NeedsZipEntryExtract(foundZip, "GameData.db", targetDbPath))
            {
                if (!TryExtractGameDataDbFromZip(foundZip, targetDbPath))
                {
                    string err = $"无法从 {foundZip} 中解压 GameData.db，请检查游戏文件完整性后重试。";
                    log?.Invoke($"[错误] {err}");
                    return new VanillaAssetProvisionResult(false, copiedDlls, false, false, 0, err);
                }
                extractedDb = true;
                log?.Invoke($"[自动提取] 已从 {foundZip} 自动解压同步 GameData.db。");
            }
        }
        else if (!IsNonEmptyFile(targetDbPath))
        {
            string err =
                "本地单机服务端缺少原版数据库 GameData.db，且未在本机游戏目录（StreamingAssets\\GameData.db.zip）或 LocalLow 缓存中找到。\n" +
                "请先在启动器下方选择正确的《The Bazaar》Steam PTR 游戏目录，或先通过 Steam 启动一次官方客户端后重试。";
            log?.Invoke($"[错误] {err}");
            return new VanillaAssetProvisionResult(false, copiedDlls, false, false, 0, err);
        }

        // B047：确保服务端对外分发的 data\GameData.db.zip 始终与权威 targetDbPath 字节长度严格一致，
        // 严禁把旧版 ptr\cache\GameData.db.zip 拷入 data\ 导致客户端 DataDownloader 启动时又把旧库下回本机！
        bool targetDbReady = TryGetFileLength(targetDbPath, out long finalTargetDbLen) && finalTargetDbLen > 0;
        if (!preservedBundledDbOverOlderCache
            && !string.IsNullOrWhiteSpace(foundZip)
            && targetDbReady
            && TryGetZipEntryLength(foundZip, "GameData.db") == finalTargetDbLen)
        {
            if (NeedsFileSync(foundZip, targetZipPath))
            {
                CopyFileAtomically(foundZip, targetZipPath);
                copiedZip = true;
            }
        }
        else if (targetDbReady && (!IsNonEmptyFile(targetZipPath) || extractedDb || TryGetZipEntryLength(targetZipPath, "GameData.db") != finalTargetDbLen))
        {
            try
            {
                CreateGameDataZipAtomically(targetDbPath, targetZipPath);
                copiedZip = true;
            }
            catch
            {
                // GameData.db.zip 为客户端可选缓存包，生成失败不阻塞单机服启动
            }
        }

        // 3. 补齐与增量更新 data\translations\*.bytes
        //    按纯度优先级收集源：优先纯净 prod\cache\translations -> StreamingAssets 原版内置 -> 最后回退 ptr\cache\translations
        //    防止自建服动态叠加过 overlay 的 ptr\cache\zh-CN.bytes 反向污染基础官库
        int copiedTranslations = 0;
        string targetTransDir = Path.Combine(fullDataDir, "translations");
        Directory.CreateDirectory(targetTransDir);

        var transSearchDirs = new List<(string Dir, SearchOption Option)>
        {
            (Path.Combine(localLowRoot, "prod", "cache", "translations"), SearchOption.TopDirectoryOnly)
        };
        if (!string.IsNullOrWhiteSpace(streamingDir))
        {
            transSearchDirs.Add((streamingDir, SearchOption.AllDirectories));
        }
        transSearchDirs.Add((Path.Combine(localLowRoot, "ptr", "cache", "translations"), SearchOption.TopDirectoryOnly));

        var resolvedTransSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string srcDir, SearchOption opt) in transSearchDirs)
        {
            if (!Directory.Exists(srcDir)) continue;
            try
            {
                foreach (string srcBytes in Directory.EnumerateFiles(srcDir, "*.bytes", opt))
                {
                    string leaf = Path.GetFileName(srcBytes);
                    if (string.IsNullOrWhiteSpace(leaf) || !IsNonEmptyFile(srcBytes)) continue;
                    // 高优先级纯净源一旦命中即锁定，低优先级缓存绝不覆写
                    if (!resolvedTransSources.ContainsKey(leaf))
                    {
                        resolvedTransSources[leaf] = srcBytes;
                    }
                }
            }
            catch
            {
                // 跳过无权限或损坏的扫描子目录
            }
        }

        foreach ((string leaf, string srcBytes) in resolvedTransSources)
        {
            string dstBytes = Path.Combine(targetTransDir, leaf);

            // 若发布包已内置健康体积的官方简体中文词库 zh-CN.bytes（>= 256KB），优先原样保全底库，
            // 同时若本机 Steam LocalLow 存在更新/更大的合法 SQLite 官方 zh-CN.bytes（如玩家已更新新版 PTR/正式服 GameData.db），
            // 同步旁路落盘为 zh-CN.local_official.bytes 供服务端非破坏性增量合并，彻底解决 B034“新版 DB 配旧版词库”错位。
            if (string.Equals(leaf, "zh-CN.bytes", StringComparison.OrdinalIgnoreCase) &&
                TryGetFileLength(dstBytes, out long existingZhLen) &&
                existingZhLen >= HealthyBundledZhCnMinBytes)
            {
                string? newerSupplement = SelectNewerLocalZhSupplementSource(localLowRoot, streamingDir, dstBytes, existingZhLen);
                if (!string.IsNullOrWhiteSpace(newerSupplement))
                {
                    string supplementDst = Path.Combine(targetTransDir, LocalOfficialZhSupplementFileName);
                    if (NeedsFileSync(newerSupplement, supplementDst))
                    {
                        CopyFileAtomically(newerSupplement, supplementDst);
                        log?.Invoke($"[增量词库] 已保全内置 zh-CN.bytes（{existingZhLen:N0} 字节），并同步本机新版词库至 {supplementDst} 供服务端增量合并。");
                    }
                }
                else
                {
                    log?.Invoke($"[内置词库] 检测到发布包已内置健康简体中文词库 {dstBytes}（{existingZhLen:N0} 字节），优先保全不被本机缓存覆写。");
                }
                continue;
            }

            if (NeedsFileSync(srcBytes, dstBytes))
            {
                CopyFileAtomically(srcBytes, dstBytes);
                copiedTranslations++;
            }
        }

        if (copiedTranslations > 0)
        {
            log?.Invoke($"[自动提取] 已从本机客户端同步 {copiedTranslations} 个原版多语言数据包至 {targetTransDir}。");
        }

        // 4. 双向同步历史版本图鉴数据包（data\historical_cards.pack <-> 游戏目录 BepInEx\config\historical_cards.pack）
        EnsureHistoricalPackSynced(fullServerDir, fullDataDir, resolvedGameDir, log);

        bool hasZhCnTranslation = IsNonEmptyFile(Path.Combine(targetTransDir, "zh-CN.bytes"));
        var warnings = new List<string>();
        if (!hasZhCnTranslation)
        {
            string zhWarn =
                "未在本机找到官方中文词库 zh-CN.bytes（Steam 游戏内置 StreamingAssets 不含该文件，仅在启动过官方客户端中文界面后缓存于 LocalLow）。" +
                "服务端已自动禁用官库中文白名单过滤（仍会加载外挂补缺词典 custom_zh_overlay.json），不会再出现事件或商店全空；" +
                "如需完整官方中文界面，请先通过 Steam 启动一次官方测试服（PTR）并切换简体中文。";
            warnings.Add(zhWarn);
            log?.Invoke($"[警告] {zhWarn}");
        }

        if (usingNonPtrGameDataFallback && !string.IsNullOrWhiteSpace(selectedGameDataSource))
        {
            string dbWarn =
                $"当前 GameData.db 来自非 PTR 缓存或内置包（{selectedGameDataSource}），未检测到 ptr\\cache\\GameData.db。" +
                "若本机 Steam 仍停留在正式服（非 PTR 测试分支）或从未启动过 PTR 更新，部分卡牌数值可能与 PTR 有差异；" +
                "建议在 Steam 右键《The Bazaar》→ 属性 → 测试版 中切换至官方测试服（PTR）分支并更新一次。";
            warnings.Add(dbWarn);
            log?.Invoke($"[警告] {dbWarn}");
        }

        string? combinedWarning = warnings.Count > 0 ? string.Join(" ", warnings) : null;
        string summary = (copiedDlls > 0 || extractedDb || copiedZip || copiedTranslations > 0)
            ? $"已自动补齐本机原版运行资产（DLL={copiedDlls}，GameData.db={(extractedDb ? "已提取" : "已就绪")}，语言包={copiedTranslations}）。"
            : "本地服务端原版运行资产已完整就绪。";
        return new VanillaAssetProvisionResult(
            true,
            copiedDlls,
            extractedDb,
            copiedZip,
            copiedTranslations,
            summary,
            HasZhCnTranslation: hasZhCnTranslation,
            UsingNonPtrGameDataFallback: usingNonPtrGameDataFallback,
            DiagnosticWarning: combinedWarning);
    }

    private const string HistoricalPackFileName = "historical_cards.pack";

    private static readonly byte[] HistoricalPackMagicBytes =
    {
        (byte)'B', (byte)'Z', (byte)'H', (byte)'P',
        (byte)'0', (byte)'0', (byte)'0', (byte)'1'
    };

    /// <summary>
    /// 确保历史版本数据包在本地单机服务端 data 目录与游戏目录 BepInEx\config 之间自动同步就绪（非致命）。
    /// </summary>
    internal static void EnsureHistoricalPackSynced(
        string fullServerDir,
        string fullDataDir,
        string? resolvedGameDir,
        Action<string>? log = null)
    {
        try
        {
            string dataPackPath = Path.Combine(fullDataDir, HistoricalPackFileName);
            string[] bundledCandidates =
            {
                Path.Combine(fullServerDir, "data", HistoricalPackFileName),
                Path.Combine(fullServerDir, HistoricalPackFileName),
                Path.GetFullPath(Path.Combine(fullServerDir, "..", "data", HistoricalPackFileName)),
                Path.GetFullPath(Path.Combine(fullServerDir, "..", "dist", "data", HistoricalPackFileName)),
                Path.GetFullPath(Path.Combine(fullServerDir, "..", "..", "dist", "data", HistoricalPackFileName))
            };

            string? bestBundledSource = null;
            foreach (string candidate in bundledCandidates)
            {
                if (string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(dataPackPath), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (IsValidHistoricalPackFile(candidate))
                {
                    bestBundledSource = candidate;
                    break;
                }
            }

            if (bestBundledSource != null && (!IsValidHistoricalPackFile(dataPackPath) || NeedsFileSync(bestBundledSource, dataPackPath)))
            {
                CopyFileAtomically(bestBundledSource, dataPackPath);
                log?.Invoke($"[历史图鉴] 已同步 historical_cards.pack 至本地服务端数据目录：{dataPackPath}");
            }

            string? clientPackPath = !string.IsNullOrWhiteSpace(resolvedGameDir)
                ? Path.Combine(resolvedGameDir, "BepInEx", "config", HistoricalPackFileName)
                : null;

            if (!IsValidHistoricalPackFile(dataPackPath) &&
                !string.IsNullOrWhiteSpace(clientPackPath) &&
                IsValidHistoricalPackFile(clientPackPath))
            {
                CopyFileAtomically(clientPackPath, dataPackPath);
                log?.Invoke($"[历史图鉴] 已从游戏目录复用 historical_cards.pack 至本地服务端数据目录：{dataPackPath}");
            }

            if (IsValidHistoricalPackFile(dataPackPath) && !string.IsNullOrWhiteSpace(clientPackPath))
            {
                if (!IsValidHistoricalPackFile(clientPackPath) || NeedsFileSync(dataPackPath, clientPackPath))
                {
                    string? clientCfgDir = Path.GetDirectoryName(clientPackPath);
                    if (!string.IsNullOrEmpty(clientCfgDir))
                    {
                        Directory.CreateDirectory(clientCfgDir);
                    }
                    CopyFileAtomically(dataPackPath, clientPackPath);
                    log?.Invoke($"[历史图鉴] 已同步 historical_cards.pack 至游戏目录：{clientPackPath}");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[历史图鉴] 同步 historical_cards.pack 时遇到非致命异常（已忽略）：{ex.Message}");
        }
    }

    private static bool IsValidHistoricalPackFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            var fi = new FileInfo(path);
            if (fi.Length < 32)
            {
                return false;
            }

            byte[] header = new byte[HistoricalPackMagicBytes.Length];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(header, 0, header.Length);
            if (read < HistoricalPackMagicBytes.Length)
            {
                return false;
            }

            for (int i = 0; i < HistoricalPackMagicBytes.Length; i++)
            {
                if (header[i] != HistoricalPackMagicBytes[i])
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveValidGameDirForAssets(string? preferredGameDir)
    {
        if (!string.IsNullOrWhiteSpace(preferredGameDir))
        {
            string full = Path.GetFullPath(preferredGameDir);
            if (Directory.Exists(Path.Combine(full, "TheBazaar_Data", "Managed")))
            {
                return full;
            }
        }

        try
        {
            var locator = new GameLocatorService();
            GameInstallInfo? detected = locator.AutoLocate(preferredGameDir);
            if (detected != null && detected.IsValidGameInstall)
            {
                return detected.GameDirectory;
            }
        }
        catch
        {
            // 自动定位异常时返回 null，交由调用方给出清晰错误提示
        }

        return null;
    }

    private static bool TryGetFileLength(string path, out long length)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 0)
            {
                length = fi.Length;
                return true;
            }
        }
        catch
        {
        }
        length = 0;
        return false;
    }

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判定源文件是否需要覆盖同步到目标路径：目标缺失/为空、文件长度变化、或源 LastWriteTimeUtc 明显更新（&gt;1s）。
    /// </summary>
    private static bool NeedsFileSync(string srcPath, string dstPath)
    {
        try
        {
            var srcInfo = new FileInfo(srcPath);
            if (!srcInfo.Exists || srcInfo.Length <= 0)
            {
                return false;
            }

            var dstInfo = new FileInfo(dstPath);
            if (!dstInfo.Exists || dstInfo.Length <= 0)
            {
                return true;
            }

            if (srcInfo.Length != dstInfo.Length)
            {
                return true;
            }

            return srcInfo.LastWriteTimeUtc > dstInfo.LastWriteTimeUtc.AddSeconds(1);
        }
        catch
        {
            return !IsNonEmptyFile(dstPath);
        }
    }

    /// <summary>
    /// 判定压缩包内的指定文件是否需要重新解压覆盖目标文件（目标缺失、条目大小变化、或压缩包修改时间新于目标）。
    /// </summary>
    private static bool NeedsZipEntryExtract(string zipPath, string entryFileName, string dstPath)
    {
        try
        {
            var zipInfo = new FileInfo(zipPath);
            if (!zipInfo.Exists || zipInfo.Length <= 0)
            {
                return false;
            }

            var dstInfo = new FileInfo(dstPath);
            if (!dstInfo.Exists || dstInfo.Length <= 0)
            {
                return true;
            }

            if (zipInfo.LastWriteTimeUtc > dstInfo.LastWriteTimeUtc.AddSeconds(1))
            {
                return true;
            }

            using var archive = ZipFile.OpenRead(zipPath);
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e.FullName.Replace('\\', '/')), entryFileName, StringComparison.OrdinalIgnoreCase) &&
                e.Length > 0);
            if (entry == null)
            {
                return false;
            }

            return entry.Length != dstInfo.Length;
        }
        catch
        {
            return !IsNonEmptyFile(dstPath);
        }
    }

    private static long TryGetZipEntryLength(string zipPath, string entryFileName)
    {
        try
        {
            if (!IsNonEmptyFile(zipPath)) return -1;
            using var archive = ZipFile.OpenRead(zipPath);
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e.FullName.Replace('\\', '/')), entryFileName, StringComparison.OrdinalIgnoreCase) &&
                e.Length > 0);
            return entry?.Length ?? -1;
        }
        catch
        {
            return -1;
        }
    }

    private static void CopyFileAtomically(string srcPath, string dstPath)
    {
        string? parent = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        string tmpPath = dstPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            File.Copy(srcPath, tmpPath, overwrite: true);
            File.Move(tmpPath, dstPath, overwrite: true);
            try
            {
                File.SetLastWriteTimeUtc(dstPath, File.GetLastWriteTimeUtc(srcPath));
            }
            catch { }
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch { }
        }
    }

    private static bool TryExtractGameDataDbFromZip(string zipPath, string dstDbPath)
    {
        string? parent = Path.GetDirectoryName(dstDbPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        string tmpPath = dstDbPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e.FullName.Replace('\\', '/')), "GameData.db", StringComparison.OrdinalIgnoreCase) &&
                e.Length > 0);
            if (entry == null)
            {
                return false;
            }

            using (Stream inStream = entry.Open())
            using (var outStream = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                inStream.CopyTo(outStream);
            }

            File.Move(tmpPath, dstDbPath, overwrite: true);
            return IsNonEmptyFile(dstDbPath);
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch { }
        }
    }

    private static void CreateGameDataZipAtomically(string srcDbPath, string dstZipPath)
    {
        string? parent = Path.GetDirectoryName(dstZipPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        string tmpPath = dstZipPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                archive.CreateEntryFromFile(srcDbPath, "GameData.db", CompressionLevel.Fastest);
            }
            File.Move(tmpPath, dstZipPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch { }
        }
    }

    /// <summary>
    /// 确保本机单机服务端就绪（默认首选 8080；遇本机健康 BazaarServer 直接复用，遇第三方端口占用自动避让候选池/OS 空闲端口）。
    /// 启动前自动检查并从本机 Steam 游戏目录补齐受版权剥离的 4 个原版 DLL、GameData.db 与多语言数据包。
    /// </summary>
    public async Task<(bool Ready, string Message)> EnsureStartedAsync(
        int port = DefaultStandalonePort,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        string? gameDir = null,
        bool allowPortFallback = true)
    {
        // 若本实例已经托管了一个健康运行中的单机服（含已避让至 18080 等端口），直接复用避免重复拉起
        if (IsManagedServerRunning)
        {
            int runningPort = ActivePort;
            if (await VerifyLocalBazaarServerAsync(runningPort, cancellationToken))
            {
                string reuseSelfMsg = IsPortFallbackActive
                    ? $"已自动避让 {port} 占用 → 127.0.0.1:{runningPort}（本机托管单机服健康运行中）。"
                    : $"检测到本机托管单机服务端已在 http://127.0.0.1:{runningPort} 健康运行，直接复用。";
                log?.Invoke($"[单机服] {reuseSelfMsg}");
                return (true, reuseSelfMsg);
            }
        }

        // 端口预检 + /api/ping & /healthz 双重指纹校验 + 第三方占用自动避让
        LocalPortResolution resolution = await ResolveAvailablePortAsync(
            preferredPort: port,
            fallbackCandidates: null,
            allowAutoFallback: allowPortFallback,
            log: log,
            cancellationToken: cancellationToken);

        if (!resolution.Success)
        {
            log?.Invoke($"[错误] {resolution.Message}");
            return (false, resolution.Message);
        }

        int selectedPort = resolution.SelectedPort;
        bool fellBack = resolution.FellBackFromPreferred;
        string localBase = $"http://127.0.0.1:{selectedPort}";
        SetActivePort(selectedPort, fellBack);

        if (resolution.ReusedExistingBazaar)
        {
            log?.Invoke($"[单机服] {resolution.Message}");
            return (true, resolution.Message);
        }

        if (fellBack)
        {
            log?.Invoke($"[单机服] {resolution.Message}");
        }

        string? serverExe = LocateServerExecutable();
        if (string.IsNullOrWhiteSpace(serverExe))
        {
            string err = "未找到本地单机服务端 BazaarServer.exe（已自动搜索同级 server\\ 与仓库 dist\\server\\）。";
            log?.Invoke($"[错误] {err}");
            return (false, err);
        }

        string serverDir = Path.GetDirectoryName(serverExe)!;
        string dataDir = LocateDataDirectory(serverExe) ?? Path.GetFullPath(Path.Combine(serverDir, "..", "data"));

        // 更新 DLL/GameData.db 前确保此前托管的单机服句柄已彻底停止，防止文件占用锁失败
        if (IsManagedServerRunning)
        {
            StopManagedServer(log);
            SetActivePort(selectedPort, fellBack);
        }

        VanillaAssetProvisionResult provision = EnsureVanillaRuntimeAssets(serverDir, dataDir, gameDir, localLowBazaarRoot: null, log: log);
        if (!provision.Ready)
        {
            return (false, provision.Message);
        }

        string stateDir = ResolveAndMigrateStateDirectory(serverDir, dataDir, log);
        Directory.CreateDirectory(stateDir);
        string modsDir = ResolveModsDirectory(serverDir, dataDir);

        ActiveServerExePath = serverExe;
        ActiveStateDirectory = stateDir;

        var psi = new ProcessStartInfo
        {
            FileName = serverExe,
            WorkingDirectory = dataDir != null ? (Path.GetDirectoryName(dataDir) ?? serverDir) : serverDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // D7-P1-03：强制仅绑定回环地址 127.0.0.1，严禁单机服暴露公网/局域网
        psi.Environment["BAZAAR_BIND"] = "127.0.0.1";
        psi.Environment["BAZAAR_PORT"] = selectedPort.ToString();
        psi.Environment["BAZAAR_STATE"] = stateDir;
        psi.Environment["BAZAAR_MODS"] = modsDir;
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            psi.Environment["BAZAAR_DATA"] = dataDir;
            string? ghostFile = EnsureGhostPoolJsonlReady(dataDir, serverDir, log);
            if (!string.IsNullOrWhiteSpace(ghostFile) && File.Exists(ghostFile))
            {
                psi.Environment["BAZAAR_GHOSTS"] = ghostFile;
            }

            string historicalPackFile = Path.Combine(dataDir, HistoricalPackFileName);
            if (File.Exists(historicalPackFile))
            {
                psi.Environment["BAZAAR_HISTORICAL_PACK"] = historicalPackFile;
            }
        }

        log?.Invoke($"[单机服] 正在启动本地服务端（127.0.0.1:{selectedPort}）：{serverExe}");
        log?.Invoke($"[单机服] 存档目录：{stateDir} ｜ 数据目录：{dataDir ?? "默认"} ｜ Mod 目录：{modsDir}");

        Process proc = Process.Start(psi) ?? throw new InvalidOperationException("无法拉起 BazaarServer.exe 进程。");
        var job = new ManagedJobObject();
        if (job.TryAssignProcess(proc))
        {
            log?.Invoke($"[单机服] 已绑定 Windows Job Object（PID={proc.Id}，防孤儿进程保护已启用）。");
        }

        var stderrTailLock = new object();
        var stderrTail = new Queue<string>(16);

        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                log?.Invoke($"[单机服] {e.Data}");
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                string line = e.Data.Trim();
                lock (stderrTailLock)
                {
                    if (stderrTail.Count >= 12)
                    {
                        stderrTail.Dequeue();
                    }
                    stderrTail.Enqueue(line);
                }
                log?.Invoke($"[单机服/ERR] {e.Data}");
            }
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        lock (_gate)
        {
            _jobObject?.Dispose();
            _jobObject = job;
            _serverProcess = proc;
            _startedByUs = true;
        }

        // 轮询 /api/ping 与 /healthz（校验 BazaarServer 专属 JSON 指纹），最长等待 30 秒
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (proc.HasExited)
            {
                // 等待异步 ErrorDataReceived 回调短暂排空，确保捕获 .NET apphost / 启动期最后报错行
                try { proc.WaitForExit(300); } catch { }
                string[] capturedStderr;
                lock (stderrTailLock)
                {
                    capturedStderr = stderrTail.ToArray();
                }
                string exitMsg = FormatPrematureExitMessage(proc.ExitCode, capturedStderr);
                log?.Invoke($"[错误] {exitMsg}");
                return (false, exitMsg);
            }

            if (await VerifyLocalBazaarServerAsync(selectedPort, cancellationToken, probeTimeoutMs: 1500))
            {
                string okMsg = fellBack
                    ? $"本地单机服务端已就绪（已自动避让 {port} 占用 → 127.0.0.1:{selectedPort}，PID={proc.Id}）。"
                    : $"本地单机服务端已就绪（PID={proc.Id}，{localBase}/healthz）。";
                log?.Invoke($"[成功] {okMsg}");
                return (true, okMsg);
            }

            await Task.Delay(400, cancellationToken);
        }

        StopManagedServer(log);
        const string timeoutMsg = "等待本地单机服务端 /healthz 就绪超时（30 秒），已终止进程。";
        log?.Invoke($"[错误] {timeoutMsg}");
        return (false, timeoutMsg);
    }

    private const int DotNetFrameworkMissingExitCode = unchecked((int)0x80008096);   // -2147450730 FrameworkMissingFailure
    private const int DotNetCoreHostMissingExitCode = unchecked((int)0x80008083);    // -2147450749 CoreHostLibMissingFailure
    private const int DotNetHostUnsupportedExitCode = unchecked((int)0x80008093);    // -2147450733 HostApiUnsupportedVersion

    /// <summary>
    /// 将本地单机服务端提前退出的退出码与 stderr 尾部格式化为用户可直接行动的中文诊断提示。
    /// 识别 .NET 宿主缺运行库/文件受损退出码（如 -2147450730 / 0x80008096），并附带关键错误摘要。
    /// </summary>
    public static string FormatPrematureExitMessage(int exitCode, IReadOnlyList<string>? stderrLines = null)
    {
        string hexCode = $"0x{unchecked((uint)exitCode):X8}";
        string joinedErr = stderrLines == null || stderrLines.Count == 0
            ? string.Empty
            : string.Join("\n", stderrLines);

        bool isMissingRuntime =
            exitCode == DotNetFrameworkMissingExitCode ||
            exitCode == DotNetCoreHostMissingExitCode ||
            exitCode == DotNetHostUnsupportedExitCode ||
            joinedErr.Contains("Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase) ||
            joinedErr.Contains("FrameworkMissingFailure", StringComparison.OrdinalIgnoreCase) ||
            joinedErr.Contains("hostfxr", StringComparison.OrdinalIgnoreCase);

        var sb = new System.Text.StringBuilder();
        if (isMissingRuntime)
        {
            sb.AppendLine($"本地单机服务端启动失败：缺少 .NET 8 / ASP.NET Core 运行环境或内置运行库文件受损（退出码 {exitCode} / {hexCode}）。");
            sb.AppendLine();
            sb.AppendLine("建议排查步骤：");
            sb.AppendLine("1. 若使用最新版自包含发布包，请确认已完整解压整个压缩包（勿仅拷贝单个 exe），并检查杀毒软件是否误删了 server\\ 目录下的 DLL；");
            sb.AppendLine("2. 若使用旧版非独立包或源码编译目录，请安装「ASP.NET Core 8.0 Runtime (Windows x64)」后重试；");
            sb.Append("3. 详细错误日志请切换至左侧「自检与诊断日志」页查看。");
        }
        else
        {
            sb.Append($"本地单机服务端提前退出（退出码 {exitCode} / {hexCode}），请切换至左侧「自检与诊断日志」页查看完整日志。");
        }

        if (stderrLines != null && stderrLines.Count > 0)
        {
            string[] summaryLines = stderrLines
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .TakeLast(3)
                .Select(l =>
                {
                    string trimmed = l.Trim();
                    return trimmed.Length > 180 ? trimmed[..180] + "..." : trimmed;
                })
                .ToArray();
            if (summaryLines.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine();
                sb.AppendLine("关键错误输出：");
                foreach (string line in summaryLines)
                {
                    sb.AppendLine($"  {line}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>《The Bazaar》在 Steam 平台的默认 AppId（当无法从本机 appmanifest_*.acf 解析时兜底使用）。</summary>
    public const string DefaultTheBazaarSteamAppId = "1617400";

    /// <summary>
    /// 从 Steam appmanifest_*.acf 文本内容中解析《The Bazaar》的 Steam AppId。
    /// 仅当 manifest 匹配目标 installdir 或游戏名（The Bazaar）时返回解析到的纯数字 AppId，否则返回 null。
    /// </summary>
    public static string? ParseSteamAppIdFromManifestContent(string? acfContent, string? expectedInstallDir = null)
    {
        if (string.IsNullOrWhiteSpace(acfContent))
        {
            return null;
        }

        var appIdMatch = System.Text.RegularExpressions.Regex.Match(
            acfContent,
            "\"appid\"\\s+\"(\\d+)\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!appIdMatch.Success)
        {
            return null;
        }

        string appId = appIdMatch.Groups[1].Value.Trim();
        if (string.IsNullOrEmpty(appId))
        {
            return null;
        }

        var installDirMatch = System.Text.RegularExpressions.Regex.Match(
            acfContent,
            "\"installdir\"\\s+\"([^\"]+)\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var nameMatch = System.Text.RegularExpressions.Regex.Match(
            acfContent,
            "\"name\"\\s+\"([^\"]+)\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        string installDir = installDirMatch.Success ? installDirMatch.Groups[1].Value.Trim() : string.Empty;
        string gameName = nameMatch.Success ? nameMatch.Groups[1].Value.Trim() : string.Empty;

        bool installDirMatched = !string.IsNullOrWhiteSpace(expectedInstallDir) &&
            string.Equals(installDir, expectedInstallDir.Trim(), StringComparison.OrdinalIgnoreCase);
        bool defaultFolderMatched = string.Equals(installDir, "The Bazaar", StringComparison.OrdinalIgnoreCase);
        bool nameMatched = string.Equals(gameName, "The Bazaar", StringComparison.OrdinalIgnoreCase);

        return (installDirMatched || defaultFolderMatched || nameMatched) ? appId : null;
    }

    /// <summary>
    /// 根据游戏安装目录自动从同库 steamapps\appmanifest_*.acf 解析《The Bazaar》Steam AppId；
    /// 若目录不在标准 Steam 库或未命中清单，则回退至官方默认 AppId（1617400）。
    /// </summary>
    public static string ResolveSteamAppId(string? gameDir)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(gameDir))
            {
                string trimmedDir = gameDir.Trim().TrimEnd('\\', '/');
                string leafName = Path.GetFileName(trimmedDir);
                DirectoryInfo? commonDir = Directory.GetParent(trimmedDir);
                DirectoryInfo? steamAppsDir = commonDir?.Parent;

                if (steamAppsDir != null &&
                    string.Equals(commonDir!.Name, "common", StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(steamAppsDir.FullName))
                {
                    foreach (string acfPath in Directory.EnumerateFiles(steamAppsDir.FullName, "appmanifest_*.acf"))
                    {
                        try
                        {
                            string content = File.ReadAllText(acfPath);
                            string? parsed = ParseSteamAppIdFromManifestContent(content, leafName);
                            if (!string.IsNullOrWhiteSpace(parsed))
                            {
                                return parsed;
                            }
                        }
                        catch
                        {
                            // 跳过无权限或损坏的单个清单文件
                        }
                    }
                }
            }
        }
        catch
        {
            // 路径解析异常时安全回退默认 AppId
        }

        return DefaultTheBazaarSteamAppId;
    }

    /// <summary>
    /// 纯净官方原版模式：通过 Steam 原生协议（steam://rungameid/&lt;AppId&gt;）拉起游戏，
    /// 避免裸启 TheBazaar.exe 绕过 Steam 导致校验报错；异常时返回清晰的兜底指引。
    /// </summary>
    public (bool Launched, string SteamUri, string AppId, string Message) LaunchPureOfficialViaSteam(
        string? gameDir,
        Action<string>? log = null)
    {
        string appId = ResolveSteamAppId(gameDir);
        string steamUri = $"steam://rungameid/{appId}";

        try
        {
            log?.Invoke($"[启动] 纯净官方原版模式：正在通过 Steam 协议拉起游戏（{steamUri}）...");
            var psi = new ProcessStartInfo
            {
                FileName = steamUri,
                UseShellExecute = true
            };
            Process.Start(psi);
            string okMsg = $"已通过 Steam 拉起纯净官方原版（{steamUri}），全部自建服插件与 BepInEx 注入已停用。";
            return (true, steamUri, appId, okMsg);
        }
        catch (Exception ex)
        {
            string fallbackMsg =
                $"无法通过 Steam 协议（{steamUri}）自动拉起游戏：{ex.Message}\n\n" +
                "已自动停用全部自建服插件与 BepInEx 注入，请手动打开 Steam 客户端并从游戏库直接启动《The Bazaar》。";
            log?.Invoke($"[警告] {fallbackMsg}");
            return (false, steamUri, appId, fallbackMsg);
        }
    }

    /// <summary>
    /// 启动《The Bazaar》游戏进程；若当前托管着单机服务端，自动在游戏退出后优雅停服。
    /// 支持可选 <paramref name="beforeStopServerOnGameExitAsync"/> 回调（在游戏退出后、单机服停服前触发，例如自动上传跨端云存档）。
    /// </summary>
    public Process LaunchGameAndWatch(
        string gameDir,
        PerformanceTuningOptions perfOptions,
        bool stopServerOnGameExit,
        Action<string>? log = null,
        Func<int, Task>? beforeStopServerOnGameExitAsync = null)
    {
        string gameExe = Path.Combine(gameDir, "TheBazaar.exe");
        if (!File.Exists(gameExe))
        {
            throw new FileNotFoundException($"未找到游戏主程序：{gameExe}", gameExe);
        }

        string unityArgs = perfOptions.BuildUnityLaunchArguments();
        var psi = new ProcessStartInfo
        {
            FileName = gameExe,
            Arguments = unityArgs,
            WorkingDirectory = gameDir,
            UseShellExecute = true
        };

        log?.Invoke($"[启动] 正在拉起游戏：{gameExe}" + (string.IsNullOrWhiteSpace(unityArgs) ? string.Empty : $" {unityArgs}"));
        Process gameProc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 TheBazaar.exe。");

        if (perfOptions.ArgHighProcessPriority)
        {
            try
            {
                gameProc.PriorityClass = ProcessPriorityClass.High;
                log?.Invoke("[启动] 已将 TheBazaar.exe 进程调度优先级提升为 High。");
            }
            catch
            {
                // 权限不足时静默降级，不影响游戏启动
            }
        }

        lock (_gate)
        {
            _monitoredGameProcess = gameProc;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await gameProc.WaitForExitAsync();
                int exitCode = 0;
                try { exitCode = gameProc.ExitCode; } catch { }
                string exitNotice = $"游戏进程（PID={gameProc.Id}）已退出（退出码 {exitCode}）。";
                log?.Invoke($"[启动] {exitNotice}");
                LifecycleMessage?.Invoke(exitNotice);

                if (beforeStopServerOnGameExitAsync != null)
                {
                    try
                    {
                        await beforeStopServerOnGameExitAsync(exitCode);
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[警告] 游戏退出后回调执行异常：{ex.Message}");
                    }
                }

                if (stopServerOnGameExit && IsManagedServerRunning)
                {
                    StopManagedServer(log);
                    LifecycleMessage?.Invoke("本地单机服务端已随游戏退出优雅停止，存档已完整保留。");
                }
            }
            catch
            {
                // 忽略监控结束异常
            }
        });

        return gameProc;
    }

    /// <summary>
    /// 优雅停止由本启动器拉起的单机服务端进程（D7-P1-03）：
    /// 拉起独立短命辅助子进程 --send-ctrl-c 投递 CTRL_C_EVENT 触发 ASP.NET Core ApplicationStopping 刷盘落库，
    /// 5 秒超时未退出才降级 Kill(entireProcessTree: true)。
    /// </summary>
    public void StopManagedServer(Action<string>? log = null)
    {
        Process? proc;
        ManagedJobObject? job;
        lock (_gate)
        {
            if (!_startedByUs || _serverProcess == null)
            {
                return;
            }
            proc = _serverProcess;
            job = _jobObject;
            _serverProcess = null;
            _jobObject = null;
            _startedByUs = false;
        }

        try
        {
            if (!proc.HasExited)
            {
                log?.Invoke($"[单机服] 正在优雅停止本地服务端（PID={proc.Id}，发送 CTRL_C 触发 SQLite WAL 刷盘）...");
                bool gracefulSignaled = TrySendCtrlCViaHelperProcess(proc.Id);
                if (!gracefulSignaled)
                {
                    try { proc.CloseMainWindow(); } catch { }
                }

                if (!proc.WaitForExit(5000))
                {
                    log?.Invoke($"[警告] 本地服务端 5 秒内未完成优雅退出，正在强制终止进程树（PID={proc.Id}）...");
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }

                log?.Invoke($"[单机服] 本地服务端已停止，存档位于：{ActiveStateDirectory}");
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[警告] 停止本地服务端时出现异常：{ex.Message}");
        }
        finally
        {
            proc.Dispose();
            job?.Dispose();
            SetActivePort(DefaultStandalonePort, fellBack: false);
        }
    }

    private static bool TrySendCtrlCViaHelperProcess(int targetPid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            string? selfExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe))
            {
                return false;
            }

            var psi = new ProcessStartInfo(selfExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--send-ctrl-c");
            psi.ArgumentList.Add(targetPid.ToString());

            using Process? helper = Process.Start(psi);
            if (helper == null)
            {
                return false;
            }

            helper.WaitForExit(1500);
            return helper.HasExited && helper.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断目录中是否包含至少 1 个合法 Mod 子目录（子目录内含 mod.json 或 manifest.json）。
    /// </summary>
    public static bool HasAnyValidModSubdirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;
        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.') || name.StartsWith('_'))
                    continue;
                if (File.Exists(Path.Combine(subDir, "mod.json"))
                    || File.Exists(Path.Combine(subDir, "manifest.json")))
                {
                    return true;
                }
            }
        }
        catch
        {
            // 忽略目录枚举异常，继续探测后续候选目录
        }
        return false;
    }

    /// <summary>
    /// 定位本地单机服应加载的 mods 根目录并显式传递给 BAZAAR_MODS：
    /// 优先命中含至少 1 个真实 Mod（如 vanessa-anime-skin）的目录，避免被空 server\mods 或空 data\mods 截胡。
    /// </summary>
    public static string ResolveModsDirectory(string serverDir, string? dataDir)
    {
        var rawCandidates = new List<string>
        {
            Path.Combine(serverDir, "..", "mods"),
        };

        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            rawCandidates.Add(Path.Combine(dataDir, "..", "mods"));
            rawCandidates.Add(Path.Combine(dataDir, "mods"));
            rawCandidates.Add(Path.Combine(dataDir, "..", "..", "mods"));
        }

        rawCandidates.Add(Path.Combine(serverDir, "mods"));

        string cur = serverDir;
        for (int i = 0; i < 6; i++)
        {
            rawCandidates.Add(Path.Combine(cur, "mods"));
            string? parent = Directory.GetParent(cur)?.FullName;
            if (string.IsNullOrWhiteSpace(parent)) break;
            cur = parent;
        }

        var candidates = new List<string>(rawCandidates.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in rawCandidates)
        {
            string full;
            try { full = Path.GetFullPath(path); }
            catch { continue; }
            if (seen.Add(full))
                candidates.Add(full);
        }

        // 第一轮：优先返回首个包含合法 Mod 的目录
        foreach (string dir in candidates)
        {
            if (HasAnyValidModSubdirectory(dir))
                return dir;
        }

        // 第二轮：若全为空目录，回退首个已存在目录
        foreach (string dir in candidates)
        {
            if (Directory.Exists(dir))
                return dir;
        }

        return Path.GetFullPath(Path.Combine(serverDir, "..", "mods"));
    }

    /// <summary>
    /// 返回 PC 发布版默认独立用户存档目录（%LOCALAPPDATA%\BazaarHub\state），与程序解压目录彻底解耦。
    /// </summary>
    public static string GetDefaultPersistentStateDirectory(string? localAppDataOverride = null)
    {
        string baseDir = !string.IsNullOrWhiteSpace(localAppDataOverride)
            ? localAppDataOverride.Trim()
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = AppContext.BaseDirectory;
        }
        return Path.GetFullPath(Path.Combine(baseDir, "BazaarHub", "state"));
    }

    /// <summary>
    /// 解析当前应使用的单机存档目录（仅供展示或启动前查询，不执行文件写入）。
    /// 优先级：BAZAAR_STATE 环境变量 > 源码仓库 logs\standalone-state > %LOCALAPPDATA%\BazaarHub\state。
    /// </summary>
    public static string ResolveStateDirectory(string? serverDir, string? dataDir, string? localAppDataOverride = null)
    {
        string? envOverride = Environment.GetEnvironmentVariable("BAZAAR_STATE");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            try { return Path.GetFullPath(envOverride.Trim()); }
            catch { /* 忽略非法路径，回退默认 */ }
        }

        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            string? distDir = Directory.GetParent(dataDir)?.FullName;
            string? repoRoot = distDir != null ? Directory.GetParent(distDir)?.FullName : null;
            if (!string.IsNullOrWhiteSpace(repoRoot) &&
                File.Exists(Path.Combine(repoRoot, "src", "BazaarServer", "BazaarServer.csproj")))
            {
                return Path.GetFullPath(Path.Combine(repoRoot, "logs", "standalone-state"));
            }
        }

        return GetDefaultPersistentStateDirectory(localAppDataOverride);
    }

    /// <summary>
    /// 解析独立存档目录；若目标目录尚无 bazaar.db，则自动从旧版程序目录（server\state）执行一次性无损迁移（保留原旧文件不动）。
    /// </summary>
    public static string ResolveAndMigrateStateDirectory(
        string? serverDir,
        string? dataDir,
        Action<string>? log = null,
        string? localAppDataOverride = null)
    {
        string canonicalDir = ResolveStateDirectory(serverDir, dataDir, localAppDataOverride);
        Directory.CreateDirectory(canonicalDir);

        if (string.IsNullOrWhiteSpace(serverDir))
        {
            return canonicalDir;
        }

        string canonicalDb = Path.Combine(canonicalDir, "bazaar.db");
        bool canonicalHasDb = File.Exists(canonicalDb) && new FileInfo(canonicalDb).Length > 0;
        if (canonicalHasDb)
        {
            return canonicalDir;
        }

        // 兼容老版发布包落盘位置：<serverDir>\state\bazaar.db（以及同级旧 state 目录）
        var legacyCandidates = new List<string>();
        try { legacyCandidates.Add(Path.GetFullPath(Path.Combine(serverDir, "state"))); } catch { }
        try
        {
            string? parent = Directory.GetParent(serverDir)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent))
            {
                legacyCandidates.Add(Path.GetFullPath(Path.Combine(parent, "state")));
            }
        }
        catch { }

        foreach (string legacyDir in legacyCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(legacyDir, canonicalDir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string legacyDb = Path.Combine(legacyDir, "bazaar.db");
            if (!File.Exists(legacyDb) || new FileInfo(legacyDb).Length == 0)
            {
                continue;
            }

            try
            {
                var copied = new List<string>();
                string[] candidateFiles = { "bazaar.db", "bazaar.db-wal", "bazaar.db-shm", "mods_state.json" };
                foreach (string name in candidateFiles)
                {
                    string src = Path.Combine(legacyDir, name);
                    if (!File.Exists(src)) continue;
                    string dst = Path.Combine(canonicalDir, name);
                    if (File.Exists(dst) && new FileInfo(dst).Length > 0) continue;

                    string tmp = dst + $".migrate_{Guid.NewGuid():N}.tmp";
                    try
                    {
                        using (var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            inFs.CopyTo(outFs);
                        }
                        File.Move(tmp, dst, overwrite: true);
                        copied.Add(name);
                    }
                    finally
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    }
                }

                if (copied.Count > 0)
                {
                    string stampPath = Path.Combine(canonicalDir, ".migrated_from_legacy.json");
                    string stampJson = JsonSerializer.Serialize(new
                    {
                        migratedAtUtc = DateTime.UtcNow.ToString("O"),
                        sourceDir = legacyDir,
                        targetDir = canonicalDir,
                        filesCopied = copied
                    }, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(stampPath, stampJson, new UTF8Encoding(false));
                    log?.Invoke($"[保档迁移] 已将旧版程序目录存档自动无损迁移至独立目录：{legacyDir} -> {canonicalDir}（共 {copied.Count} 个文件，原旧目录文件保持不动）。");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[保档迁移] 警告：自动迁移旧版存档 {legacyDir} 时出现异常（{ex.Message}），可手动使用「导入存档」恢复。");
            }

            break;
        }

        return canonicalDir;
    }

    /// <summary>
    /// 为 Hub 界面与导出/导入功能解析当前本机单机存档目录（无需先启动服务端）。
    /// </summary>
    public string ResolvePreferredStateDirectoryForUi()
    {
        if (!string.IsNullOrWhiteSpace(ActiveStateDirectory))
        {
            return ActiveStateDirectory!;
        }

        string? serverExe = LocateServerExecutable();
        string? serverDir = !string.IsNullOrWhiteSpace(serverExe) ? Path.GetDirectoryName(serverExe) : null;
        string? dataDir = !string.IsNullOrWhiteSpace(serverExe) ? LocateDataDirectory(serverExe) : null;
        return ResolveStateDirectory(serverDir, dataDir);
    }

    /// <summary>
    /// 尝试定位随包自带的服务端目录与数据目录（供清理残留或自检复用）。
    /// </summary>
    public (string? ServerDir, string? DataDir) TryResolveBundledServerAndDataDirs()
    {
        string? serverExe = LocateServerExecutable();
        string? serverDir = !string.IsNullOrWhiteSpace(serverExe) ? Path.GetDirectoryName(serverExe) : null;
        string? dataDir = !string.IsNullOrWhiteSpace(serverExe) ? LocateDataDirectory(serverExe) : null;
        return (serverDir, dataDir);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopManagedServer();
        lock (_gate)
        {
            _monitoredGameProcess?.Dispose();
            _monitoredGameProcess = null;
        }
    }
}
