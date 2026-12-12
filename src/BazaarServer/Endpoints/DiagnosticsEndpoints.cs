using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using BazaarCore.Combat;
using BazaarServer.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;

namespace BazaarServer.Endpoints;

/// <summary>
/// 零常态负担的轻量服务端诊断环形缓冲（仅在 HTTP &gt;= 400、未捕获异常或命令拒单时写入；正常 200 OK 路径 0 锁 0 分配）。
/// </summary>
public sealed class DiagnosticsRingBuffer
{
    public const int DefaultCapacity = 50;

    public sealed record Entry(
        DateTime TimestampUtc,
        string Category,
        string Method,
        string Path,
        int StatusCode,
        long DurationMs,
        string Summary);

    private readonly Entry[] _ring;
    private readonly object _sync = new();
    private int _head;
    private int _count;

    public int Capacity => _ring.Length;

    public DiagnosticsRingBuffer(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _ring = new Entry[capacity];
    }

    public int Count
    {
        get { lock (_sync) return _count; }
    }

    public void RecordHttpError(string method, string path, int statusCode, long durationMs, string? summary = null)
    {
        if (statusCode < 400) return;
        string cleanSummary = DiagnosticsRedactor.RedactAndTruncate(
            string.IsNullOrWhiteSpace(summary) ? $"HTTP {statusCode}" : summary,
            320);
        Append(new Entry(
            DateTime.UtcNow,
            "http_error",
            DiagnosticsRedactor.RedactAndTruncate(method, 16),
            DiagnosticsRedactor.RedactAndTruncate(path, 160),
            statusCode,
            Math.Max(0, durationMs),
            cleanSummary));
    }

    public void RecordException(string method, string path, Exception ex, long durationMs = 0)
    {
        if (ex == null) return;
        string summary = DiagnosticsRedactor.RedactAndTruncate($"{ex.GetType().Name}: {ex.Message}", 320);
        Append(new Entry(
            DateTime.UtcNow,
            "exception",
            DiagnosticsRedactor.RedactAndTruncate(method, 16),
            DiagnosticsRedactor.RedactAndTruncate(path, 160),
            500,
            Math.Max(0, durationMs),
            summary));
    }

    public void RecordCommandError(string commandType, string? runState, string? errorMessage)
    {
        string summary = DiagnosticsRedactor.RedactAndTruncate(
            $"{commandType} [{runState ?? "?"}] => {errorMessage ?? "error"}",
            320);
        Append(new Entry(
            DateTime.UtcNow,
            "command_error",
            "CMD",
            "/commands",
            400,
            0,
            summary));
    }

    private void Append(Entry entry)
    {
        lock (_sync)
        {
            if (_count == _ring.Length)
            {
                _ring[_head] = entry;
                _head = (_head + 1) % _ring.Length;
            }
            else
            {
                int tail = (_head + _count) % _ring.Length;
                _ring[tail] = entry;
                _count++;
            }
        }
    }

    public List<Entry> Snapshot()
    {
        lock (_sync)
        {
            var result = new List<Entry>(_count);
            for (int i = 0; i < _count; i++)
                result.Add(_ring[(_head + i) % _ring.Length]);
            return result;
        }
    }
}

/// <summary>
/// 诊断信息统一自动脱敏器：确保诊断包与上报落盘中绝不残留 Bearer Token、密码、会话口令或 Cookie。
/// </summary>
public static partial class DiagnosticsRedactor
{
    private static readonly Regex SensitiveKeyNameRegex = MySensitiveKeyNameRegex();
    private static readonly Regex BearerTokenRegex = MyBearerTokenRegex();
    private static readonly Regex PlannerTokenRegex = MyPlannerTokenRegex();
    private static readonly Regex KeyValueSecretRegex = MyKeyValueSecretRegex();

