using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarLauncher.Core;
using BazaarModSdk;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

/// <summary>
/// 平台无关的竞技场队列状态解析与免登 URL 拼接纯托管核心（零 Unity / Win32 / Mono 专有依赖，便于未来安卓客户端与纯 .NET 单测直接复用）。
/// </summary>
internal static class ArenaBridgeCore
{
    internal sealed class ArenaOpponentBrief
    {
        public int Index;
        public string Name = string.Empty;
        public string Hero = string.Empty;
        public int Day;
        public bool Completed;
        public bool IsCurrent;
    }

    internal sealed class ArenaActiveQueueSnapshot
    {
        public bool HasActive;
        public string ArenaSid = string.Empty;
        public string Hero = "Vanessa";
        public string SideAName = string.Empty;
        public int RoundIndex;
        public int TotalRounds;
        public int RemainingRounds;
        public string PreservedActiveRunId = string.Empty;
        public bool HasPreservedRun;
        public string Status = string.Empty;
        public string CurrentOpponentName = string.Empty;
        public string CurrentOpponentHero = string.Empty;
        public int Wins;
        public int Losses;
        public readonly List<ArenaOpponentBrief> Opponents = new();
    }

    private static readonly Dictionary<string, string> PlayableHeroCanonical = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Vanessa"] = "Vanessa",
        ["Pygmalien"] = "Pygmalien",
        ["Dooley"] = "Dooley",
        ["Mak"] = "Mak",
        ["Jules"] = "Jules",
        ["Stelle"] = "Stelle",
        ["Karnok"] = "Karnok",
        ["Hero8"] = "Hero8",
        ["The Dragons"] = "Hero8",
    };

    private static readonly Dictionary<string, string> HeroZhMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Vanessa"] = "瓦内莎",
        ["Pygmalien"] = "皮格马利翁",
        ["Dooley"] = "杜利",
        ["Mak"] = "马克",
        ["Jules"] = "朱尔斯",
        ["Stelle"] = "丝黛尔",
        ["Karnok"] = "卡诺克",
        ["Hero8"] = "双龙",
        ["The Dragons"] = "双龙",
        ["Common"] = "通用",
    };

    internal static string NormalizeLaunchHero(string rawHero)
    {
        if (string.IsNullOrWhiteSpace(rawHero)) return "Vanessa";
        string trimmed = rawHero.Trim();
        return PlayableHeroCanonical.TryGetValue(trimmed, out string canonical) ? canonical : "Vanessa";
    }

    internal static string FormatHeroZh(string rawHero)
    {
        if (string.IsNullOrWhiteSpace(rawHero)) return "瓦内莎";
        string trimmed = rawHero.Trim();
        return HeroZhMap.TryGetValue(trimmed, out string zh) ? zh : trimmed;
    }

    internal static bool IsArenaRunId(string runId)
    {
        return !string.IsNullOrWhiteSpace(runId)
            && runId.Trim().StartsWith("arena_", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsValidRunId(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return false;
        string trimmed = runId.Trim();
        if (trimmed.Length < 4) return false;
        if (string.Equals(trimmed, "00000000-0000-0000-0000-000000000000", StringComparison.Ordinal)
            || string.Equals(trimmed, "00000000000000000000000000000000", StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    internal static bool IsValidHttpUrl(string url)
    {
        return !string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host);
    }

    /// <summary>
    /// 解析 POST /api/planner/web-ticket 响应中的 path 与 ticket 字段。
    /// </summary>
    internal static bool TryParseWebTicketResponse(string jsonBody, out string path, out string ticket)
    {
        path = string.Empty;
        ticket = string.Empty;
        if (string.IsNullOrWhiteSpace(jsonBody)) return false;

        try
        {
            var obj = JObject.Parse(jsonBody);
            path = ReadString(obj, "path") ?? string.Empty;
            ticket = ReadString(obj, "ticket") ?? string.Empty;
            return !string.IsNullOrWhiteSpace(path) || !string.IsNullOrWhiteSpace(ticket);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 拼接带一次性免登票据的 Web 工作台/复盘书绝对 URL，并严格校验仅允许 http / https 协议。
    /// 示例输出：
    ///   - http://127.0.0.1:8080/planner/#ticket=xxx&amp;tab=arena
    ///   - http://127.0.0.1:8080/planner/#ticket=xxx&amp;tab=reports&amp;runId=abc
    ///   - http://127.0.0.1:8080/planner/#ticket=xxx&amp;tab=arena&amp;fromRunId=abc
    /// </summary>
    internal static bool TryBuildPlannerTicketUrl(
        string serverBaseUrl,
        string ticketPath,
        string ticket,
        string tab,
        string runId,
        string fromRunId,
        out string url,
        out string error)
    {
        url = string.Empty;
        error = string.Empty;

        string baseClean = (serverBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!IsValidHttpUrl(baseClean))
        {
            error = "自建服地址未配置或格式无效";
            return false;
        }

        string relPath = (ticketPath ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(relPath))
        {
            string cleanTicket = (ticket ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanTicket))
            {
                error = "服务器没有返回免登票据";
                return false;
            }
            relPath = "/planner/#ticket=" + Uri.EscapeDataString(cleanTicket);
        }
        else if (!relPath.StartsWith("/", StringComparison.Ordinal))
        {
            relPath = "/" + relPath;
        }

        var sb = new StringBuilder(baseClean.Length + relPath.Length + 96);
        sb.Append(baseClean);
        sb.Append(relPath);

        bool hasHash = relPath.IndexOf('#') >= 0;
        bool needSep = hasHash && !relPath.EndsWith("#", StringComparison.Ordinal) && !relPath.EndsWith("&", StringComparison.Ordinal);

        void AppendHashParam(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (!hasHash)
            {
                sb.Append('#');
                hasHash = true;
            }
            else if (needSep)
            {
                sb.Append('&');
            }
            sb.Append(key);
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(value.Trim()));
            needSep = true;
        }

        AppendHashParam("tab", tab);
        if (IsValidRunId(runId) && !IsArenaRunId(runId))
        {
            AppendHashParam("runId", runId);
        }
        if (IsValidRunId(fromRunId) && !IsArenaRunId(fromRunId))
        {
            AppendHashParam("fromRunId", fromRunId);
        }

        string candidate = sb.ToString();
        if (!IsValidHttpUrl(candidate))
        {
            error = "生成的网页地址无效";
            return false;
        }

        url = candidate;
        return true;
    }

    /// <summary>
    /// 解析 GET /api/arena/active 响应，兼容扁平根对象与嵌套 session/arena/queue 对象格式。
    /// </summary>
    internal static ArenaActiveQueueSnapshot ParseActiveQueueResponse(string jsonBody)
    {
        var snap = new ArenaActiveQueueSnapshot();
        if (string.IsNullOrWhiteSpace(jsonBody)) return snap;

        try
        {
            var root = JObject.Parse(jsonBody);
            bool? explicitFlag = ReadBool(root, "active")
                ?? ReadBool(root, "hasActive")
                ?? ReadBool(root, "hasActiveArena")
                ?? ReadBool(root, "isActive");

            if (explicitFlag == false)
            {
                snap.HasActive = false;
                return snap;
            }

            JObject nested = (root["session"] as JObject)
                ?? (root["arena"] as JObject)
                ?? (root["queue"] as JObject);

            string ReadAny(params string[] keys)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    string v = nested != null ? ReadString(nested, keys[i]) : null;
                    if (!string.IsNullOrWhiteSpace(v)) return v;
                    v = ReadString(root, keys[i]);
                    if (!string.IsNullOrWhiteSpace(v)) return v;
                }
                return string.Empty;
            }

            int? ReadAnyInt(params string[] keys)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    int? v = nested != null ? ReadInt(nested, keys[i]) : null;
                    if (v.HasValue) return v;
                    v = ReadInt(root, keys[i]);
                    if (v.HasValue) return v;
                }
                return null;
            }

            bool? ReadAnyBool(params string[] keys)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    bool? v = nested != null ? ReadBool(nested, keys[i]) : null;
                    if (v.HasValue) return v;
                    v = ReadBool(root, keys[i]);
                    if (v.HasValue) return v;
                }
                return null;
            }

            snap.ArenaSid = ReadAny("arenaSid", "sid", "sessionId", "id");
            snap.Status = ReadAny("status", "state");
            snap.PreservedActiveRunId = ReadAny("preservedActiveRunId", "preservedRunId");
            snap.HasPreservedRun = ReadAnyBool("hasPreservedRun", "preservedActiveRun")
                ?? !string.IsNullOrWhiteSpace(snap.PreservedActiveRunId);

            string heroRaw = ReadAny("hero", "sideAHero", "playerHero");
            JObject sideAObj = (nested?["sideA"] as JObject) ?? (root["sideA"] as JObject);
            if (string.IsNullOrWhiteSpace(heroRaw) && sideAObj != null)
            {
                heroRaw = ReadString(sideAObj, "hero") ?? string.Empty;
            }
            snap.Hero = NormalizeLaunchHero(heroRaw);

            snap.SideAName = ReadAny("sideAName", "playerName");
            if (string.IsNullOrWhiteSpace(snap.SideAName) && sideAObj != null)
            {
                snap.SideAName = ReadString(sideAObj, "name") ?? string.Empty;
            }

            JArray oppArr = (nested?["opponents"] as JArray)
                ?? (root["opponents"] as JArray)
                ?? (nested?["rounds"] as JArray)
                ?? (root["rounds"] as JArray);

            int? rawRoundIndex = ReadAnyInt("roundIndex", "currentRoundIndex", "completedRounds");
            int? rawOneBasedRound = ReadAnyInt("currentRound");
            int roundIdx = rawRoundIndex ?? (rawOneBasedRound.HasValue ? Math.Max(0, rawOneBasedRound.Value - 1) : 0);
            if (roundIdx < 0) roundIdx = 0;

            if (oppArr != null)
            {
                for (int i = 0; i < oppArr.Count; i++)
                {
                    var token = oppArr[i];
                    if (token is JObject o)
                    {
                        string name = ReadString(o, "name")
                            ?? ReadString(o, "opponentName")
                            ?? ReadString(o, "label")
                            ?? ReadString(o, "title")
                            ?? $"对手 {i + 1}";
                        string oppHero = ReadString(o, "hero")
                            ?? ReadString(o, "opponentHero")
                            ?? string.Empty;
                        int day = ReadInt(o, "day") ?? 0;
                        bool completed = ReadBool(o, "completed")
                            ?? ReadBool(o, "done")
                            ?? (i < roundIdx);
                        bool isCur = ReadBool(o, "isCurrent") ?? (i == roundIdx);
                        snap.Opponents.Add(new ArenaOpponentBrief
                        {
                            Index = i,
                            Name = name,
                            Hero = oppHero,
                            Day = day,
                            Completed = completed,
                            IsCurrent = isCur,
                        });
                    }
                    else if (token != null && token.Type == JTokenType.String)
                    {
                        string s = (string)token;
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            snap.Opponents.Add(new ArenaOpponentBrief
                            {
                                Index = i,
                                Name = s.Trim(),
                                Completed = i < roundIdx,
                                IsCurrent = i == roundIdx,
                            });
                        }
                    }
                }
            }

            int totalRounds = ReadAnyInt("totalRounds", "opponentCount", "roundsCount") ?? snap.Opponents.Count;
            if (totalRounds < snap.Opponents.Count) totalRounds = snap.Opponents.Count;

            snap.TotalRounds = Math.Max(0, totalRounds);
            snap.RoundIndex = snap.TotalRounds > 0 ? Math.Min(roundIdx, snap.TotalRounds - 1) : 0;
            snap.RemainingRounds = ReadAnyInt("remainingRounds")
                ?? Math.Max(0, snap.TotalRounds - snap.RoundIndex);
            snap.Wins = Math.Max(0, ReadAnyInt("wins") ?? 0);
            snap.Losses = Math.Max(0, ReadAnyInt("losses") ?? 0);

            snap.CurrentOpponentName = ReadAny("currentOpponentName", "nextOpponentName");
            snap.CurrentOpponentHero = ReadAny("currentOpponentHero", "nextOpponentHero");

            JObject curOppObj = (nested?["currentOpponent"] as JObject) ?? (root["currentOpponent"] as JObject);
            if (curOppObj != null)
            {
                if (string.IsNullOrWhiteSpace(snap.CurrentOpponentName))
                    snap.CurrentOpponentName = ReadString(curOppObj, "name") ?? ReadString(curOppObj, "opponentName") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(snap.CurrentOpponentHero))
                    snap.CurrentOpponentHero = ReadString(curOppObj, "hero") ?? ReadString(curOppObj, "opponentHero") ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(snap.CurrentOpponentName)
                && snap.RoundIndex >= 0
                && snap.RoundIndex < snap.Opponents.Count)
            {
                var cur = snap.Opponents[snap.RoundIndex];
                snap.CurrentOpponentName = cur.Name;
                if (string.IsNullOrWhiteSpace(snap.CurrentOpponentHero))
                    snap.CurrentOpponentHero = cur.Hero;
            }

            bool hasActiveSignal = !string.IsNullOrWhiteSpace(snap.ArenaSid) || snap.TotalRounds > 0;
            snap.HasActive = explicitFlag == true ? (hasActiveSignal || nested != null) : hasActiveSignal;
            return snap;
        }
        catch
        {
            return snap;
        }
    }

    /// <summary>
    /// 从 GET /api/runs/reports/mine?limit=1 响应中提取最新一局的 runId（本地无法直接读到时作为兜底）。
    /// </summary>
    internal static string ParseLatestReportRunId(string jsonBody)
    {
        if (string.IsNullOrWhiteSpace(jsonBody)) return string.Empty;
        try
        {
            var root = JObject.Parse(jsonBody);
            if (root["runs"] is JArray runs && runs.Count > 0 && runs[0] is JObject first)
            {
                string id = ReadString(first, "runId") ?? string.Empty;
                if (IsValidRunId(id) && !IsArenaRunId(id))
                {
                    return id.Trim();
                }
            }
        }
        catch
        {
        }
        return string.Empty;
    }

    internal static string SanitizeDisplayText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\u2694' || c == '\u25B6' || c == '\u2713' || c == '\u2022' || c == '\uFE0F')
            {
                continue;
            }
            if (char.IsHighSurrogate(c) && i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
            {
                // 跳过增补平面 Emoji（如 📖 U+1F4D6）防 TMP 渲染豆腐块
                i++;
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// 清洗对手名称用于横幅与列表展示：移除 TMP 缺字形符号及服务端已拼接的重复「竞技场 X/Y · 」前缀。
    /// </summary>
    internal static string CleanOpponentDisplayName(string raw)
    {
        string clean = SanitizeDisplayText(raw);
        if (clean.Length == 0) return string.Empty;

        if (clean.StartsWith("竞技场", StringComparison.Ordinal))
        {
            int dotIdx = clean.IndexOf('·');
            if (dotIdx >= 0 && dotIdx + 1 < clean.Length)
            {
                string tail = clean.Substring(dotIdx + 1).Trim();
                if (tail.Length > 0) return tail;
            }
        }
        return clean;
    }

    internal static string FormatLobbyBannerText(ArenaActiveQueueSnapshot snap)
    {
        if (snap == null || !snap.HasActive) return string.Empty;
        int total = Math.Max(1, snap.TotalRounds);
        string progress = snap.RoundIndex > 0
            ? $"第{Math.Min(snap.RoundIndex + 1, total)}/{total}场"
            : $"共{total}场";
        string cleanOpp = CleanOpponentDisplayName(snap.CurrentOpponentName);
        string oppSuffix = !string.IsNullOrWhiteSpace(cleanOpp)
            ? $" · 下一战：{Truncate(cleanOpp, 14)}"
            : string.Empty;
        return $"竞技场 3D 队列就绪（{progress} · 原档已保护）{oppSuffix}";
    }

    internal static string FormatFriendlyHttpError(int statusCode, string body, string fallbackError)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                string trimmed = body.TrimStart();
                if (trimmed.StartsWith("{", StringComparison.Ordinal))
                {
                    var obj = JObject.Parse(trimmed);
                    string msg = ReadString(obj, "messageZh")
                        ?? ReadString(obj, "error")
                        ?? ReadString(obj, "message");
                    if (!string.IsNullOrWhiteSpace(msg))
                    {
                        return Truncate(msg, 64);
                    }
                }
            }
            catch
            {
            }
        }

        if (statusCode == 401) return "请先登录游戏账号后再试";
        if (statusCode == 404) return "当前服务端暂未启用该接口（请更新服务端）";
        if (statusCode == 0) return string.IsNullOrWhiteSpace(fallbackError) ? "无法连接自建服" : Truncate(fallbackError, 64);
        return string.IsNullOrWhiteSpace(fallbackError) ? $"请求失败（HTTP {statusCode}）" : Truncate(fallbackError, 64);
    }

    internal static string Truncate(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || maxLen <= 0 || text.Length <= maxLen) return text ?? string.Empty;
        return text.Substring(0, maxLen) + "…";
    }

    private static string ReadString(JObject obj, string key)
    {
        if (obj == null || string.IsNullOrEmpty(key)) return null;
        if (!obj.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out JToken tok)) return null;
        if (tok == null || tok.Type == JTokenType.Null || tok.Type == JTokenType.Undefined) return null;
        if (tok.Type == JTokenType.String) return (string)tok;
        return tok is JValue v ? Convert.ToString(v.Value, CultureInfo.InvariantCulture) : null;
    }

    private static int? ReadInt(JObject obj, string key)
    {
        if (obj == null || string.IsNullOrEmpty(key)) return null;
        if (!obj.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out JToken tok)) return null;
        if (tok == null || tok.Type == JTokenType.Null || tok.Type == JTokenType.Undefined) return null;
        if (tok.Type == JTokenType.Integer) return tok.Value<int>();
        string s = ReadString(obj, key);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : null;
    }

    private static bool? ReadBool(JObject obj, string key)
    {
        if (obj == null || string.IsNullOrEmpty(key)) return null;
        if (!obj.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out JToken tok)) return null;
        if (tok == null || tok.Type == JTokenType.Null || tok.Type == JTokenType.Undefined) return null;
        if (tok.Type == JTokenType.Boolean) return tok.Value<bool>();
        string s = ReadString(obj, key);
        return bool.TryParse(s, out bool b) ? b : null;
    }
}