    [GeneratedRegex(@"(password|passwd|pwd|secret|token|authorization|cookie|credential|apikey|api_key|session_?key|access_?key|private_?key|workshop_?token)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MySensitiveKeyNameRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/=]{6,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MyBearerTokenRegex();

    [GeneratedRegex(@"\bpln_[A-Za-z0-9\-_]{6,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MyPlannerTokenRegex();

    [GeneratedRegex(@"(?i)(""?(?:password|passwd|secret|token|authorization|cookie|x-workshop-token|x-planner-session|api_?key)""?\s*[:=]\s*""?)([^"",;\r\n&\s]+)(""?)")]
    private static partial Regex MyKeyValueSecretRegex();

    public static bool IsSensitiveKey(string? key)
        => !string.IsNullOrWhiteSpace(key) && SensitiveKeyNameRegex.IsMatch(key);

    public static string RedactText(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string s = BearerTokenRegex.Replace(input, "Bearer [REDACTED]");
        s = PlannerTokenRegex.Replace(s, "pln_[REDACTED]");
        s = KeyValueSecretRegex.Replace(s, "$1[REDACTED]$3");
        return s;
    }

    public static string RedactAndTruncate(string? input, int maxChars)
    {
        string redacted = RedactText(input);
        if (redacted.Length <= maxChars)
            return redacted;
        return redacted[..Math.Max(0, maxChars - 1)] + "…";
    }

    public static JsonNode? RedactJsonNode(JsonNode? node, int maxDepth = 16)
    {
        if (node == null || maxDepth <= 0)
            return null;

        if (node is JsonObject obj)
        {
            var keys = new List<string>(obj.Count);
            foreach (var kv in obj)
                keys.Add(kv.Key);

            foreach (string key in keys)
            {
                if (IsSensitiveKey(key))
                {
                    obj[key] = "[REDACTED]";
                }
                else if (obj[key] is JsonNode child)
                {
                    var redactedChild = RedactJsonNode(child, maxDepth - 1);
                    if (!ReferenceEquals(redactedChild, child))
                        obj[key] = redactedChild;
                }
            }
            return obj;
        }

        if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                if (item != null)
                {
                    var redactedItem = RedactJsonNode(item, maxDepth - 1);
                    if (!ReferenceEquals(redactedItem, item))
                        arr[i] = redactedItem;
                }
            }
            return arr;
        }

        if (node is JsonValue leaf && leaf.TryGetValue<string>(out string? leafStr))
        {
            string clean = RedactText(leafStr);
            if (!string.Equals(clean, leafStr, StringComparison.Ordinal))
                return JsonValue.Create(clean);
        }

        return node;
    }

    public static string HashIdentifierShort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }
}

/// <summary>
/// 轻量化诊断与手动上报端点（零常态性能开销、自动脱敏、防滥用限流与 200 份文件轮转）：
/// - <c>GET /api/diagnostics/bundle</c>：返回服务端版本、内存指标、最近 50 条错误/指令环形缓冲及脱敏当前局内 RunState 摘要；
/// - <c>POST /api/diagnostics/report</c>：接收玩家手动点击上报的诊断包（限流、单包 ≤ 256 KB、脱敏落盘并轮转保留最近 200 份至 <c>diagnostics/</c>）。
/// </summary>
public static class DiagnosticsEndpoints
{
    public const int MaxReportBodyBytes = 256 * 1024;
    public const int MaxRetainedReports = 200;
    public const int MaxReportsPerMinute = 5;
    public const int MaxReportsPerHour = 20;

    private static readonly JsonSerializerOptions DiagJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly object ReportStorageLock = new();

    private sealed class RateWindow
    {
        public readonly object Sync = new();
        public readonly Queue<long> MinuteTicks = new();
        public readonly Queue<long> HourTicks = new();
        public long LastSeenTick;
    }

    private static readonly ConcurrentDictionary<string, RateWindow> ReportRateBuckets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>清理过期上报限流桶（由后台定时维护任务调用，避免内存缓增）。</summary>
    public static int PurgeStaleRateBuckets()
    {
        long now = Environment.TickCount64;
        const long StaleMs = 2L * 3600 * 1000;
        int removed = 0;
        foreach (var kv in ReportRateBuckets)
        {
            if (now - Volatile.Read(ref kv.Value.LastSeenTick) > StaleMs
                && ReportRateBuckets.TryRemove(kv.Key, out _))
            {
                removed++;
            }
        }
        return removed;
    }

    /// <summary>供测试清理独立限流状态。</summary>
    public static void ClearRateBucketsForTesting() => ReportRateBuckets.Clear();

    public static void Map(WebApplication app, string stateDir, long serverStartTimestamp)
    {
        ArgumentNullException.ThrowIfNull(app);
        string diagnosticsDir = Path.Combine(
            string.IsNullOrWhiteSpace(stateDir) ? Path.Combine(AppContext.BaseDirectory, "state") : stateDir,
            "diagnostics");

        // ── 1. GET /api/diagnostics/bundle ────────────────────────────────────
        app.MapGet("/api/diagnostics/bundle", async (HttpContext ctx) =>
        {
            var accounts = app.Services.GetService<AccountStore>();
            var plannerSessions = app.Services.GetService<PlannerSessionStore>();
            var sessions = app.Services.GetService<SessionStore>();
            var cardPool = app.Services.GetService<CardPool>();
            var ghostPool = app.Services.GetService<PvpGhostPool>();
            var modHost = app.Services.GetService<ServerModHost>();
            var ring = app.Services.GetService<DiagnosticsRingBuffer>();

            // 识别可选身份（绝不冒充他人，仅已鉴权账号或纯本机回环单人模式附带脱敏活跃对局）
            string? resolvedAccountId = TryResolveOptionalAccountId(ctx, accounts, plannerSessions);
            Session? session = null;
            if (sessions != null && !string.IsNullOrWhiteSpace(resolvedAccountId))
            {
                session = FindSessionForAccount(sessions, resolvedAccountId);
            }
            else if (sessions != null && IsDirectLoopbackRequest(ctx) && sessions.Count == 1)
            {
                session = sessions.All.FirstOrDefault();
            }

            object? activeRunSummary = null;
            List<string> recentCommands = new();

            if (session != null)
            {
                foreach (string logLine in session.CommandLog)
                {
                    recentCommands.Add(DiagnosticsRedactor.RedactAndTruncate(logLine, 240));
                }
                if (recentCommands.Count > 50)
                    recentCommands.RemoveRange(0, recentCommands.Count - 50);

                bool enteredGate = false;
                try
                {
                    enteredGate = await session.Gate.WaitAsync(1500, ctx.RequestAborted);
                    if (enteredGate)
                    {
                        var handle = SessionRegistry.Get(session.Sid);
                        if (handle?.Run != null)
                        {
                            activeRunSummary = BuildRedactedRunSummary(handle.Run);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return Results.Empty;
                }
                catch
                {
                    // 诊断快照抓取失败不阻断诊断包导出
                }
                finally
                {
                    if (enteredGate)
                    {
                        try { session.Gate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            }

            var recentErrors = (ring?.Snapshot() ?? new List<DiagnosticsRingBuffer.Entry>())
                .Select(e => new
                {
                    timestampUtc = e.TimestampUtc.ToString("O"),
                    category = e.Category,
                    method = e.Method,
                    path = e.Path,
                    statusCode = e.StatusCode,
                    durationMs = e.DurationMs,
                    summary = e.Summary,
                })
                .ToList();

            var payload = new
            {
                ok = true,
                generatedAtUtc = DateTime.UtcNow.ToString("O"),
                server = new
                {
                    serverVersion = WorkshopEndpoints.ResolveServerVersion(),
                    uptimeSeconds = BazaarServerRuntimeDiagnostics.ComputeProcessUptimeSeconds(serverStartTimestamp),
                    memoryMb = Math.Round(GC.GetTotalMemory(false) / 1024d / 1024d, 2),
                    workingSetMb = Math.Round(Environment.WorkingSet / 1024d / 1024d, 2),
                    gcGen0 = GC.CollectionCount(0),
                    gcGen1 = GC.CollectionCount(1),
                    gcGen2 = GC.CollectionCount(2),
                    activeSessions = SessionRegistry.ActiveCount,
                    ghostBoards = ghostPool?.Count ?? 0,
                    loadedCards = cardPool?.TotalCards ?? 0,
                    enabledMods = modHost?.EnabledModCount ?? 0,
                    modSetHash = modHost?.ModSetHash ?? string.Empty,
                },
                recentErrors,
                recentCommands,
                activeRun = activeRunSummary,
            };

            return Results.Json(payload, DiagJsonOpts);
        });

        // ── 2. POST /api/diagnostics/report & POST /api/diagnostics/incident ──
        async Task<IResult> HandleIncidentUploadAsync(HttpContext ctx)
        {
            var accounts = app.Services.GetService<AccountStore>();
            var plannerSessions = app.Services.GetService<PlannerSessionStore>();

            // 1. 限流（支持单机玩家匿名免登录直接上报云服：优先按已登录账号，否则按安全解析后的客户端 IP，每分钟 ≤5 次、每小时 ≤20 次）
            string? resolvedAccountId = TryResolveOptionalAccountId(ctx, accounts, plannerSessions);
            string rateKey = !string.IsNullOrWhiteSpace(resolvedAccountId)
                ? "acc:" + DiagnosticsRedactor.HashIdentifierShort(resolvedAccountId)
                : "ip:" + ResolveSafeClientIpForRateLimit(ctx);

            if (!TryConsumeReportRateLimit(rateKey))
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "RATE_LIMITED",
                    error = "诊断包上报过于频繁，请稍后再试。",
                }, DiagJsonOpts, statusCode: StatusCodes.Status429TooManyRequests);
            }

            bool isGzip = string.Equals(ctx.Request.Headers.ContentEncoding.ToString().Trim(), "gzip", StringComparison.OrdinalIgnoreCase);
            int maxWireBytes = isGzip ? 200 * 1024 : MaxReportBodyBytes;
            const int MaxDecompressedBytes = 1536 * 1024; // 1.5 MB 解压硬上限防 zip bomb

            if (ctx.Request.ContentLength is long cl && cl > maxWireBytes)
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "PAYLOAD_TOO_LARGE",
                    error = $"诊断包超过上限（最大 {maxWireBytes / 1024} KB）。",
                }, DiagJsonOpts, statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            byte[] wireBytes;
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int total = 0;
                while (true)
                {
                    int read = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted);
                    if (read <= 0) break;
                    total += read;
                    if (total > maxWireBytes)
                    {
                        return Results.Json(new
                        {
                            ok = false,
                            code = "PAYLOAD_TOO_LARGE",
                            error = $"诊断包超过上限（最大 {maxWireBytes / 1024} KB）。",
                        }, DiagJsonOpts, statusCode: StatusCodes.Status413PayloadTooLarge);
                    }
                    ms.Write(buf, 0, read);
                }

                if (total == 0)
                {
                    return Results.Json(new
                    {
                        ok = false,
                        code = "EMPTY_BODY",
                        error = "诊断包内容不能为空。",
                    }, DiagJsonOpts, statusCode: StatusCodes.Status400BadRequest);
                }

                wireBytes = ms.ToArray();
            }

            byte[] rawBytes;
            if (isGzip)
            {
                try
                {
                    using var compressedMs = new MemoryStream(wireBytes);
                    using var gz = new GZipStream(compressedMs, CompressionMode.Decompress);
                    using var outMs = new MemoryStream();
                    byte[] buf = new byte[8192];
                    int total = 0;
                    while (true)
                    {
                        int read = gz.Read(buf, 0, buf.Length);
                        if (read <= 0) break;
                        total += read;
                        if (total > MaxDecompressedBytes)
                        {
                            return Results.Json(new
                            {
                                ok = false,
                                code = "PAYLOAD_TOO_LARGE",
                                error = "解压后诊断包超过 1.5 MB 上限。",
                            }, DiagJsonOpts, statusCode: StatusCodes.Status413PayloadTooLarge);
                        }
                        outMs.Write(buf, 0, read);
                    }
                    rawBytes = outMs.ToArray();
                }
                catch
                {
                    return Results.Json(new
                    {
                        ok = false,
                        code = "INVALID_GZIP",
                        error = "无效的 gzip 诊断包。",
                    }, DiagJsonOpts, statusCode: StatusCodes.Status400BadRequest);
                }
            }
            else
            {
                rawBytes = wireBytes;
            }

            // 3. 深度自动脱敏并封装落盘信封（附带服务端黑匣子飞行尾与 Core 异常计数）
            string rawText = Encoding.UTF8.GetString(rawBytes);
            JsonNode payloadNode;
            try
            {
                var parsed = JsonNode.Parse(rawText);
                payloadNode = parsed != null
                    ? (DiagnosticsRedactor.RedactJsonNode(parsed) ?? new JsonObject())
                    : new JsonObject { ["rawText"] = DiagnosticsRedactor.RedactText(rawText) };
            }
            catch (JsonException)
            {
                payloadNode = new JsonObject
                {
                    ["rawText"] = DiagnosticsRedactor.RedactText(rawText),
                };
            }

            string? extractedRunId = TryExtractRunIdFromPayload(payloadNode)
                ?? FlightRecorderService.Current?.LastActiveRunId;

            DateTime nowUtc = DateTime.UtcNow;
            string shortId = Guid.NewGuid().ToString("N")[..6];
            string reportId = $"{nowUtc:yyyyMMdd-HHmmss}-{shortId}";
            string incidentCode = GenerateBugShortCode(diagnosticsDir);

            var serverFlightObj = new JsonObject
            {
                ["runId"] = extractedRunId ?? string.Empty,
                ["coreAnomalies"] = JsonSerializer.SerializeToNode(CoreAnomalyCounters.Snapshot(), DiagJsonOpts),
                ["recentAnomalies"] = JsonSerializer.SerializeToNode(
                    FlightRecorderService.Current?.GetRecentAnomalies(extractedRunId) ?? new List<FlightRecorderService.FlightAnomalyEntry>(),
                    DiagJsonOpts),
                ["flightTail"] = JsonSerializer.SerializeToNode(
                    !string.IsNullOrWhiteSpace(extractedRunId)
                        ? (FlightRecorderService.Current?.TryReadRunFlightTail(extractedRunId, 120) ?? new List<string>())
                        : new List<string>(),
                    DiagJsonOpts),
            };

            var envelope = new JsonObject
            {
                ["incidentCode"] = incidentCode,
                ["reportId"] = reportId,
                ["receivedAtUtc"] = nowUtc.ToString("O"),
                ["serverVersion"] = WorkshopEndpoints.ResolveServerVersion(),
                ["reporterHash"] = !string.IsNullOrWhiteSpace(resolvedAccountId)
                    ? DiagnosticsRedactor.HashIdentifierShort(resolvedAccountId)
                    : string.Empty,
                ["payload"] = payloadNode,
                ["serverFlight"] = serverFlightObj,
            };

            string serialized = envelope.ToJsonString(DiagJsonOpts);
            byte[] finalBytes = Encoding.UTF8.GetBytes(serialized);

            int retainedCount;
            try
            {
                retainedCount = SaveReportWithRotation(diagnosticsDir, reportId, finalBytes, MaxRetainedReports);
                SaveIncidentShortCodeGzip(diagnosticsDir, incidentCode, reportId, extractedRunId ?? string.Empty, nowUtc, finalBytes);
            }
            catch (Exception ex)
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "STORAGE_ERROR",
                    error = "保存诊断包失败：" + DiagnosticsRedactor.RedactAndTruncate(ex.Message, 120),
                }, DiagJsonOpts, statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.Json(new
            {
                ok = true,
                incidentCode,
                reportId,
                savedAtUtc = nowUtc.ToString("O"),
                bytes = finalBytes.Length,
                retainedReports = retainedCount,
            }, DiagJsonOpts);
        }