/// <summary>
/// PC 端竞技场与离线复盘书原生桥梁模块：
///   1. 主大厅抽屉（INativeUiHost.RegisterNavDrawerEntry）与主大厅快捷栏挂载「⚔ 竞技场」入口，点击弹出极简巴扎暗金面板；
///   2. 进入主大厅或切回前台时轻量探测 GET /api/arena/active，存在 3D 竞技场队列时在主大厅顶部显示低调暗金条幅（[立即开打] / [详情] / [放弃]）；
///   3. 原生拉起 3D 对局（GameDriver.DoStartRunPublic）与放弃队列（DELETE /api/arena/active），绝不触碰普通/排位存档；
///   4. 精准 Hook EndOfRunSummaryController.OnLoadShowCards / OnDestroy，在结算页底部融洽放置「📖 查看本局复盘书」与「⚔ 送入竞技场」免登按钮，离开即彻底销毁。
/// </summary>
internal sealed class ArenaAndReportBridgeModule : IBuiltInPatchModule
{
    internal static ArenaAndReportBridgeModule Instance { get; private set; }

    public ModManifest Manifest { get; } = new()
    {
        Id = "bazaar.bridge.arena_reports",
        Name = "竞技场与复盘书桥梁",
        Version = "1.0.0",
        Author = "BazaarModKit",
        Description = "主大厅 3D 竞技场入口、活跃 3D 队列顶部横幅与结算页离线复盘书/送入竞技场一键免登直达桥梁。",
        IsBuiltIn = true,
        DefaultEnabled = true,
        Category = "Gameplay",
        SupportsHotReload = true,
    };

    public SafeHarmonyPatcher Patcher { get; private set; }

    private const float ActivePollCooldownSec = 2.5f;
    private const float FocusPollCooldownSec = 3.0f;

    private readonly object _sync = new();
    private IModContext _ctx;
    private volatile bool _enabled;
    private CancellationTokenSource _moduleCts;
    private IDisposable _navEntryReg;
    private IDisposable _authSub;
    private IDisposable _runStateSub;

    // 主线程轻量生命周期宿主（负责切回前台探测、ESC 关闭面板与主大厅按钮延迟补挂）
    private GameObject _runnerGo;
    private ArenaBridgeRunner _runner;
    private NativeUguiFactory _ui;

    // 活跃 3D 队列与网络请求状态
    private ArenaBridgeCore.ArenaActiveQueueSnapshot _activeQueue;
    private bool _activeFetchInFlight;
    private int _activeFetchSeq;
    private float _lastActiveFetchAt = -999f;
    private bool _arenaApiUnsupported;
    private string _lastQueueError = string.Empty;
    private string _modalStatusText = string.Empty;
    private bool _modalStatusIsError;
    private bool _abandonInFlight;
    private bool _ticketInFlight;
    private bool _launchInFlight;
    private string _lastObservedRunId = string.Empty;

    // 主大厅顶部 3D 队列横幅 UI
    private Canvas _bannerCanvas;
    private GameObject _bannerRootGo;
    private TextMeshProUGUI _bannerText;
    private NativeUguiFactory.ButtonHandle _bannerPlayBtn;
    private NativeUguiFactory.ButtonHandle _bannerAbandonBtn;

    // 主大厅底部快捷栏「⚔ 竞技场」紧凑入口按钮
    private GameObject _lobbyHeaderBtnGo;
    private int _lobbyHeaderAttachRetries;
    private float _nextLobbyHeaderAttachAt;

    // 竞技场轻量化暗金弹窗 UI
    private Canvas _modalCanvas;
    private GameObject _modalRootGo;
    private TextMeshProUGUI _modalStatusLabel;
    private Transform _modalBodyContent;
    private ScrollRect _modalScrollRect;
    private NativeUguiFactory.ButtonHandle _modalRefreshBtn;

    // 结算页底部暗金按钮条（挂在 EndOfRunSummaryController.transform 下，离开结算页彻底销毁）
    private GameObject _endOfRunBarGo;
    private TextMeshProUGUI _endOfRunStatusLabel;
    private string _endOfRunCapturedId = string.Empty;

    // 零 GC ESC 检测（优先新 InputSystem 反射缓存，回退 Legacy Input）
    private bool _inputInitDone;
    private PropertyInfo _kbCurrentProp;
    private PropertyInfo _kbEscapeProp;
    private PropertyInfo _keyWasPressedProp;
    private bool _legacyInputDisabled;

    // ── IBazaarClientMod 生命周期 ────────────────────────────────────────────

    public void OnLoad(IModContext context)
    {
        _ctx = context;
        Instance = this;
    }

    public void OnEnable()
    {
        lock (_sync)
        {
            CancelAndDisposeCtsLocked();
            _moduleCts = new CancellationTokenSource();
            _enabled = true;
        }

        Patcher = new SafeHarmonyPatcher(Manifest.Id);
        InstallPatches(Patcher);

        // 1. 优先复用 NativeMenuEmbedModule.Instance（INativeUiHost）在主大厅左侧抽屉注册「⚔ 竞技场」入口
        INativeUiHost uiHost = _ctx?.UiHost ?? NativeMenuEmbedModule.Instance;
        if (uiHost != null)
        {
            _navEntryReg = uiHost.RegisterNavDrawerEntry(new NativeNavEntryDescriptor
            {
                Id = "nav.arena_bridge",
                Title = "竞技场",
                Tooltip = "查看待打的 3D 竞技场队列、一键进 3D 战场，或免登打开竞技场工作台与离线复盘书",
                Order = 15,
                SentinelSceneId = 0, // 由宿主自动分配 >= 9100 哨兵 SceneID
                OnClick = () => InvokeGuarded("NavDrawer.OpenArena", OpenArenaModalOnMainThread),
            });
        }

        // 2. 订阅鉴权就绪与对局状态事件，确保登录后立即探测队列并持续记录活跃局 runId
        var bus = _ctx?.EventBus ?? BazaarLauncherPlugin.Host?.EventBus;
        if (bus != null)
        {
            _authSub = bus.Subscribe<NameAuth.AuthSucceededEvent>(OnAuthSucceeded);
            _runStateSub = bus.Subscribe<RunStateChangedModEvent>(OnRunStateChanged);
        }

        SceneManager.activeSceneChanged += OnActiveSceneChanged;

        MainThreadDispatcher.Enqueue(() => InvokeGuarded("OnEnable.MainInit", () =>
        {
            if (!_enabled) return;
            EnsureRunnerInstalled();
            string curScene = GameInspector.GetActiveSceneName();
            if (GameInspector.IsMainMenuSceneName(curScene))
            {
                ScheduleLobbyHeaderAttach();
                TriggerActiveArenaCheck(force: true, fromModal: false);
            }
        }));

        Patcher.LogSummary("[ArenaAndReportBridge] 模块已激活");
    }

    public void OnDisable()
    {
        lock (_sync)
        {
            _enabled = false;
            CancelAndDisposeCtsLocked();
        }

        SceneManager.activeSceneChanged -= OnActiveSceneChanged;

        try { _navEntryReg?.Dispose(); } catch (Exception ex) { DiagLog.SwallowOnce("ArenaBridge.DisposeNav", ex); }
        _navEntryReg = null;

        try { _authSub?.Dispose(); } catch (Exception ex) { DiagLog.SwallowOnce("ArenaBridge.DisposeAuthSub", ex); }
        _authSub = null;

        try { _runStateSub?.Dispose(); } catch (Exception ex) { DiagLog.SwallowOnce("ArenaBridge.DisposeRunSub", ex); }
        _runStateSub = null;

        Patcher?.UnpatchAll();
        Patcher = null;

        _activeQueue = null;
        _activeFetchInFlight = false;
        _abandonInFlight = false;
        _ticketInFlight = false;
        _launchInFlight = false;

        MainThreadDispatcher.Enqueue(DestroyAllUiAndRunnerOnMainThread);
    }

    public void OnUnload()
    {
        OnDisable();
        if (Instance == this) Instance = null;
    }

    // ── Harmony 补丁安装（100% 对齐 #5 真实签名与 compat_doctor Stage 4 0 告警）──