        app.MapPost("/api/diagnostics/report", (Func<HttpContext, Task<IResult>>)HandleIncidentUploadAsync);
        app.MapPost("/api/diagnostics/incident", (Func<HttpContext, Task<IResult>>)HandleIncidentUploadAsync);

        // ── 3. GET /api/admin/diag/index & GET /api/admin/diag/bundle/{codeOrRunId} ──
        app.MapGet("/api/admin/diag/index", (HttpContext ctx) =>
        {
            if (AdminAccessGuard.ResolveFrom(ctx.RequestServices).TryReject(ctx, DiagJsonOpts, out var deniedResult))
                return deniedResult;

            int limit = 50;
            if (int.TryParse(ctx.Request.Query["limit"], out int parsedLimit))
                limit = Math.Clamp(parsedLimit, 1, 200);

            string indexPath = Path.Combine(diagnosticsDir, "incidents", "index.jsonl");
            var items = new List<JsonNode>();
            if (File.Exists(indexPath))
            {
                lock (ReportStorageLock)
                {
                    try
                    {
                        var lines = File.ReadAllLines(indexPath, Encoding.UTF8);
                        for (int i = lines.Length - 1; i >= 0 && items.Count < limit; i--)
                        {
                            if (string.IsNullOrWhiteSpace(lines[i])) continue;
                            try
                            {
                                var node = JsonNode.Parse(lines[i]);
                                if (node != null) items.Add(node);
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }

            return Results.Json(new
            {
                ok = true,
                count = items.Count,
                items,
            }, DiagJsonOpts);
        });

        app.MapGet("/api/admin/diag/bundle/{codeOrRunId}", (HttpContext ctx, string codeOrRunId) =>
        {
            if (AdminAccessGuard.ResolveFrom(ctx.RequestServices).TryReject(ctx, DiagJsonOpts, out var deniedResult))
                return deniedResult;

            string key = (codeOrRunId ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(key) || key.Contains("..") || key.Contains('/') || key.Contains('\\'))
            {
                return Results.Json(new { ok = false, code = "INVALID_KEY", error = "无效的报障短码或 RunId。" }, DiagJsonOpts, statusCode: StatusCodes.Status400BadRequest);
            }

            string normalizedCode = key.ToUpperInvariant();
            string incidentGzPath = Path.Combine(diagnosticsDir, "incidents", normalizedCode + ".json.gz");
            if (File.Exists(incidentGzPath))
            {
                try
                {
                    using var fs = File.OpenRead(incidentGzPath);
                    using var gz = new GZipStream(fs, CompressionMode.Decompress);
                    using var sr = new StreamReader(gz, Encoding.UTF8);
                    string json = sr.ReadToEnd();
                    return Results.Text(json, "application/json; charset=utf-8");
                }
                catch (Exception ex)
                {
                    return Results.Json(new { ok = false, code = "READ_ERROR", error = ex.Message }, DiagJsonOpts, statusCode: StatusCodes.Status500InternalServerError);
                }
            }

            // 回退按 runId 返回服务端飞行黑匣子日志
            var flightTail = FlightRecorderService.Current?.TryReadRunFlightTail(key, 500);
            if (flightTail is { Count: > 0 })
            {
                return Results.Json(new
                {
                    ok = true,
                    source = "flight_log",
                    runId = key,
                    coreAnomalies = CoreAnomalyCounters.Snapshot(),
                    recentAnomalies = FlightRecorderService.Current?.GetRecentAnomalies(key),
                    flightTail,
                }, DiagJsonOpts);
            }

            return Results.Json(new { ok = false, code = "NOT_FOUND", error = $"未找到 {key} 对应的诊断包或飞行日志。" }, DiagJsonOpts, statusCode: StatusCodes.Status404NotFound);
        });
    }

    private static string GenerateBugShortCode(string diagnosticsDir)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        string incidentsDir = Path.Combine(diagnosticsDir, "incidents");
        Span<byte> bytes = stackalloc byte[4];
        Span<char> chars = stackalloc char[4];
        for (int attempt = 0; attempt < 16; attempt++)
        {
            RandomNumberGenerator.Fill(bytes);
            for (int i = 0; i < 4; i++)
                chars[i] = alphabet[bytes[i] % alphabet.Length];
            string code = "BUG-" + new string(chars);
            if (!File.Exists(Path.Combine(incidentsDir, code + ".json.gz")))
                return code;
        }
        return "BUG-" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
    }

    private static string? TryExtractRunIdFromPayload(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        if (obj["runId"] is JsonValue v1 && v1.TryGetValue<string>(out var s1) && !string.IsNullOrWhiteSpace(s1))
            return s1.Trim();
        if (obj["activeRun"] is JsonObject ar && ar["runId"] is JsonValue v2 && v2.TryGetValue<string>(out var s2) && !string.IsNullOrWhiteSpace(s2))
            return s2.Trim();
        if (obj["serverBundle"] is JsonObject sb && sb["activeRun"] is JsonObject sar && sar["runId"] is JsonValue v3 && v3.TryGetValue<string>(out var s3) && !string.IsNullOrWhiteSpace(s3))
            return s3.Trim();
        return null;
    }

    private static void SaveIncidentShortCodeGzip(
        string diagnosticsDir,
        string incidentCode,
        string reportId,
        string runId,
        DateTime receivedAtUtc,
        byte[] utf8Content)
    {
        string incidentsDir = Path.Combine(diagnosticsDir, "incidents");
        lock (ReportStorageLock)
        {
            Directory.CreateDirectory(incidentsDir);
            string gzPath = Path.Combine(incidentsDir, incidentCode + ".json.gz");
            string tmpPath = gzPath + ".tmp";
            using (var fs = File.Create(tmpPath))
            using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            {
                gz.Write(utf8Content, 0, utf8Content.Length);
            }
            File.Move(tmpPath, gzPath, overwrite: true);

            string indexLine = JsonSerializer.Serialize(new
            {
                code = incidentCode,
                reportId,
                runId,
                receivedAtUtc = receivedAtUtc.ToString("O"),
                bytes = utf8Content.Length,
                file = incidentCode + ".json.gz",
            }, DiagJsonOpts);
            File.AppendAllText(Path.Combine(incidentsDir, "index.jsonl"), indexLine + "\n", Encoding.UTF8);

            // 轮转保留最近 100 份短码包
            var files = new DirectoryInfo(incidentsDir)
                .GetFiles("BUG-*.json.gz")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            for (int i = 100; i < files.Count; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
    }

    /// <summary>将脱敏后的诊断包原子落盘，并按文件名时间序轮转裁剪，最多保留 <paramref name="maxRetained"/> 份。</summary>
    public static int SaveReportWithRotation(string diagnosticsDir, string reportId, byte[] utf8Content, int maxRetained = MaxRetainedReports)
    {
        int cap = Math.Max(1, maxRetained);
        lock (ReportStorageLock)
        {
            Directory.CreateDirectory(diagnosticsDir);
            string fileName = reportId.StartsWith("diag_", StringComparison.OrdinalIgnoreCase)
                ? reportId + ".json"
                : "diag_" + reportId + ".json";
            string finalPath = Path.Combine(diagnosticsDir, fileName);
            string tmpPath = finalPath + ".tmp";
            File.WriteAllBytes(tmpPath, utf8Content);
            File.Move(tmpPath, finalPath, overwrite: true);

            var files = Directory.GetFiles(diagnosticsDir, "diag_*.json", SearchOption.TopDirectoryOnly);
            if (files.Length > cap)
            {
                Array.Sort(files, StringComparer.Ordinal);
                int toDelete = files.Length - cap;
                for (int i = 0; i < toDelete; i++)
                {
                    try { File.Delete(files[i]); } catch { }
                }
                return files.Length - toDelete;
            }
            return files.Length;
        }
    }

    private static bool TryConsumeReportRateLimit(string rateKey)
    {
        long now = Environment.TickCount64;
        var bucket = ReportRateBuckets.GetOrAdd(rateKey, _ => new RateWindow());
        lock (bucket.Sync)
        {
            bucket.LastSeenTick = now;
            while (bucket.MinuteTicks.Count > 0 && now - bucket.MinuteTicks.Peek() >= 60_000L)
                bucket.MinuteTicks.Dequeue();
            while (bucket.HourTicks.Count > 0 && now - bucket.HourTicks.Peek() >= 3_600_000L)
                bucket.HourTicks.Dequeue();

            if (bucket.MinuteTicks.Count >= MaxReportsPerMinute || bucket.HourTicks.Count >= MaxReportsPerHour)
                return false;

            bucket.MinuteTicks.Enqueue(now);
            bucket.HourTicks.Enqueue(now);
            return true;
        }
    }

    private static string? TryResolveOptionalAccountId(
        HttpContext ctx,
        AccountStore? accounts,
        PlannerSessionStore? plannerSessions)
    {
        if (accounts == null) return null;

        if (plannerSessions != null)
        {
            var plnAuth = plannerSessions.ResolveAuth(ctx, accounts);
            if (plnAuth.IsAuthenticated && plnAuth.Principal != null)
                return plnAuth.Principal.AccountId;
        }

        var accAuth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: false, allowLegacyUsernameFallback: false);
        if (accAuth.IsAuthenticated && accAuth.Account != null)
            return accAuth.Account.AccountId.ToString("N");

        return null;
    }

    private static bool IsDirectLoopbackRequest(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("X-Forwarded-For") || ctx.Request.Headers.ContainsKey("X-Real-IP"))
            return false;
        var remoteIp = ctx.Connection.RemoteIpAddress;
        return remoteIp != null && IPAddress.IsLoopback(remoteIp);
    }

    /// <summary>
    /// 仅当直连来源是本机回环（Nginx 反代）时才信任 X-Real-IP / X-Forwarded-For，避免公网直连伪造头绕过限流，同时防止反代下全服玩家共享同一 127.0.0.1 限流桶。
    /// </summary>
    private static string ResolveSafeClientIpForRateLimit(HttpContext ctx)
    {
        var remoteIp = ctx.Connection.RemoteIpAddress;
        if (remoteIp != null && IPAddress.IsLoopback(remoteIp))
        {
            string realIp = ctx.Request.Headers["X-Real-IP"].ToString().Trim();
            if (!string.IsNullOrEmpty(realIp) && IPAddress.TryParse(realIp, out var parsedReal))
                return parsedReal.ToString();

            string xff = ctx.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(xff))
            {
                string first = xff.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
                if (IPAddress.TryParse(first, out var parsedXff))
                    return parsedXff.ToString();
            }
        }
        return remoteIp?.ToString() ?? "unknown";
    }

    private static Session? FindSessionForAccount(SessionStore sessions, string accountId)
    {
        if (Guid.TryParse(accountId, out var parsed))
        {
            return sessions.GetByAccount(parsed.ToString("N"))
                ?? sessions.GetByAccount(parsed.ToString("D"));
        }
        return sessions.GetByAccount(accountId);
    }

    private static object BuildRedactedRunSummary(RunState run)
    {
        var boardCards = new List<object>();
        foreach (var c in run.Cards.Values)
        {
            if (c.Owner != ECombatantId.Player) continue;
            boardCards.Add(new
            {
                instanceId = c.InstanceId,
                templateId = c.TemplateId.ToString("D"),
                customCardId = c.CustomCardId,
                type = c.Type.ToString(),
                section = c.Section?.ToString(),
                socket = c.Socket.HasValue ? (int?)c.Socket.Value : null,
                size = c.Size.ToString(),
                tier = c.Tier.ToString(),
                enchantment = c.Enchantment?.ToString(),
                coreEnchantment = c.CoreCard?.Enchantment,
                permanentEnchantment = c.CoreCard?.PermanentEnchantment,
                dayEnchantment = c.CoreCard?.DayEnchantment,
                hourEnchantment = c.CoreCard?.HourEnchantment,
                extraTags = c.CoreCard?.ExtraTags is { Count: > 0 } et ? et.ToArray() : Array.Empty<string>(),
            });
        }

        var selectionCards = new List<object>();
        foreach (string selId in run.SelectionSet)
        {
            if (run.Cards.TryGetValue(selId, out var selCard))
            {
                selectionCards.Add(new
                {
                    instanceId = selCard.InstanceId,
                    templateId = selCard.TemplateId.ToString("D"),
                    customCardId = selCard.CustomCardId,
                    type = selCard.Type.ToString(),
                    owner = selCard.Owner?.ToString(),
                    size = selCard.Size.ToString(),
                    tier = selCard.Tier.ToString(),
                    enchantment = selCard.Enchantment?.ToString(),
                    buyPrice = selCard.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int bp) ? (int?)bp : null,
                });
            }
            else
            {
                selectionCards.Add(new
                {
                    instanceId = selId,
                    dangling = true,
                });
            }
        }

        return new
        {
            runId = run.RunId,
            day = run.Day,
            hour = run.Hour,
            state = run.State.ToString(),
            hero = run.Hero.ToString(),
            playMode = run.PlayMode.ToString(),
            specialMode = run.CustomRules?.CanonicalPrimaryMode.ToString() ?? "Standard",
            isEndless = run.CustomRules?.IsEndlessEnabled ?? false,
            coreAnomalies = CoreAnomalyCounters.Snapshot(),
            flightAnomalies = FlightRecorderService.Current?.GetRecentAnomalies(run.RunId),
            flightTail = FlightRecorderService.Current?.TryReadRunFlightTail(run.RunId, 60),
            victories = run.Victories,
            defeats = run.Defeats,
            prestige = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 0),
            gold = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0),
            health = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Health, 0),
            healthMax = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, 0),
            level = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1),
            unlockedSlots = run.UnlockedSlots,
            currentEncounterId = run.CurrentEncounterId,
            activeEncounterCardInstanceId = run.ActiveEncounterCardInstanceId,
            stateVersion = run.StateVersion,
            rerollCost = run.RerollCost,
            rerollsRemaining = run.RerollsRemaining,
            selectionsMadeInCurrentContext = run.SelectionsMadeInCurrentContext,
            currentMaxSelections = run.CurrentMaxSelections,
            canExit = run.SelectionRules?.CanExit ?? false,
            monsterLootPagesCount = run.MonsterLootPages.Count,
            monsterLootPageIndex = run.MonsterLootPageIndex,
            suspendedStatesCount = run.SuspendedStates.Count,
            selectionSetCount = run.SelectionSet.Count,
            selectionCards,
            boardCards,
        };
    }
}