    private static void InstallPatches(SafeHarmonyPatcher patcher)
    {
        if (patcher == null) return;

        // 严格按已核验真实签名 Hook TheBazaar.UI.EndOfRun.EndOfRunSummaryController（单重载 0 参）
        Type eorSummaryType = GameInspector.FindTypeSafe("TheBazaar.UI.EndOfRun.EndOfRunSummaryController");
        if (eorSummaryType != null)
        {
            patcher.TryPatch(
                eorSummaryType,
                "OnLoadShowCards",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(ArenaAndReportBridgeModule), nameof(EndOfRunSummaryOnLoadShowCardsPostfix)),
                optional: true,
                label: "ArenaBridge.EndOfRunSummaryController.OnLoadShowCards");

            patcher.TryPatch(
                eorSummaryType,
                "OnDestroy",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(ArenaAndReportBridgeModule), nameof(EndOfRunSummaryOnDestroyPostfix)),
                optional: true,
                label: "ArenaBridge.EndOfRunSummaryController.OnDestroy");
        }
    }

    private static void EndOfRunSummaryOnLoadShowCardsPostfix(Component __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._enabled || __instance == null) return;
        inst.InvokeGuarded("EndOfRun.OnLoadShowCards", () =>
        {
            MainThreadDispatcher.Enqueue(() => inst.InvokeGuarded("EndOfRun.MountButtons", () =>
            {
                if (!inst._enabled || __instance == null) return;
                inst.MountEndOfRunActionBar(__instance);
            }));
        });
    }

    private static void EndOfRunSummaryOnDestroyPostfix(Component __instance)
    {
        var inst = Instance;
        if (inst == null) return;
        inst.InvokeGuarded("EndOfRun.OnDestroy", () =>
        {
            Transform destroyedParent = __instance != null ? __instance.transform : null;
            MainThreadDispatcher.Enqueue(() => inst.DestroyEndOfRunActionBar(destroyedParent));
        });
    }

    // ── 场景 / 鉴权 / 前台焦点事件响应 ────────────────────────────────────────

    private void OnAuthSucceeded(NameAuth.AuthSucceededEvent evt)
    {
        if (!_enabled) return;
        InvokeGuarded("Event.AuthSucceeded", () =>
        {
            MainThreadDispatcher.Enqueue(() =>
            {
                if (!_enabled) return;
                _arenaApiUnsupported = false;
                if (GameInspector.IsMainMenuSceneName(GameInspector.GetActiveSceneName()))
                {
                    TriggerActiveArenaCheck(force: true, fromModal: IsModalOpen());
                }
            });
        });
    }

    private void OnRunStateChanged(RunStateChangedModEvent evt)
    {
        if (!_enabled) return;
        if (ArenaBridgeCore.IsValidRunId(evt.RunId))
        {
            _lastObservedRunId = evt.RunId.Trim();
        }
    }

    private void OnActiveSceneChanged(Scene prev, Scene next)
    {
        if (!_enabled) return;
        InvokeGuarded("Scene.Changed", () =>
        {
            string nextName = next.name ?? string.Empty;
            bool inMainMenu = GameInspector.IsMainMenuSceneName(nextName);
            bool inEndOfRun = string.Equals(nextName, "EndOfRun", StringComparison.OrdinalIgnoreCase);

            if (!inEndOfRun)
            {
                DestroyEndOfRunActionBar();
            }

            if (inMainMenu)
            {
                ScheduleLobbyHeaderAttach();
                TriggerActiveArenaCheck(force: true, fromModal: IsModalOpen());
                RefreshBannerVisibility();
            }
            else
            {
                // 离开主大厅时立即收起顶部横幅与竞技场弹窗，并尝试捕获本局 runId
                CloseArenaModal();
                HideBanner();
                CaptureCurrentRunIdIfAvailable();
            }
        });
    }

    private void OnApplicationFocusGained()
    {
        if (!_enabled) return;
        InvokeGuarded("App.FocusGained", () =>
        {
            if (!GameInspector.IsMainMenuSceneName(GameInspector.GetActiveSceneName())) return;
            if (Time.unscaledTime - _lastActiveFetchAt < FocusPollCooldownSec) return;
            TriggerActiveArenaCheck(force: false, fromModal: IsModalOpen());
        });
    }

    private void OnRunnerTick()
    {
        if (!_enabled) return;

        // 1. 弹窗打开时监听 ESC 安全关闭（关闭态零开销）
        if (IsModalOpen() && WasEscapePressedThisFrame())
        {
            CloseArenaModal();
        }

        // 2. 轻量补挂主大厅快捷栏「⚔ 竞技场」按钮（仅主大厅内最多尝试 4 次即停止，零持续轮询）
        if (_lobbyHeaderAttachRetries > 0 && Time.unscaledTime >= _nextLobbyHeaderAttachAt)
        {
            _lobbyHeaderAttachRetries--;
            _nextLobbyHeaderAttachAt = Time.unscaledTime + 0.6f;
            if (TryAttachLobbyQuickButton())
            {
                _lobbyHeaderAttachRetries = 0;
            }
        }
    }

    // ── 主大厅轻量快捷按钮（复用 NativeMenuEmbedModule 主大厅栏，不额外 Hook 主菜单）──

    private void ScheduleLobbyHeaderAttach()
    {
        if (_lobbyHeaderBtnGo != null) return;
        _lobbyHeaderAttachRetries = 4;
        _nextLobbyHeaderAttachAt = Time.unscaledTime + 0.25f;
    }

    private bool TryAttachLobbyQuickButton()
    {
        if (!_enabled) return true;
        if (!GameInspector.IsMainMenuSceneName(GameInspector.GetActiveSceneName())) return true;
        if (_lobbyHeaderBtnGo != null) return true;

        var modeBar = GameObject.Find("BazaarNativeLobbyModeBar");
        if (modeBar == null) return false;
        Transform headerRow = modeBar.transform.Find("HeaderRow");
        if (headerRow == null) return false;

        Transform existing = headerRow.Find("QuickBtn_ArenaBridge");
        if (existing != null)
        {
            _lobbyHeaderBtnGo = existing.gameObject;
            return true;
        }

        TMP_FontAsset font = ResolveUiFont();
        var btnGo = new GameObject("QuickBtn_ArenaBridge", typeof(RectTransform), typeof(Image), typeof(Button));
        btnGo.transform.SetParent(headerRow, worldPositionStays: false);

        var le = btnGo.AddComponent<LayoutElement>();
        le.preferredWidth = 92f;
        le.preferredHeight = 22f;

        var img = btnGo.GetComponent<Image>();
        img.color = new Color(0.32f, 0.23f, 0.08f, 0.96f);

        var outline = btnGo.AddComponent<Outline>();
        outline.effectColor = new Color(0.93f, 0.78f, 0.34f, 0.65f);
        outline.effectDistance = new Vector2(0.8f, -0.8f);

        var txtGo = new GameObject("Txt", typeof(RectTransform));
        txtGo.transform.SetParent(btnGo.transform, worldPositionStays: false);
        NativeUguiFactory.StretchFill((RectTransform)txtGo.transform);

        var tmp = txtGo.AddComponent<TextMeshProUGUI>();
        if (font != null) tmp.font = font;
        tmp.text = "竞技场";
        tmp.fontSize = 12f;
        tmp.fontStyle = FontStyles.Bold;
        tmp.color = NativeUguiFactory.ColGold;
        tmp.alignment = TextAlignmentOptions.Center;
        tmp.raycastTarget = false;

        btnGo.GetComponent<Button>().onClick.AddListener(() =>
            InvokeGuarded("LobbyQuickBtn.Click", OpenArenaModalOnMainThread));

        _lobbyHeaderBtnGo = btnGo;
        return true;
    }

    // ── 异步查询 / 放弃 / 原生拉起 3D 竞技场 ─────────────────────────────────

    private void TriggerActiveArenaCheck(bool force, bool fromModal)
    {
        if (!_enabled) return;
        if (!force && (_activeFetchInFlight || Time.unscaledTime - _lastActiveFetchAt < ActivePollCooldownSec))
        {
            return;
        }

        CancellationToken ct = GetModuleToken();
        if (ct.IsCancellationRequested) return;

        _activeFetchInFlight = true;
        _lastActiveFetchAt = Time.unscaledTime;
        int seq = ++_activeFetchSeq;

        if (fromModal)
        {
            SetModalStatus("正在查询服务端 3D 竞技场队列…", isError: false);
            if (_modalRefreshBtn != null) _modalRefreshBtn.Button.interactable = false;
        }

        _ = Task.Run(async () =>
        {
            NameAuth.HttpJsonResponse resp = null;
            ArenaBridgeCore.ArenaActiveQueueSnapshot parsed = null;
            try
            {
                await NameAuth.EnsureAccountIdentityAsync(ct).ConfigureAwait(false);
                resp = await NameAuth.GetJsonAsync("/api/arena/active", ct).ConfigureAwait(false);
                if (resp != null && resp.Ok)
                {
                    parsed = ArenaBridgeCore.ParseActiveQueueResponse(resp.Body);
                }
            }
            catch (OperationCanceledException)
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (seq != _activeFetchSeq) return;
                    _activeFetchInFlight = false;
                    if (_modalRefreshBtn != null) _modalRefreshBtn.Button.interactable = true;
                });
                return;
            }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("ArenaBridge.FetchActive", ex);
            }

            MainThreadDispatcher.Enqueue(() => InvokeGuarded("Arena.ApplyActiveResult", () =>
            {
                if (!_enabled || ct.IsCancellationRequested) return;
                if (seq != _activeFetchSeq) return;

                _activeFetchInFlight = false;
                if (_modalRefreshBtn != null) _modalRefreshBtn.Button.interactable = true;

                if (resp != null && resp.Ok)
                {
                    _arenaApiUnsupported = false;
                    _lastQueueError = string.Empty;
                    _activeQueue = parsed ?? new ArenaBridgeCore.ArenaActiveQueueSnapshot();
                    if (fromModal)
                    {
                        SetModalStatus(
                            _activeQueue.HasActive
                                ? $"已同步 · 队列已就绪（{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}）"
                                : $"已同步 · 暂无待打 3D 队列（{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}）",
                            isError: false);
                    }
                }
                else if (resp != null && resp.StatusCode == 404)
                {
                    _arenaApiUnsupported = true;
                    _activeQueue = new ArenaBridgeCore.ArenaActiveQueueSnapshot();
                    _lastQueueError = "当前服务端暂未启用 3D 竞技场接口";
                    if (fromModal) SetModalStatus(_lastQueueError, isError: true);
                }
                else
                {
                    string err = resp != null
                        ? ArenaBridgeCore.FormatFriendlyHttpError(resp.StatusCode, resp.Body, resp.Error)
                        : "查询竞技场状态失败";
                    _lastQueueError = err;
                    if (fromModal) SetModalStatus("查询失败：" + err, isError: true);
                }

                RefreshBannerVisibility();
                if (IsModalOpen())
                {
                    RebuildArenaModalBody();
                }
            }));
        }, ct);
    }

    private void LaunchActiveArena3DOnMainThread()
    {
        if (!_enabled || _launchInFlight) return;
        var snap = _activeQueue;
        if (snap == null || !snap.HasActive)
        {
            ShowToast("当前没有待打的 3D 竞技场队列", isError: true);
            TriggerActiveArenaCheck(force: true, fromModal: IsModalOpen());
            return;
        }

        _launchInFlight = true;
        try
        {
            string hero = ArenaBridgeCore.NormalizeLaunchHero(snap.Hero);
            var req = new JObject
            {
                ["hero"] = hero,
                ["playMode"] = "Unranked",
            };

            object raw = GameDriver.DoStartRunPublic(req);
            JObject res = raw != null ? JObject.FromObject(raw) : null;

            bool ok = (bool?)res?["ok"] ?? false;
            bool alreadyInRun = (bool?)res?["alreadyInRun"] ?? false;
            bool needsMenuWait = (bool?)res?["needsMenuWait"] ?? false;
            bool heroRestricted = (bool?)res?["heroRestricted"] ?? false;

            // 若客户端本地 HeroManager 未解锁指定英雄，回退 Vanessa 发 POST /sessions（服务端 ArenaDuel 会按 SideA 阵容接管）
            if (!ok && heroRestricted && !string.Equals(hero, "Vanessa", StringComparison.OrdinalIgnoreCase))
            {
                var fallbackReq = new JObject
                {
                    ["hero"] = "Vanessa",
                    ["playMode"] = "Unranked",
                };
                object rawFallback = GameDriver.DoStartRunPublic(fallbackReq);
                res = rawFallback != null ? JObject.FromObject(rawFallback) : null;
                ok = (bool?)res?["ok"] ?? false;
                alreadyInRun = (bool?)res?["alreadyInRun"] ?? false;
                needsMenuWait = (bool?)res?["needsMenuWait"] ?? false;
            }

            if (alreadyInRun)
            {
                string msg = "当前已在对局中，请先返回主大厅再进入 3D 竞技场";
                SetModalStatus(msg, isError: true);
                ShowToast(msg, isError: true);
                return;
            }

            if (needsMenuWait)
            {
                string msg = "正在切换主大厅场景，请稍候片刻再次点击进入 3D 战场";
                SetModalStatus(msg, isError: false);
                ShowToast(msg, isError: false);
                return;
            }

            if (!ok)
            {
                string err = (string)res?["error"] ?? "拉起 3D 对局失败，请稍后重试";
                string msg = "进入 3D 战场失败：" + ArenaBridgeCore.Truncate(err, 48);
                SetModalStatus(msg, isError: true);
                ShowToast(msg, isError: true);
                return;
            }

            CloseArenaModal();
            HideBanner();
            ShowToast("正在进入 3D 竞技场战场（原存档已保护）…", isError: false);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("ArenaBridge.Launch3D", ex);
            ShowToast("拉起 3D 战场异常：" + ArenaBridgeCore.Truncate(ex.Message, 48), isError: true);
        }
        finally
        {
            _launchInFlight = false;
        }
    }

    private void AbandonActiveArenaAsync()
    {
        if (!_enabled || _abandonInFlight) return;
        CancellationToken ct = GetModuleToken();
        if (ct.IsCancellationRequested) return;

        _abandonInFlight = true;
        SetModalStatus("正在放弃竞技场 3D 队列…", isError: false);
        if (_bannerAbandonBtn != null) _bannerAbandonBtn.Button.interactable = false;
        if (_bannerPlayBtn != null) _bannerPlayBtn.Button.interactable = false;

        _ = Task.Run(async () =>
        {
            NameAuth.HttpJsonResponse resp = null;
            try
            {
                await NameAuth.EnsureAccountIdentityAsync(ct).ConfigureAwait(false);
                resp = await NameAuth.DeleteJsonAsync("/api/arena/active", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    _abandonInFlight = false;
                    if (_bannerAbandonBtn != null) _bannerAbandonBtn.Button.interactable = true;
                    if (_bannerPlayBtn != null) _bannerPlayBtn.Button.interactable = true;
                });
                return;
            }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("ArenaBridge.AbandonActive", ex);
            }

            MainThreadDispatcher.Enqueue(() => InvokeGuarded("Arena.ApplyAbandonResult", () =>
            {
                if (!_enabled || ct.IsCancellationRequested) return;
                _abandonInFlight = false;
                if (_bannerAbandonBtn != null) _bannerAbandonBtn.Button.interactable = true;
                if (_bannerPlayBtn != null) _bannerPlayBtn.Button.interactable = true;

                if (resp != null && (resp.Ok || resp.StatusCode == 404))
                {
                    _activeQueue = new ArenaBridgeCore.ArenaActiveQueueSnapshot();
                    _lastQueueError = string.Empty;
                    HideBanner();
                    SetModalStatus("已放弃 3D 竞技场队列（原普通/排位存档不受影响）", isError: false);
                    ShowToast("已放弃竞技场 3D 队列，原普通/排位存档完好保留");
                    if (IsModalOpen())
                    {
                        RebuildArenaModalBody();
                    }
                }
                else
                {
                    string err = resp != null
                        ? ArenaBridgeCore.FormatFriendlyHttpError(resp.StatusCode, resp.Body, resp.Error)
                        : "网络异常";
                    SetModalStatus("放弃队列失败：" + err, isError: true);
                    ShowToast("放弃竞技场队列失败：" + err, isError: true);
                }
            }));
        }, ct);
    }

    // ── 免登打开浏览器（复用 /api/planner/web-ticket 一次性票据）──────────────

    private void OpenWebPlannerTabAsync(
        string tab,
        string explicitRunId = null,
        string explicitFromRunId = null,
        bool resolveLatestRunIfMissing = false,
        Action<string, bool> statusCallback = null)
    {
        if (!_enabled) return;
        if (_ticketInFlight)
        {
            ShowToast("正在申请免登链接，请稍候…");
            return;
        }

        CancellationToken ct = GetModuleToken();
        if (ct.IsCancellationRequested) return;

        _ticketInFlight = true;
        string friendlyName = string.Equals(tab, "reports", StringComparison.OrdinalIgnoreCase)
            ? "复盘书"
            : "竞技场工作台";
        statusCallback?.Invoke($"正在申请免登票据并打开{friendlyName}…", false);

        _ = Task.Run(async () =>
        {
            string url = null;
            string error = null;
            try
            {
                await NameAuth.EnsureAccountIdentityAsync(ct).ConfigureAwait(false);

                string runId = explicitRunId;
                string fromRunId = explicitFromRunId;

                // 结算页兜底：若本地未能读出服务端 runId，异步查一次 /api/runs/reports/mine?limit=1 取最近一局
                if (resolveLatestRunIfMissing
                    && !ArenaBridgeCore.IsValidRunId(runId)
                    && !ArenaBridgeCore.IsValidRunId(fromRunId))
                {
                    var latestResp = await NameAuth.GetJsonAsync("/api/runs/reports/mine?limit=1", ct).ConfigureAwait(false);
                    if (latestResp != null && latestResp.Ok)
                    {
                        string latestId = ArenaBridgeCore.ParseLatestReportRunId(latestResp.Body);
                        if (ArenaBridgeCore.IsValidRunId(latestId))
                        {
                            if (string.Equals(tab, "reports", StringComparison.OrdinalIgnoreCase))
                                runId = latestId;
                            else
                                fromRunId = latestId;
                        }
                    }
                }

                var resp = await NameAuth.PostJsonAsync("/api/planner/web-ticket", new { }, ct).ConfigureAwait(false);
                if (resp != null && resp.Ok && ArenaBridgeCore.TryParseWebTicketResponse(resp.Body, out string path, out string ticket))
                {
                    if (!ArenaBridgeCore.TryBuildPlannerTicketUrl(
                        NameAuth.GetServerBaseUrl(),
                        path,
                        ticket,
                        tab,
                        runId,
                        fromRunId,
                        out url,
                        out error))
                    {
                        url = null;
                    }
                }
                else
                {
                    error = resp != null
                        ? ArenaBridgeCore.FormatFriendlyHttpError(resp.StatusCode, resp.Body, resp.Error)
                        : "无法获取免登票据";
                }
            }
            catch (OperationCanceledException)
            {
                MainThreadDispatcher.Enqueue(() => _ticketInFlight = false);
                return;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                DiagLog.SwallowOnce("ArenaBridge.OpenWebTicket", ex);
            }

            MainThreadDispatcher.Enqueue(() => InvokeGuarded("Arena.OpenBrowser", () =>
            {
                _ticketInFlight = false;
                if (!_enabled || ct.IsCancellationRequested) return;

                string openErr = string.Empty;
                if (!string.IsNullOrEmpty(url) && TryOpenBrowserUrl(url, out openErr))
                {
                    string okMsg = $"已在浏览器免登打开{friendlyName}（一次性链接 2 分钟内有效）";
                    statusCallback?.Invoke(okMsg, false);
                    ShowToast($"已在浏览器打开{friendlyName}");
                }
                else
                {
                    string reason = !string.IsNullOrEmpty(error) ? error : (string.IsNullOrEmpty(openErr) ? "地址无效" : openErr);
                    string failMsg = $"打开{friendlyName}失败：{ArenaBridgeCore.Truncate(reason, 48)}";
                    statusCallback?.Invoke(failMsg, true);
                    ShowToast(failMsg, isError: true);
                }
            }));
        }, ct);
    }

    private static bool TryOpenBrowserUrl(string url, out string error)
    {
        error = string.Empty;
        if (!ArenaBridgeCore.IsValidHttpUrl(url))
        {
            error = "仅允许打开 http / https 地址";
            return false;
        }

        try
        {
            Application.OpenURL(url);
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[ArenaBridge] Application.OpenURL 失败，改用系统默认浏览器: " + ex.Message);
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
            {
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            BazaarLauncherPlugin.Log?.LogWarning("[ArenaBridge] 系统默认浏览器启动失败: " + ex.Message);
            return false;
        }
    }

    // ── UI 1：主大厅顶部活跃 3D 队列暗金条幅 ──────────────────────────────────

    private void EnsureBannerBuilt()
    {
        if (_bannerRootGo != null) return;
        var ui = EnsureUiFactory();
        EnsureRunnerInstalled();

        _bannerCanvas = ui.CreateOverlayCanvas("BazaarArenaActiveBannerCanvas", _runnerGo.transform, sortingOrder: 430);
        var card = ui.CreateBox(
            "ArenaQueueBanner",
            _bannerCanvas.transform,
            new Color(0.08f, 0.06f, 0.11f, 0.94f),
            rounded: true,
            raycastTarget: true);
        ui.AddOutlineOverlay(card.transform, NativeUguiFactory.ColGold);

        var rt = (RectTransform)card.transform;
        rt.anchorMin = new Vector2(0.5f, 1f);
        rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(-72f, -12f);
        rt.sizeDelta = new Vector2(760f, 44f);

        var hlg = card.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(14, 10, 6, 6);
        hlg.spacing = 8f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = false;

        _bannerText = ui.CreateText(
            "BannerText",
            card.transform,
            "竞技场 3D 队列已就绪",
            13.5f,
            NativeUguiFactory.ColGold,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineLeft,
            wrap: false,
            raycastTarget: false);
        _bannerText.textWrappingMode = TextWrappingModes.NoWrap;
        _bannerText.overflowMode = TextOverflowModes.Ellipsis;
        NativeUguiFactory.SetLayout(_bannerText.gameObject, minW: 160f, flexW: 1f, minH: 28f, prefH: 28f);

        _bannerPlayBtn = ui.CreateButton(
            "PlayBtn",
            card.transform,
            "立即开打",
            13f,
            NativeUguiFactory.ColGoldBtn,
            NativeUguiFactory.ColGoldBtnHover,
            Color.white,
            () => InvokeGuarded("Banner.Play3D", LaunchActiveArena3DOnMainThread),
            borderColor: NativeUguiFactory.ColGold,
            fontStyle: FontStyles.Bold,
            padH: 8,
            padV: 2);
        NativeUguiFactory.SetLayout(_bannerPlayBtn.Root, minW: 84f, prefW: 86f, minH: 30f, prefH: 30f);

        var detailBtn = ui.CreateButton(
            "DetailBtn",
            card.transform,
            "详情",
            12.5f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => InvokeGuarded("Banner.Detail", OpenArenaModalOnMainThread),
            borderColor: NativeUguiFactory.ColGoldDim,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(detailBtn.Root, minW: 50f, prefW: 52f, minH: 30f, prefH: 30f);

        _bannerAbandonBtn = ui.CreateButton(
            "AbandonBtn",
            card.transform,
            "放弃",
            12.5f,
            NativeUguiFactory.ColDangerBg,
            new Color(0.50f, 0.16f, 0.18f, 1f),
            NativeUguiFactory.ColErrorText,
            () => InvokeGuarded("Banner.Abandon", AbandonActiveArenaAsync),
            borderColor: NativeUguiFactory.ColDangerBorder,
            padH: 6,
            padV: 2);
        NativeUguiFactory.SetLayout(_bannerAbandonBtn.Root, minW: 50f, prefW: 52f, minH: 30f, prefH: 30f);

        _bannerRootGo = card;
        _bannerRootGo.SetActive(false);
    }

    private void RefreshBannerVisibility()
    {
        bool inMainMenu = _enabled && GameInspector.IsMainMenuSceneName(GameInspector.GetActiveSceneName());
        bool shouldShow = inMainMenu
            && _activeQueue != null
            && _activeQueue.HasActive
            && !IsModalOpen();

        if (!shouldShow)
        {
            HideBanner();
            return;
        }

        EnsureBannerBuilt();
        _ui?.RefreshNativeAssetsIfNeeded();

        if (_bannerText != null)
        {
            _bannerText.text = ArenaBridgeCore.FormatLobbyBannerText(_activeQueue);
        }
        if (_bannerRootGo != null && !_bannerRootGo.activeSelf)
        {
            _bannerRootGo.SetActive(true);
        }
        if (_bannerCanvas != null && !_bannerCanvas.enabled)
        {
            _bannerCanvas.enabled = true;
        }
    }

    private void HideBanner()
    {
        if (_bannerRootGo != null && _bannerRootGo.activeSelf)
        {
            _bannerRootGo.SetActive(false);
        }
    }

    // ── UI 2：主大厅极简巴扎暗金「⚔ 竞技场」轻量面板 ─────────────────────────

    private bool IsModalOpen() => _modalRootGo != null && _modalRootGo.activeSelf;

    internal void OpenArenaModalOnMainThread()
    {
        if (!_enabled) return;
        CustomGameplayUI.Instance?.ClosePanel();
        EnsureArenaModalBuilt();
        _ui?.RefreshNativeAssetsIfNeeded();

        _modalRootGo.SetActive(true);
        if (_modalCanvas != null) _modalCanvas.enabled = true;
        HideBanner();
        RebuildArenaModalBody();
        TriggerActiveArenaCheck(force: true, fromModal: true);
    }

    private void CloseArenaModal()
    {
        if (_modalRootGo == null || !_modalRootGo.activeSelf) return;
        try
        {
            var es = EventSystem.current;
            if (es != null
                && es.currentSelectedGameObject != null
                && es.currentSelectedGameObject.transform.IsChildOf(_modalRootGo.transform))
            {
                es.SetSelectedGameObject(null);
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("ArenaBridge.ClearEventSelection", ex);
        }

        _modalRootGo.SetActive(false);
        RefreshBannerVisibility();
    }

    private void EnsureArenaModalBuilt()
    {
        if (_modalRootGo != null) return;
        var ui = EnsureUiFactory();
        EnsureRunnerInstalled();

        _modalCanvas = ui.CreateOverlayCanvas("BazaarArenaModalCanvas", _runnerGo.transform, sortingOrder: 525);
        _modalRootGo = new GameObject("ArenaModalRoot", typeof(RectTransform));
        _modalRootGo.transform.SetParent(_modalCanvas.transform, worldPositionStays: false);
        NativeUguiFactory.StretchFill((RectTransform)_modalRootGo.transform);

        var backdrop = ui.CreateBox("Backdrop", _modalRootGo.transform, NativeUguiFactory.ColBackdrop, rounded: false, raycastTarget: true);
        NativeUguiFactory.StretchFill((RectTransform)backdrop.transform);
        var backdropBtn = backdrop.AddComponent<Button>();
        backdropBtn.transition = Selectable.Transition.None;
        backdropBtn.onClick.AddListener(() => InvokeGuarded("Modal.BackdropClose", CloseArenaModal));

        var win = ui.CreateCard(
            "ArenaModalWindow",
            _modalRootGo.transform,
            NativeUguiFactory.ColPanelBg,
            NativeUguiFactory.ColGold,
            padH: 18,
            padV: 14,
            spacing: 10f);
        var winRt = (RectTransform)win.transform;
        winRt.anchorMin = new Vector2(0.5f, 0.5f);
        winRt.anchorMax = new Vector2(0.5f, 0.5f);
        winRt.pivot = new Vector2(0.5f, 0.5f);
        winRt.sizeDelta = new Vector2(680f, 480f);

        // 标题行
        var header = ui.CreateHorizontalRow("Header", win.transform, spacing: 8f);
        var title = ui.CreateText(
            "Title",
            header.transform,
            "3D 竞技场与离线复盘书",
            18f,
            NativeUguiFactory.ColGold,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineLeft,
            wrap: false);
        NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 32f);

        _modalRefreshBtn = ui.CreateButton(
            "RefreshBtn",
            header.transform,
            "刷新",
            13f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => InvokeGuarded("Modal.Refresh", () => TriggerActiveArenaCheck(force: true, fromModal: true)),
            borderColor: NativeUguiFactory.ColGoldDim,
            padH: 8,
            padV: 2);
        NativeUguiFactory.SetLayout(_modalRefreshBtn.Root, minW: 70f, prefW: 72f, minH: 30f, prefH: 30f);

        var closeBtn = ui.CreateButton(
            "CloseBtn",
            header.transform,
            "× 关闭",
            13f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => InvokeGuarded("Modal.CloseBtn", CloseArenaModal),
            borderColor: NativeUguiFactory.ColGoldDim,
            padH: 8,
            padV: 2);
        NativeUguiFactory.SetLayout(closeBtn.Root, minW: 78f, prefW: 80f, minH: 30f, prefH: 30f);

        // 状态行
        _modalStatusLabel = ui.CreateText(
            "Status",
            win.transform,
            "",
            12.5f,
            NativeUguiFactory.ColMuted,
            FontStyles.Normal,
            TextAlignmentOptions.MidlineLeft,
            wrap: true);
        NativeUguiFactory.SetLayout(_modalStatusLabel.gameObject, minH: 18f);

        // 主体滚动区
        var scroll = ui.CreateScrollView("BodyScroll", win.transform);
        NativeUguiFactory.SetLayout(scroll.Root, flexH: 1f, minH: 240f);
        _modalScrollRect = scroll.ScrollRect;
        _modalBodyContent = scroll.Content;

        // 底部安全承诺提示
        var foot = ui.CreateText(
            "FooterHint",
            win.transform,
            "三禁隔离：3D 竞技场不计生涯胜负、不入排行榜、不污染幽灵池；打完或放弃后原有普通/排位对局完好保留。",
            11.8f,
            NativeUguiFactory.ColMuted,
            FontStyles.Normal,
            TextAlignmentOptions.MidlineLeft,
            wrap: true);
        NativeUguiFactory.SetLayout(foot.gameObject, minH: 18f);

        _modalRootGo.SetActive(false);
    }

    private void SetModalStatus(string msg, bool isError)
    {
        _modalStatusText = msg ?? string.Empty;
        _modalStatusIsError = isError;
        if (_modalStatusLabel != null)
        {
            _modalStatusLabel.text = _modalStatusText;
            _modalStatusLabel.color = isError ? NativeUguiFactory.ColErrorText : NativeUguiFactory.ColMuted;
        }
    }

    private void RebuildArenaModalBody()
    {
        if (_modalBodyContent == null) return;
        var ui = EnsureUiFactory();
        ClearChildren(_modalBodyContent);

        if (_modalStatusLabel != null)
        {
            _modalStatusLabel.text = _modalStatusText;
            _modalStatusLabel.color = _modalStatusIsError ? NativeUguiFactory.ColErrorText : NativeUguiFactory.ColMuted;
        }

        var snap = _activeQueue;
        bool hasQueue = snap != null && snap.HasActive;

        // ── 卡片 1：当前 3D 竞技场队列状态 ─────────────────────────────────
        var queueCard = ui.CreateCard(
            "QueueCard",
            _modalBodyContent,
            NativeUguiFactory.ColCardBg,
            hasQueue ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim,
            padH: 14,
            padV: 12,
            spacing: 8f);

        if (hasQueue)
        {
            int total = Math.Max(1, snap.TotalRounds);
            int curRoundDisplay = Math.Min(snap.RoundIndex + 1, total);
            string heroZh = ArenaBridgeCore.FormatHeroZh(snap.Hero);

            var badge = ui.CreateText(
                "QueueBadge",
                queueCard.transform,
                $"3D 竞技场队列已装载（共 {total} 场 · 原档已保护）",
                15f,
                NativeUguiFactory.ColEmeraldText,
                FontStyles.Bold,
                TextAlignmentOptions.MidlineLeft,
                wrap: true);
            NativeUguiFactory.SetLayout(badge.gameObject, minH: 22f);

            string recordPart = (snap.Wins > 0 || snap.Losses > 0)
                ? $"  ·  当前战绩：{snap.Wins} 胜 {snap.Losses} 负"
                : string.Empty;
            string cleanSideA = ArenaBridgeCore.SanitizeDisplayText(snap.SideAName);
            string sideAPart = !string.IsNullOrWhiteSpace(cleanSideA)
                ? $"（{ArenaBridgeCore.Truncate(cleanSideA, 16)}）"
                : string.Empty;

            var meta = ui.CreateText(
                "QueueMeta",
                queueCard.transform,
                $"出战英雄：{heroZh}{sideAPart}  ·  当前轮次：第 {curRoundDisplay} / {total} 场{recordPart}",
                13.5f,
                NativeUguiFactory.ColCream,
                FontStyles.Normal,
                TextAlignmentOptions.MidlineLeft,
                wrap: true);
            NativeUguiFactory.SetLayout(meta.gameObject, minH: 20f);

            // 对手轮次列表
            if (snap.Opponents.Count > 0)
            {
                var oppBox = ui.CreateCard(
                    "OpponentList",
                    queueCard.transform,
                    NativeUguiFactory.ColSubCardBg,
                    new Color(0.42f, 0.36f, 0.20f, 0.55f),
                    padH: 10,
                    padV: 8,
                    spacing: 4f);

                for (int i = 0; i < snap.Opponents.Count; i++)
                {
                    var opp = snap.Opponents[i];
                    string prefix = opp.IsCurrent ? "> " : (opp.Completed ? "[完] " : "- ");
                    string oppHeroZh = string.IsNullOrWhiteSpace(opp.Hero) ? string.Empty : $"（{ArenaBridgeCore.FormatHeroZh(opp.Hero)}）";
                    string dayTag = opp.Day > 0 ? $" · Day {opp.Day}" : string.Empty;
                    string cleanOppName = ArenaBridgeCore.CleanOpponentDisplayName(opp.Name);
                    if (string.IsNullOrWhiteSpace(cleanOppName)) cleanOppName = $"对手 {i + 1}";
                    Color rowColor = opp.IsCurrent
                        ? NativeUguiFactory.ColGold
                        : (opp.Completed ? NativeUguiFactory.ColMuted : NativeUguiFactory.ColCream);

                    var line = ui.CreateText(
                        "Opp_" + i,
                        oppBox.transform,
                        $"{prefix}第 {i + 1} 场：{ArenaBridgeCore.Truncate(cleanOppName, 24)}{oppHeroZh}{dayTag}",
                        12.8f,
                        rowColor,
                        opp.IsCurrent ? FontStyles.Bold : FontStyles.Normal,
                        TextAlignmentOptions.MidlineLeft,
                        wrap: false);
                    NativeUguiFactory.SetLayout(line.gameObject, minH: 20f);
                }
            }
            else if (!string.IsNullOrWhiteSpace(snap.CurrentOpponentName))
            {
                string oppHeroZh = string.IsNullOrWhiteSpace(snap.CurrentOpponentHero)
                    ? string.Empty
                    : $"（{ArenaBridgeCore.FormatHeroZh(snap.CurrentOpponentHero)}）";
                string cleanCurOpp = ArenaBridgeCore.CleanOpponentDisplayName(snap.CurrentOpponentName);
                var oppLine = ui.CreateText(
                    "CurOpp",
                    queueCard.transform,
                    $"下一场对手：{ArenaBridgeCore.Truncate(cleanCurOpp, 28)}{oppHeroZh}",
                    13f,
                    NativeUguiFactory.ColGold,
                    FontStyles.Bold,
                    TextAlignmentOptions.MidlineLeft,
                    wrap: true);
                NativeUguiFactory.SetLayout(oppLine.gameObject, minH: 20f);
            }

            // 突出操作行：「立即进入 3D 战场」 + 「放弃队列」
            var actRow = ui.CreateHorizontalRow("QueueActions", queueCard.transform, spacing: 10f);
            var enterBtn = ui.CreateButton(
                "Enter3DBtn",
                actRow.transform,
                "立即进入 3D 战场",
                14.5f,
                NativeUguiFactory.ColGoldBtn,
                NativeUguiFactory.ColGoldBtnHover,
                Color.white,
                () => InvokeGuarded("Modal.Enter3D", LaunchActiveArena3DOnMainThread),
                borderColor: NativeUguiFactory.ColGold,
                fontStyle: FontStyles.Bold,
                padH: 14,
                padV: 4);
            NativeUguiFactory.SetLayout(enterBtn.Root, minW: 210f, flexW: 1f, minH: 38f, prefH: 38f);

            var abandonBtn = ui.CreateButton(
                "AbandonQueueBtn",
                actRow.transform,
                _abandonInFlight ? "正在放弃…" : "放弃队列",
                13.5f,
                NativeUguiFactory.ColDangerBg,
                new Color(0.50f, 0.16f, 0.18f, 1f),
                NativeUguiFactory.ColErrorText,
                () => InvokeGuarded("Modal.AbandonQueue", AbandonActiveArenaAsync),
                borderColor: NativeUguiFactory.ColDangerBorder,
                fontStyle: FontStyles.Normal,
                padH: 12,
                padV: 4);
            abandonBtn.Button.interactable = !_abandonInFlight;
            NativeUguiFactory.SetLayout(abandonBtn.Root, minW: 110f, prefW: 120f, minH: 38f, prefH: 38f);
        }
        else
        {
            string headText = _activeFetchInFlight && snap == null
                ? "正在读取服务端 3D 竞技场队列…"
                : (_arenaApiUnsupported ? "服务端暂未启用 3D 竞技场接口" : "当前没有待打的 3D 竞技场队列");
            var emptyTitle = ui.CreateText(
                "EmptyTitle",
                queueCard.transform,
                headText,
                14.5f,
                _arenaApiUnsupported ? NativeUguiFactory.ColErrorText : NativeUguiFactory.ColCream,
                FontStyles.Bold,
                TextAlignmentOptions.MidlineLeft,
                wrap: true);
            NativeUguiFactory.SetLayout(emptyTitle.gameObject, minH: 22f);

            var emptyDesc = ui.CreateText(
                "EmptyDesc",
                queueCard.transform,
                "在「竞技场工作台」中从历史对局、编排方案或 BZR1 分享码挑选我方与 1~10 套敌方阵容，可一键秒算 100 场胜率与伤害/防御曲线，或装载进游戏原生 3D 战场连播真打。",
                12.5f,
                NativeUguiFactory.ColMuted,
                FontStyles.Normal,
                TextAlignmentOptions.TopLeft,
                wrap: true);
            NativeUguiFactory.SetLayout(emptyDesc.gameObject, minH: 36f);

            if (!string.IsNullOrEmpty(_lastQueueError) && !_arenaApiUnsupported)
            {
                var errTxt = ui.CreateText(
                    "QueueErr",
                    queueCard.transform,
                    "最近一次查询提示：" + _lastQueueError,
                    12f,
                    NativeUguiFactory.ColErrorText,
                    FontStyles.Normal,
                    TextAlignmentOptions.MidlineLeft,
                    wrap: true);
                NativeUguiFactory.SetLayout(errTxt.gameObject, minH: 18f);
            }
        }

        // ── 卡片 2：免登直达网页工作台与历史复盘书 ─────────────────────────
        var webCard = ui.CreateCard(
            "WebBridgeCard",
            _modalBodyContent,
            NativeUguiFactory.ColSubCardBg,
            NativeUguiFactory.ColGoldDim,
            padH: 14,
            padV: 12,
            spacing: 8f);

        var webTitle = ui.CreateText(
            "WebTitle",
            webCard.transform,
            "网页工作台与离线复盘（自动免登打开浏览器）",
            14f,
            NativeUguiFactory.ColGold,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineLeft,
            wrap: false);
        NativeUguiFactory.SetLayout(webTitle.gameObject, minH: 22f);

        bool highlightWorkbench = !hasQueue;
        var workbenchBtn = ui.CreateButton(
            "OpenArenaWorkbenchBtn",
            webCard.transform,
            "打开竞技场工作台（编排/选阵/100场秒算）",
            13.8f,
            highlightWorkbench ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
            highlightWorkbench ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover,
            highlightWorkbench ? Color.white : NativeUguiFactory.ColCream,
            () => InvokeGuarded("Modal.OpenWorkbench", () =>
                OpenWebPlannerTabAsync("arena", statusCallback: SetModalStatus)),
            borderColor: highlightWorkbench ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim,
            fontStyle: highlightWorkbench ? FontStyles.Bold : FontStyles.Normal,
            padH: 12,
            padV: 4);
        NativeUguiFactory.SetLayout(workbenchBtn.Root, minW: 320f, minH: 38f, prefH: 38f);

        var reportsBtn = ui.CreateButton(
            "OpenReportsBtn",
            webCard.transform,
            "打开历史复盘书（每日盘面 / 因果拓扑 / 单文件离线导出）",
            13.2f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            () => InvokeGuarded("Modal.OpenReports", () =>
                OpenWebPlannerTabAsync("reports", statusCallback: SetModalStatus)),
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Normal,
            padH: 12,
            padV: 4);
        NativeUguiFactory.SetLayout(reportsBtn.Root, minW: 320f, minH: 34f, prefH: 34f);

        if (_modalBodyContent is RectTransform contentRt)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(contentRt);
        }
        if (_modalScrollRect != null)
        {
            _modalScrollRect.verticalNormalizedPosition = 1f;
        }
    }

    // ── UI 3：结算页（EndOfRunSummaryController）底部低调暗金按钮条 ────────────

    private void MountEndOfRunActionBar(Component summaryController)
    {
        if (!_enabled || summaryController == null) return;

        // 跳过原生调试模式（debugMode 字段仅在开发调试时为 true）
        if (GameInspector.GetMember(summaryController, "debugMode") is bool isDebug && isDebug)
        {
            return;
        }

        DestroyEndOfRunActionBar();

        _endOfRunCapturedId = CaptureCurrentRunIdIfAvailable();
        bool isArenaRun = ArenaBridgeCore.IsArenaRunId(_endOfRunCapturedId);

        var ui = EnsureUiFactory();
        ui.RefreshNativeAssetsIfNeeded();

        // 挂在 summaryController.transform 下：切换至其他结算子页时自动随父节点隐藏，离开结算场景或 OnDisable 时彻底销毁
        var canvas = ui.CreateOverlayCanvas("BazaarEndOfRunReportBarCanvas", summaryController.transform, sortingOrder: 440);
        _endOfRunBarGo = canvas.gameObject;

        var bar = ui.CreateBox(
            "EndOfRunBridgeBar",
            canvas.transform,
            new Color(0.08f, 0.07f, 0.11f, 0.88f),
            rounded: true,
            raycastTarget: true);
        ui.AddOutlineOverlay(bar.transform, NativeUguiFactory.ColGoldDim);

        var barRt = (RectTransform)bar.transform;
        barRt.anchorMin = new Vector2(0f, 0f);
        barRt.anchorMax = new Vector2(0f, 0f);
        barRt.pivot = new Vector2(0f, 0f);
        barRt.anchoredPosition = new Vector2(30f, 46f);

        var hlg = bar.AddComponent<HorizontalLayoutGroup>();
        hlg.padding = new RectOffset(10, 10, 6, 6);
        hlg.spacing = 8f;
        hlg.childAlignment = TextAnchor.MiddleLeft;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = false;

        var csf = bar.AddComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        string capturedRunId = _endOfRunCapturedId;

        if (!isArenaRun)
        {
            var reportBtn = ui.CreateButton(
                "ViewRunReportBtn",
                bar.transform,
                "查看本局复盘书",
                13.5f,
                NativeUguiFactory.ColGoldBtn,
                NativeUguiFactory.ColGoldBtnHover,
                Color.white,
                () => InvokeGuarded("EndOfRun.ViewReport", () =>
                    OpenWebPlannerTabAsync(
                        tab: "reports",
                        explicitRunId: capturedRunId,
                        resolveLatestRunIfMissing: true,
                        statusCallback: SetEndOfRunStatus)),
                borderColor: NativeUguiFactory.ColGold,
                fontStyle: FontStyles.Bold,
                padH: 12,
                padV: 3);
            NativeUguiFactory.SetLayout(reportBtn.Root, minW: 142f, prefW: 148f, minH: 34f, prefH: 34f);

            var arenaBtn = ui.CreateButton(
                "SendToArenaBtn",
                bar.transform,
                "送入竞技场",
                13.5f,
                NativeUguiFactory.ColBtnNormal,
                NativeUguiFactory.ColBtnHover,
                NativeUguiFactory.ColCream,
                () => InvokeGuarded("EndOfRun.SendToArena", () =>
                    OpenWebPlannerTabAsync(
                        tab: "arena",
                        explicitFromRunId: capturedRunId,
                        resolveLatestRunIfMissing: true,
                        statusCallback: SetEndOfRunStatus)),
                borderColor: NativeUguiFactory.ColGoldDim,
                fontStyle: FontStyles.Normal,
                padH: 12,
                padV: 3);
            NativeUguiFactory.SetLayout(arenaBtn.Root, minW: 116f, prefW: 120f, minH: 34f, prefH: 34f);
        }
        else
        {
            var backArenaBtn = ui.CreateButton(
                "BackToArenaWorkbenchBtn",
                bar.transform,
                "返回竞技场工作台",
                13.5f,
                NativeUguiFactory.ColGoldBtn,
                NativeUguiFactory.ColGoldBtnHover,
                Color.white,
                () => InvokeGuarded("EndOfRun.BackToArena", () =>
                    OpenWebPlannerTabAsync(tab: "arena", statusCallback: SetEndOfRunStatus)),
                borderColor: NativeUguiFactory.ColGold,
                fontStyle: FontStyles.Bold,
                padH: 12,
                padV: 3);
            NativeUguiFactory.SetLayout(backArenaBtn.Root, minW: 152f, prefW: 160f, minH: 34f, prefH: 34f);

            var historyReportsBtn = ui.CreateButton(
                "OpenHistoryReportsBtn",
                bar.transform,
                "历史复盘书",
                13f,
                NativeUguiFactory.ColBtnNormal,
                NativeUguiFactory.ColBtnHover,
                NativeUguiFactory.ColCream,
                () => InvokeGuarded("EndOfRun.HistoryReports", () =>
                    OpenWebPlannerTabAsync(tab: "reports", statusCallback: SetEndOfRunStatus)),
                borderColor: NativeUguiFactory.ColGoldDim,
                padH: 10,
                padV: 3);
            NativeUguiFactory.SetLayout(historyReportsBtn.Root, minW: 110f, prefW: 116f, minH: 34f, prefH: 34f);
        }

        _endOfRunStatusLabel = ui.CreateText(
            "EndOfRunStatus",
            bar.transform,
            "",
            12f,
            NativeUguiFactory.ColMuted,
            FontStyles.Normal,
            TextAlignmentOptions.MidlineLeft,
            wrap: false);
        NativeUguiFactory.SetLayout(_endOfRunStatusLabel.gameObject, minW: 0f, prefW: 220f, minH: 24f);
        _endOfRunStatusLabel.gameObject.SetActive(false);

        LayoutRebuilder.ForceRebuildLayoutImmediate(barRt);
    }

    private void SetEndOfRunStatus(string msg, bool isError)
    {
        if (_endOfRunStatusLabel == null) return;
        bool hasText = !string.IsNullOrWhiteSpace(msg);
        _endOfRunStatusLabel.gameObject.SetActive(hasText);
        if (hasText)
        {
            _endOfRunStatusLabel.text = ArenaBridgeCore.Truncate(msg, 32);
            _endOfRunStatusLabel.color = isError ? NativeUguiFactory.ColErrorText : NativeUguiFactory.ColGold;
            if (_endOfRunStatusLabel.transform.parent is RectTransform prt)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
            }
        }
    }

    private void DestroyEndOfRunActionBar(Transform onlyIfParentMatches = null)
    {
        if (_endOfRunBarGo != null)
        {
            if (onlyIfParentMatches != null
                && _endOfRunBarGo.transform.parent != null
                && _endOfRunBarGo.transform.parent != onlyIfParentMatches)
            {
                return;
            }
            UnityEngine.Object.Destroy(_endOfRunBarGo);
            _endOfRunBarGo = null;
        }
        _endOfRunStatusLabel = null;
        _endOfRunCapturedId = string.Empty;
    }

    // ── 通用主线程托管辅助与彻底资源回收 ──────────────────────────────────────

    private void EnsureRunnerInstalled()
    {
        if (_runnerGo != null && _runner != null) return;
        _runnerGo = new GameObject("BazaarArenaReportBridgeRoot");
        UnityEngine.Object.DontDestroyOnLoad(_runnerGo);
        _runner = _runnerGo.AddComponent<ArenaBridgeRunner>();
        _runner.Owner = this;
    }

    private NativeUguiFactory EnsureUiFactory()
    {
        if (_ui == null)
        {
            _ui = new NativeUguiFactory();
            _ui.EnsureInitialized();
        }
        return _ui;
    }

    private TMP_FontAsset ResolveUiFont()
    {
        return CustomGameplayUI.Instance?.GetActiveUiFont()
            ?? _ui?.Font
            ?? TMP_Settings.defaultFontAsset;
    }

    private string CaptureCurrentRunIdIfAvailable()
    {
        try
        {
            object run = GameInspector.GetDataRun();
            if (run != null)
            {
                string id = GameInspector.GetMember(run, "RunId")?.ToString()
                    ?? GameInspector.GetMember(run, "Id")?.ToString();
                if (ArenaBridgeCore.IsValidRunId(id))
                {
                    _lastObservedRunId = id.Trim();
                    return _lastObservedRunId;
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("ArenaBridge.CaptureRunId", ex);
        }
        return ArenaBridgeCore.IsValidRunId(_lastObservedRunId) ? _lastObservedRunId : string.Empty;
    }

    private void DestroyAllUiAndRunnerOnMainThread()
    {
        DestroyEndOfRunActionBar();

        if (_lobbyHeaderBtnGo != null)
        {
            UnityEngine.Object.Destroy(_lobbyHeaderBtnGo);
            _lobbyHeaderBtnGo = null;
        }
        _lobbyHeaderAttachRetries = 0;

        if (_modalRootGo != null)
        {
            UnityEngine.Object.Destroy(_modalRootGo);
            _modalRootGo = null;
        }
        if (_modalCanvas != null)
        {
            UnityEngine.Object.Destroy(_modalCanvas.gameObject);
            _modalCanvas = null;
        }
        _modalStatusLabel = null;
        _modalBodyContent = null;
        _modalScrollRect = null;
        _modalRefreshBtn = null;

        if (_bannerRootGo != null)
        {
            UnityEngine.Object.Destroy(_bannerRootGo);
            _bannerRootGo = null;
        }
        if (_bannerCanvas != null)
        {
            UnityEngine.Object.Destroy(_bannerCanvas.gameObject);
            _bannerCanvas = null;
        }
        _bannerText = null;
        _bannerPlayBtn = null;
        _bannerAbandonBtn = null;

        if (_runner != null)
        {
            _runner.Owner = null;
            _runner = null;
        }
        if (_runnerGo != null)
        {
            UnityEngine.Object.Destroy(_runnerGo);
            _runnerGo = null;
        }

        if (_ui != null)
        {
            _ui.Dispose();
            _ui = null;
        }
    }

    private static void ClearChildren(Transform parent)
    {
        if (parent == null) return;
        for (int i = parent.childCount - 1; i >= 0; i--)
        {
            var go = parent.GetChild(i).gameObject;
            go.SetActive(false);
            go.transform.SetParent(null, false);
            UnityEngine.Object.Destroy(go);
        }
    }

    private void ShowToast(string message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        INativeUiHost uiHost = _ctx?.UiHost ?? NativeMenuEmbedModule.Instance;
        if (uiHost != null)
        {
            uiHost.ShowToast(message, isError);
            return;
        }
        MainThreadDispatcher.Enqueue(() => CustomGameplayUI.Instance?.ShowToastBanner(message, isError));
    }

    private CancellationToken GetModuleToken()
    {
        lock (_sync)
        {
            return _moduleCts != null ? _moduleCts.Token : new CancellationToken(canceled: true);
        }
    }

    private void CancelAndDisposeCtsLocked()
    {
        if (_moduleCts == null) return;
        try { _moduleCts.Cancel(); } catch { }
        try { _moduleCts.Dispose(); } catch { }
        _moduleCts = null;
    }

    private void InvokeGuarded(string phase, Action action)
    {
        if (action == null) return;
        var host = BazaarLauncherPlugin.Host;
        if (host != null)
        {
            host.InvokeGuarded(Manifest.Id, phase, action);
            return;
        }

        try
        {
            action();
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[ArenaAndReportBridge:{phase}] 异常: {ex.Message}");
        }
    }

    private bool WasEscapePressedThisFrame()
    {
        // 优先新 InputSystem（纯属性反射，0 compat_doctor 字段告警）
        try
        {
            if (!_inputInitDone)
            {
                _inputInitDone = true;
                Type keyboardType = GameInspector.FindTypeSafe("UnityEngine.InputSystem.Keyboard");
                if (keyboardType != null)
                {
                    _kbCurrentProp = keyboardType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    _kbEscapeProp = keyboardType.GetProperty("escapeKey", BindingFlags.Public | BindingFlags.Instance);
                    Type keyCtrlType = _kbEscapeProp?.PropertyType;
                    if (keyCtrlType != null)
                    {
                        _keyWasPressedProp = keyCtrlType.GetProperty("wasPressedThisFrame", BindingFlags.Public | BindingFlags.Instance);
                    }
                }
            }

            if (_kbCurrentProp != null && _kbEscapeProp != null && _keyWasPressedProp != null)
            {
                object kb = _kbCurrentProp.GetValue(null);
                object esc = kb != null ? _kbEscapeProp.GetValue(kb) : null;
                if (esc != null && _keyWasPressedProp.GetValue(esc) is bool pressed && pressed)
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("ArenaBridge.InputSystemEsc", ex);
        }

        if (_legacyInputDisabled) return false;
        try
        {
            return Input.GetKeyDown(KeyCode.Escape);
        }
        catch (InvalidOperationException)
        {
            _legacyInputDisabled = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    private sealed class ArenaBridgeRunner : MonoBehaviour
    {
        internal ArenaAndReportBridgeModule Owner;

        private void Update()
        {
            var owner = Owner;
            if (owner == null || !owner._enabled) return;
            owner.OnRunnerTick();
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus) return;
            var owner = Owner;
            if (owner == null || !owner._enabled) return;
            owner.OnApplicationFocusGained();
        }
    }
}
